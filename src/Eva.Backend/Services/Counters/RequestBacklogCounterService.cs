using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Counters;

/// <summary>
/// The §5.6 counter tiles as PIPELINE BACKLOG counts (Phase 10E-c, §16): every tile
/// counts the pointer files in its task type's <c>01-Requests</c> folder — one number,
/// one source of truth, no drift between "unread" (a Graph aggregate) and "awaiting
/// processing" (the pipeline). The M365 unread counters (and their mock stand-ins) are
/// NO LONGER registered as <see cref="Abstractions.ICounterProvider"/> — this service is
/// the SINGLE writer of the mail/teams tiles.
///
/// Counting rules (binding, §16 decision log):
/// <list type="bullet">
///   <item>ONLY top-level <c>*.ptr</c> files of <c>requests/&lt;Type&gt;/Workflow/01-Requests/</c>
///     count. The <c>_failed/</c> quarantine subfolder is EXCLUDED: those pointers are
///     inert until a human moves them back (§6.10) and must not inflate the tile —
///     <see cref="SearchOption.TopDirectoryOnly"/> never descends into subfolders.
///     Foreign extensions (a stray <c>notes.txt</c>) are ignored the same way.</item>
///   <item>A missing workflow folder is an EMPTY backlog (0), not an error — the vault
///     simply has no pending work for the type yet.</item>
///   <item>A counting failure keeps the LAST cached value and marks it stale (§5.6:
///     "a failing adapter degrades gracefully") — same stale semantics as
///     <see cref="CounterRefreshService"/>.</item>
/// </list>
///
/// Triggers (§5.6: "refreshed with every pipeline transition"):
/// <list type="number">
///   <item>startup refresh (the tile is warm right after the host starts),</item>
///   <item>a ~60 s <see cref="PeriodicTimer"/> safety-net tick (config-bound
///     <c>requests:backlogScanSeconds</c>, clamped 1..3600),</item>
///   <item>EVENT-DRIVEN: every <c>request-updated</c> transition of
///     <see cref="RequestPipelineService"/> fires the <see cref="RequestPipelineService.Updated"/>
///     seam; the handler triggers a fire-and-forget refresh (single-flight — a busy
///     refresh is skipped, the timer catches up; failures are logged, never rethrown —
///     the event fires INSIDE the pipeline gate, heavy work must not serialize there).</item>
/// </list>
///
/// The tile ids stay STABLE (<c>mail</c>/<c>teams</c>) — the widget glyph/i18n surface
/// keys off them (§5.1). Kill-switch: <c>requests:backlogLoop:enabled=false</c> keeps the
/// service registered but inert (EvaApiFactory precedent — it does NOT set it: the
/// counter cache is needed for the /api/state shape and writing it is harmless).
/// </summary>
public sealed class RequestBacklogCounterService : BackgroundService
{
    /// <summary>Safety-net tick when no transition fires (config-bound via RequestOptions).</summary>
    public const int DefaultScanSeconds = 60;

