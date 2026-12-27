using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Llm;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Skills;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Todos;
using Eva.Backend.Services.Voice;
using Eva.Backend.Services.Wiki;

namespace Eva.Tests;

/// <summary>
/// Hermetic request-pipeline test rig: temp Git-backed vault + SQLite cache + event hub
/// + controllable clock + (Phase 10C) skill discovery/seeding + the real proposer +
/// (Phase 10D-1) the todo domain pipeline behind the §6.8 handler registry + the real
/// executor (zero-delay backoff seam). Mirrors <see cref="TodoTestRig"/>/<see cref="WikiTestRig"/>
/// — the production code paths (real vault store, real repositories, real state machine,
/// real proposer, real executor, real handlers) with no models, no adapters and no
/// processes (§13 MockProvider discipline). The LLM provider defaults to
/// <see cref="MockLlmProvider"/>; failure-path tests inject a fake.
/// </summary>
internal sealed class RequestTestRig : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), $"eva-request-test-{Guid.NewGuid():N}");
    public EvaCache Cache { get; }
    public VaultStore Vault { get; }
    public RequestVaultStore Store { get; }
    public RequestRepository Repository { get; }
    public EvaEventHub Hub { get; } = new();
    public RequestPipelineService Service { get; }
    public SkillDiscoveryService Discovery { get; }
    public SkillVaultSeeder Seeder { get; }
    public RequestProposerService Proposer { get; }
    public ILlmProvider Llm { get; }

    // -- domain + execution (Phase 10D-1) ---------------------------------------------------------
    public TodoVaultService TodoVault { get; }
    public TodoService Todos { get; }

    /// <summary>Wave 5a (§16): the production todo surface — the wire-stable facade
    /// over the request pipeline (todos ARE ToDo requests). Handlers/producers wire
    /// this (production DI parity); <see cref="Todos"/> stays for the legacy-store
    /// migration tests.</summary>
    public TodoRequestFacade Facade { get; }
    public ActionHandlerRegistry Registry { get; }
    public RequestExecutorService Executor { get; }

    // -- wiki domain (the wiki.create_entry handler writes accepted entries, decision
    // 10D-2a-1) — real vault service + repository + the rig's hub, no embeddings.
    public WikiRepository WikiRepository { get; }
    public WikiVaultService WikiVault { get; }
    public WikiService Wiki { get; }

    // -- todo + voice domains + legacy migration (Phase 10D-2a) ----------------------------------
    public TodoRepository TodoRepository { get; }
    public TodoProposalService TodoProposals { get; }
    public VoiceTodoRepository VoiceRepository { get; }
    public VoiceTodoProposalService VoiceProposals { get; }
    public SettingsRepository Settings { get; }

    /// <summary>The one-time legacy-proposal migration (also the <see cref="ILegacyProposalFreeze"/>
    /// the two legacy writers consult lazily). Assigned last in the ctor — the freeze
    /// factories capture it by reference and only CALL it at write time.</summary>
    public LegacyProposalMigrationService Migration { get; private set; } = null!;

    /// <summary>Controlled clock — the rig's "now" (defaults to a fixed local date).</summary>
    public DateTimeOffset Now { get; set; } = new(2026, 12, 24, 9, 15, 0, TimeSpan.FromHours(1));

    public RequestTestRig(
        RequestOptions? options = null,
        Func<string, CancellationToken, Task>? beforeDurableWrite = null,
        ILlmProvider? llm = null)
    {
        Directory.CreateDirectory(Root);
        Cache = new EvaCache(Path.Combine(Root, "cache.db"));
        Cache.InitializeAsync().GetAwaiter().GetResult();
        Vault = new VaultStore(Root, hashes: new SqliteRecordHashStore(Cache));
        Vault.EnsureRepositoryAsync().GetAwaiter().GetResult();
        Store = new RequestVaultStore(Vault, beforeDurableWrite: beforeDurableWrite);
        Repository = new RequestRepository(Cache);
        var requestOptions = options ?? new RequestOptions();
        // Wave 12 (Phase 6): discovery must exist BEFORE the pipeline service — the
        // typed refine/add paths validate skills through it (production DI parity).
        Discovery = new SkillDiscoveryService(Vault);
        Service = new RequestPipelineService(Store, Repository, Hub,
            requestOptions, clock: () => Now, skills: Discovery);
        Seeder = new SkillVaultSeeder(Vault);
        Llm = llm ?? new MockLlmProvider();
        Proposer = new RequestProposerService(Store, Service, Discovery, Llm,
            requestOptions, clock: () => Now);

        // Wiki domain — the wiki.create_entry handler writes accepted entries through
        // this service (decision 10D-2a-1); real vault service + repository + rig hub.
        // The freeze factory captures Migration BY REFERENCE and is only CALLED at write
        // time (lazy — resolves the DI cycle WikiService ← ILegacyProposalFreeze ←
        // LegacyProposalMigrationService ← WikiService).
        WikiRepository = new WikiRepository(Cache);
        WikiVault = new WikiVaultService(Vault, WikiRepository);
        Wiki = new WikiService(WikiVault, WikiRepository, Hub, clock: () => Now,
            freezeFactory: () => Migration);

        // Todo domain pipeline — same wiring as production DI (TodoTestRig precedent),
        // every platform seam a fake: the §6.8 handlers the executor bridges into.
        TodoRepository = new TodoRepository(Cache);
        TodoVault = new TodoVaultService(Vault, TodoRepository);
        Todos = new TodoService(TodoVault, TodoRepository, Hub, clock: () => Now);
        // Wave 5a (§16): the todo surface IS the facade over the request pipeline —
        // handlers/producers wire the facade (production DI parity). The legacy vault
        // + hub ride along (review MAJOR-1): the facade's legacy action-outcome writes
        // route to the legacy store's durable RMW.
        Facade = new TodoRequestFacade(Service, Repository,
            todoVault: TodoVault, events: Hub);
        TodoProposals = new TodoProposalService(new StubLlmProvider(), Facade, Service, Repository);
        Registry = new ActionHandlerRegistry(
        [
            new TodoCreateActionHandler(Facade, TodoProposals),
            new TodoReminderActionHandler(),
            new WikiInboxActionHandler(Wiki),
            new TextCopyActionHandler(new FakeClipboardProvider()),
            new UrlOpenActionHandler(new FakeUrlOpener()),
        ]);

        // Voice domain (Phase 10D-2a) — the legacy voice/proposals.json store the
        // migration consumes + the freeze-gated safety-net writer.
        VoiceRepository = new VoiceTodoRepository(Cache);
        VoiceProposals = new VoiceTodoProposalService(Vault, VoiceRepository, Facade,
            TodoProposals, Hub, freezeFactory: () => Migration);

        Settings = new SettingsRepository(Cache);

        // The real executor — zero-delay backoff seam (tests drive the retry path
        // without real sleeps; production backoff is covered by the delay-schedule
        // assertion in RequestExecutorTests).
        Executor = new RequestExecutorService(Store, Service, Discovery, Registry,
            requestOptions, clock: () => Now, delay: (_, _) => Task.CompletedTask);

        // The legacy-proposal migration (Phase 10D-2a) — assigned LAST so the two lazy
        // freeze factories above resolve it. Also the ILegacyProposalFreeze itself.
        Migration = new LegacyProposalMigrationService(
            Settings, Service, Repository, VoiceProposals, Wiki, WikiVault, WikiRepository,
            TodoVault, TodoRepository);
    }

    /// <summary>Convenience: create a request through the service (manual intake).</summary>
    public Task<RequestRecord> CreateAsync(
        string taskType = "Mails",
        string subject = "Test request",
        string? body = null,
        string? externalId = null) =>
        Service.CreateAsync(new CreateRequestInput(taskType, subject, body, null, externalId, null));

    /// <summary>Tears the rig down: cache DB (GC-retry, WAL-aware), temp vault, hub.</summary>
    public void Dispose()
    {
        EvaCache.GcTryDelete(Path.Combine(Root, "cache.db"));
        TestDirectory.Delete(Root);
        Hub.Shutdown();
    }
}