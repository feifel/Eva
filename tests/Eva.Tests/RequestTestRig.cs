using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Llm;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Skills;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Todos;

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
    public ActionHandlerRegistry Registry { get; }
    public RequestExecutorService Executor { get; }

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
        Service = new RequestPipelineService(Store, Repository, Hub,
            requestOptions, clock: () => Now);
        Discovery = new SkillDiscoveryService(Vault);
        Seeder = new SkillVaultSeeder(Vault);
        Llm = llm ?? new MockLlmProvider();
        Proposer = new RequestProposerService(Store, Service, Discovery, Llm,
            requestOptions, clock: () => Now);

        // Todo domain pipeline — same wiring as production DI (TodoTestRig precedent),
        // every platform seam a fake: the §6.8 handlers the executor bridges into.
        var todoRepository = new TodoRepository(Cache);
        TodoVault = new TodoVaultService(Vault, todoRepository);
        Todos = new TodoService(TodoVault, todoRepository, Hub, clock: () => Now);
        var todoProposals = new TodoProposalService(new StubLlmProvider(), Todos);
        Registry = new ActionHandlerRegistry(
        [
            new TodoCreateActionHandler(Todos, todoProposals),
            new TodoReminderActionHandler(),
            new WikiInboxActionHandler(Vault),
            new TextCopyActionHandler(new FakeClipboardProvider()),
            new UrlOpenActionHandler(new FakeUrlOpener()),
        ]);

        // The real executor — zero-delay backoff seam (tests drive the retry path
        // without real sleeps; production backoff is covered by the delay-schedule
        // assertion in RequestExecutorTests).
        Executor = new RequestExecutorService(Store, Service, Discovery, Registry,
            requestOptions, clock: () => Now, delay: (_, _) => Task.CompletedTask);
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