    /// <summary>
    /// Tile id → pipeline task type — STATIC mapping (§5.6/§16, documented decision):
    /// <c>Mails</c> → <c>mail</c>, <c>Teams</c> → <c>teams</c>, and since Wave 7a
    /// <c>JiraTickets</c> → <c>jira_new</c>, <c>RoadmapReady</c> → <c>roadmap_ready</c>
    /// (the mock JIRA providers are retired — one number, one source). The tile ids are
    /// the stable widget surface (§5.1 glyphs/i18n); the task types are the collector-
    /// config seed names (RequestCollectorConfigSeeder.SeededTaskTypes).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> TileToTaskType =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["mail"] = "Mails",
            ["teams"] = "Teams",
            ["jira_new"] = "JiraTickets",
            ["roadmap_ready"] = "RoadmapReady",
        };

    /// <summary>
    /// The tile ids this service OWNS — <see cref="CounterRefreshService"/> skips any
    /// provider whose id is in this set (defense-in-depth for "one number, one source":
    /// even a re-registered mail/teams provider can never overwrite a backlog tile).
    /// </summary>
    public static readonly IReadOnlySet<string> OwnedTileIds =
        new HashSet<string>(TileToTaskType.Keys, StringComparer.OrdinalIgnoreCase);

    private readonly CountersRepository _repository;
    private readonly RequestVaultStore _store;
    private readonly RequestPipelineService _pipeline;
    private readonly TimeSpan _tick;
    private readonly bool _enabled;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<string, CancellationToken, Task<int>>? _countOverride;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly ILogger<RequestBacklogCounterService> _logger;

    /// <param name="countOverride">
    /// Test seam (§13): replaces the pointer enumeration (task type → backlog count).
    /// Null in production. Used to drive the stale path deterministically.
    /// </param>
    public RequestBacklogCounterService(
        CountersRepository repository,
        RequestVaultStore store,
        RequestPipelineService pipeline,
        int scanSeconds = DefaultScanSeconds,
        bool enabled = true,
        Func<DateTimeOffset>? clock = null,
        ILogger<RequestBacklogCounterService>? logger = null,
        Func<string, CancellationToken, Task<int>>? countOverride = null)
    {
        _repository = repository;
        _store = store;
        _pipeline = pipeline;
        _tick = TimeSpan.FromSeconds(Math.Clamp(scanSeconds, 1, 3600));
        _enabled = enabled;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _countOverride = countOverride;
        _logger = logger ?? NullLogger<RequestBacklogCounterService>.Instance;

        // Event-driven trigger (the primary one — §5.6): subscribe ONLY when enabled,
        // and guard again in the handler (kill-switch hermeticity). Unsubscription is
        // not needed in production (singleton, host lifetime); test fixtures own the
        // pipeline instance, so a subscription never leaks across tests.
        if (_enabled)
            _pipeline.Updated += OnPipelineUpdated;
    }

    /// <summary>The safety-net tick interval (diagnostics/tests).</summary>
    public TimeSpan Tick => _tick;

    /// <summary>True when the service runs (kill-switch state — diagnostics/tests).</summary>
    public bool Enabled => _enabled;

    /// <summary>
    /// Refreshes EVERY mapped tile (all task types — a transition of any type is the
    /// trigger; the scans are two directory listings, filtering by the payload's task
    /// type would only save a listing). Per-type failure isolation: one type's counting
    /// error keeps that tile stale and never stops the other.
    /// </summary>
    public async Task RefreshAllAsync(CancellationToken ct = default)
    {
        foreach (var (tileId, taskType) in TileToTaskType)
        {
            try
            {
                var count = _countOverride is not null
                    ? await _countOverride(taskType, ct)
                    : CountBacklogPointers(taskType);
                await _repository.UpsertAsync(tileId, count, _clock(), stale: false, ct,
                    SourceFor(taskType));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // host is shutting down — never mask it
            }
            catch (Exception ex)
            {
                // §5.6 degradation: keep the last known backlog, mark it stale.
                _logger.LogWarning(ex,
                    "Backlog count failed for tile '{Tile}' (task type {TaskType}) — keeping the last value",
                    tileId, taskType);
                await KeepLastValueStaleAsync(tileId, taskType, ct);
            }
        }
    }

    /// <summary>
    /// The backlog of one task type: the number of top-level <c>*.ptr</c> pointers in
    /// <c>requests/&lt;Type&gt;/Workflow/01-Requests/</c>. The <c>_failed/</c> quarantine
    /// is a SUBFOLDER and never counted (TopDirectoryOnly); a missing folder is an empty
    /// backlog, not an error.
    /// </summary>
    private int CountBacklogPointers(string taskType)
    {
        var folder = Path.Combine(
            _store.RootPath, RequestVaultStore.RootDirectory,
            TaskTypeNames.EnsureValid(taskType), "Workflow",
            RequestVaultStore.RequestedFolder);
        if (!Directory.Exists(folder))
            return 0;
        return Directory.EnumerateFiles(
            folder, "*" + RequestVaultStore.PointerExtension, SearchOption.TopDirectoryOnly).Count();
    }

    /// <summary>
    /// ALL task types' backlog counts (§5.6 policy — the SAME counting rules as the
    /// tiles: top-level <c>*.ptr</c> in the type's <c>01-Requests</c>, <c>_failed/</c>
    /// excluded, missing folder = 0) — the <c>GET /api/requests/counts</c> surface for
    /// the widget icon row (Wave 4-prep, CR 2026-12-25).
    ///
    /// Type set = the valid task-type directories that EXIST in the vault UNION the
    /// collector-config seed defaults (Mails/Teams/…) UNION the code-registered
    /// types (<see cref="TaskTypeNames.Known"/>) — Wave 9 (§5.1/§16): the widget icon
    /// row renders EVERY known type ALWAYS on a fresh vault (a missing folder is a 0
    /// backlog, never a missing icon), and any externally registered type (Phase 11
    /// JIRA adapters) appears as soon as its folder does. Pure read, never throws for
    /// a missing folder; an enumeration surprise degrades that type to 0 with a warning
    /// (the endpoint shape stays stable for the icon row).
    /// </summary>
    public IReadOnlyDictionary<string, int> CountAllBacklog()
    {
        var types = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var taskType in RequestCollectorConfigSeeder.SeededTaskTypes)
            types.Add(taskType);
        foreach (var taskType in TaskTypeNames.Known)
            types.Add(taskType);

        var root = Path.Combine(_store.RootPath, RequestVaultStore.RootDirectory);
        if (Directory.Exists(root))
        {
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var name = Path.GetFileName(dir);
                if (TaskTypeNames.IsValid(name))
                    types.Add(name);
            }
        }

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var taskType in types)
        {
            try
            {
                counts[taskType] = CountBacklogPointers(taskType);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "backlog count failed for task type '{TaskType}' — reporting 0", taskType);
                counts[taskType] = 0;
            }
        }

        return counts;
    }

    private static string SourceFor(string taskType) => "pipeline:" + taskType;

    /// <summary>Stale fallback on a counting failure — mirrors CounterRefreshService's
    /// discipline (last value kept, FetchedAt unchanged, source unchanged). The fallback
    /// write itself must never escape.</summary>
    private async Task KeepLastValueStaleAsync(string tileId, string taskType, CancellationToken ct)
    {
        try
        {
            var cached = await _repository.GetAllAsync(ct);
            if (cached.TryGetValue(tileId, out var entry))
                await _repository.UpsertAsync(tileId, entry.Value, entry.FetchedAt, stale: true, ct,
                    SourceFor(taskType));
            else
                await _repository.UpsertAsync(tileId, null, _clock(), stale: true, ct,
                    SourceFor(taskType));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not persist the stale fallback for tile '{Tile}'", tileId);
        }
    }

    /// <summary>
    /// Single-flight refresh — a concurrent trigger (event during a tick, tick during an
    /// event) is SKIPPED, never queued (the next tick is 60 s away; the tile is a cache).
    /// Never throws (per-type catch inside <see cref="RefreshAllAsync"/>).
    /// </summary>
    private async Task RefreshOnceAsync(CancellationToken ct = default)
    {
        if (!await _refreshGate.WaitAsync(0, ct))
            return; // a refresh is in flight — the timer tick catches up
        try
        {
            await RefreshAllAsync(ct);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>
    /// The <see cref="RequestPipelineService.Updated"/> handler — fired SYNCHRONOUSLY
    /// inside the pipeline gate, so it only TRIGGERS: fire-and-forget + single-flight.
    /// </summary>
    private void OnPipelineUpdated(RequestPipelineService.RequestUpdatedPayload payload)
    {
        if (!_enabled)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                await RefreshOnceAsync();
            }
            catch (Exception ex) // defensive — RefreshOnceAsync is expected never to throw
            {
                _logger.LogError(ex, "Event-driven backlog counter refresh failed");
            }
        });
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_enabled)
        {
            // Kill-switch (requests:backlogLoop:enabled=false): the service stays
            // registered but never counts — the tiles keep their last cached values.
            _logger.LogInformation(
                "backlog counter loop disabled (requests:backlogLoop:enabled=false) — not running");
            return;
        }

        try
        {
            await RefreshOnceAsync(stoppingToken); // startup refresh right after start
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return; // host is shutting down
        }
        catch (Exception ex)
        {
            // Never let an exception escape ExecuteAsync: BackgroundService's default
            // behavior is to STOP THE WHOLE HOST. Log and continue instead.
            _logger.LogError(ex, "Initial backlog counter refresh failed — will retry on the next tick");
        }

        using var timer = new PeriodicTimer(_tick);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await RefreshOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // Per-tick catch-all (log + continue): a leaked exception here would
                // kill the entire host via the BackgroundService default behavior.
                _logger.LogError(ex, "Backlog counter tick failed — will retry on the next tick");
            }
        }
    }
}
