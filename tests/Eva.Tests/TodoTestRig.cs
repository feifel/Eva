using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Todos;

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
    public TodoService Service { get; }

    // -- action pipeline (Unit 1b) -------------------------------------------------------
    public StubLlmProvider Llm { get; } = new();
    public FakeClipboardProvider Clipboard { get; } = new();
    public FakeUrlOpener UrlOpener { get; } = new();
    public TodoProposalService Proposals { get; private set; } = null!;
    public ActionHandlerRegistry Registry { get; private set; } = null!;
    public ActionExecutionService Execution { get; private set; } = null!;
    public ReminderSchedulerService Reminders { get; private set; } = null!;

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
        Service = new TodoService(VaultService, Repository, Hub, clock: () => Now);

        // Action pipeline — same wiring as production DI, but every platform seam is a
        // fake and the LLM is the configurable stub (proposal tests swap ResponseText).
        Proposals = new TodoProposalService(Llm, Service);
        Registry = new ActionHandlerRegistry(
        [
            new TodoCreateActionHandler(Service, Proposals),
            new TodoReminderActionHandler(),
            new WikiInboxActionHandler(Vault),
            new TextCopyActionHandler(Clipboard),
            new UrlOpenActionHandler(UrlOpener),
        ]);
        Execution = new ActionExecutionService(Repository, Service, Registry);
        Reminders = new ReminderSchedulerService(
            Repository, Service, Hub, tickSeconds: TodosOptions.DefaultReminderTickSeconds, clock: () => Now);
    }

    /// <summary>Tears the rig down: cache DB (GC-retry, WAL-aware), temp vault, hub.
    /// Tests that need frame-level assertions subscribe their own hub channel.</summary>
    public void Dispose()
    {
        EvaCache.GcTryDelete(Path.Combine(Root, "cache.db"));
        try { Directory.Delete(Root, true); } catch (IOException) { }
        Hub.Shutdown();
    }
}