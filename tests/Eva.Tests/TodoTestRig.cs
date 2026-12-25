using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Skills;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Todos;
using Eva.Backend.Services.Wiki;

namespace Eva.Tests;

/// <summary>
/// Hermetic todo test rig: temp vault + SQLite cache + event hub + controllable clock
/// + fault seam. Mirrors <see cref="WorklogTestRig"/> so persistence tests exercise
/// the production code paths (git-backed vault, real repositories, real cache).
/// Since Phase 5 Unit 1b the rig also wires the FULL action pipeline (registry with
/// the five v1 handlers, single-flight execution service, proposal service,
/// reminder scheduler) against in-memory platform fakes — no processes, no models.
/// </summary>
internal sealed class TodoTestRig : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), $"eva-todo-test-{Guid.NewGuid():N}");
    public EvaCache Cache { get; }
    public VaultStore Vault { get; }
    public TodoRepository Repository { get; }
    public EvaEventHub Hub { get; } = new();
    public TodoVaultService VaultService { get; }

    /// <summary>The LEGACY todo service — kept for the classes that still consume it
    /// (TodoMigrationService's read path, the legacy-class unit tests) and as the
    /// interim action-store for the migration tests. Production never uses it: the
    /// todo surface IS <see cref="Service"/> (the Wave 5a facade, §16).</summary>
    public TodoService LegacyService { get; }

    /// <summary>Wave 5a (§16): the production todo surface — the wire-stable
    /// <see cref="TodoRequestFacade"/> over the request pipeline (todos ARE ToDo
    /// requests). The rig mirrors production DI here.</summary>
    public TodoRequestFacade Service { get; private set; } = null!;

    // -- wiki domain (the wiki.create_entry handler writes accepted entries, decision
    // 10D-2a-1) — minimal wiring: real vault service + repository + the rig's hub, no
    // embeddings (disabled by default, §6.7/§16).
    public WikiRepository WikiRepository { get; }
    public WikiService Wiki { get; }

    // -- action pipeline (Unit 1b) -------------------------------------------------------
    public StubLlmProvider Llm { get; } = new();
    public FakeClipboardProvider Clipboard { get; } = new();
    public FakeUrlOpener UrlOpener { get; } = new();
    public TodoProposalService Proposals { get; private set; } = null!;
    public ActionHandlerRegistry Registry { get; private set; } = null!;
    public ActionExecutionService Execution { get; private set; } = null!;
    public ReminderSchedulerService Reminders { get; private set; } = null!;

    // -- request pipeline (Phase 10D-2a) --------------------------------------------------
    //    TodoProposalService.EnsureProposalsAsync now creates a born-proposed TodoFollowUp
    //    request instead of attaching a legacy todo_actions entry — the rig therefore needs
    //    the real request pipeline (store + repository + state machine) wired alongside.
    public RequestVaultStore RequestStore { get; private set; } = null!;
    public RequestRepository RequestRepository { get; private set; } = null!;
    public RequestPipelineService Requests { get; private set; } = null!;

    // Skill discovery/seeding + the request executor (zero-delay backoff seam) — so a
    // proposal test can approve a born-proposed request and EXECUTE its action end-to-end
    // through the real handler registry (the pre-10D-2a "the proposal is executable" proof).
    public SkillDiscoveryService Discovery { get; private set; } = null!;
    public SkillVaultSeeder Seeder { get; private set; } = null!;
    public RequestExecutorService RequestExecutor { get; private set; } = null!;

    /// <summary>Wave 5a (§16): the direct single-action execution seam (chat
    /// confirmation + reminder sweep) — executes ONE proposed action of a ToDo
    /// request WITHOUT moving the request's stage.</summary>
    public RequestActionExecutionService RequestExecution { get; private set; } = null!;

    /// <summary>Controlled clock — the rig's "now" (defaults to real UTC now).</summary>
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Fault seam forwarded to <see cref="TodoVaultService"/> (fires after a todo file
    /// read, before the durable write; receives the resolved file path): modifying the
    /// file simulates a concurrent external writer (conflict-retry path). Null in all
    /// normal tests.
    /// </summary>
    public Func<string, CancellationToken, Task>? BeforeDurableWrite { get; set; }

    public TodoTestRig()
    {
        Directory.CreateDirectory(Root);
        Cache = new EvaCache(Path.Combine(Root, "cache.db"));
        Cache.InitializeAsync().GetAwaiter().GetResult();
        Vault = new VaultStore(Root, hashes: new SqliteRecordHashStore(Cache));
        Vault.EnsureRepositoryAsync().GetAwaiter().GetResult();
        Repository = new TodoRepository(Cache);

        VaultService = new TodoVaultService(Vault, Repository,
            beforeDurableWrite: (path, ct) => BeforeDurableWrite?.Invoke(path, ct) ?? Task.CompletedTask);
        LegacyService = new TodoService(VaultService, Repository, Hub, clock: () => Now);

        // Wiki domain — the wiki.create_entry handler writes accepted entries through
        // this service (decision 10D-2a-1); real vault service + repository + rig hub,
        // no embeddings (disabled by default).
        WikiRepository = new WikiRepository(Cache);
        Wiki = new WikiService(new WikiVaultService(Vault, WikiRepository), WikiRepository, Hub, clock: () => Now);

        // Request pipeline (Phase 10D-2a) — the proposal target now. Real store/repository/
        // state machine over the rig vault + cache + hub, controllable clock, no e2e gate
        // on the producer path (CreateWithProposalAsync is ungated).
        RequestStore = new RequestVaultStore(Vault);
        RequestRepository = new RequestRepository(Cache);
        Requests = new RequestPipelineService(RequestStore, RequestRepository, Hub,
            new RequestOptions(), clock: () => Now);
        Discovery = new SkillDiscoveryService(Vault);
        Seeder = new SkillVaultSeeder(Vault);
        // Wave 5a: production seeds the default skill contracts at startup — the rig
        // mirrors that here so the handler-resolution path (discovery → implementedBy)
        // works for every execution leg without per-test seeding.
        Seeder.SeedDefaultsAsync().GetAwaiter().GetResult();

        // Wave 5a (§16): the production todo surface — built AFTER the request pipeline
        // (it IS a facade over it). Every producer/handler/test below wires the FACADE.
        // The legacy vault + hub ride along (production DI parity, review MAJOR-1):
        // the facade's legacy action-outcome writes route to this vault's durable RMW
        // (migration-failed/skipped todos keep their todos/ file + cache rows).
        Service = new TodoRequestFacade(Requests, RequestRepository,
            todoVault: VaultService, events: Hub);

        // Action pipeline — same wiring as production DI, but every platform seam is a
        // fake and the LLM is the configurable stub (proposal tests swap ResponseText).
        Proposals = new TodoProposalService(Llm, Service, Requests, RequestRepository);
        Registry = new ActionHandlerRegistry(
        [
            new TodoCreateActionHandler(Service, Proposals),
            new TodoReminderActionHandler(),
            new WikiInboxActionHandler(Wiki),
            new TextCopyActionHandler(Clipboard),
            new UrlOpenActionHandler(UrlOpener),
        ]);

        // The request executor (zero-delay backoff seam) — wired AFTER the registry so a
        // proposal test can approve a born-proposed request and execute its action.
        RequestExecutor = new RequestExecutorService(RequestStore, Requests, Discovery, Registry,
            clock: () => Now, delay: (_, _) => Task.CompletedTask);

        // Wave 5a: the DIRECT execution seam (chat confirmation + reminder sweep run
        // through it for ToDo request actions) + the LEGACY executor as the interim for
        // pending legacy records (its outcome writes land on the LEGACY vault through
        // the facade — review MAJOR-1; they are no longer dropped).
        RequestExecution = new RequestActionExecutionService(
            RequestStore, RequestRepository, Requests, RequestExecutor);
        Execution = new ActionExecutionService(Repository, Service, Registry);
        Reminders = new ReminderSchedulerService(
            Repository, Service, Hub, tickSeconds: TodosOptions.DefaultReminderTickSeconds,
            clock: () => Now,
            requestRepository: RequestRepository, requestActions: RequestExecution);
    }

    /// <summary>Tears the rig down: cache DB (GC-retry, WAL-aware), temp vault, hub.
    /// Tests that need frame-level assertions subscribe their own hub channel.</summary>
    public void Dispose()
    {
        EvaCache.GcTryDelete(Path.Combine(Root, "cache.db"));
        TestDirectory.Delete(Root);
        Hub.Shutdown();
    }
}