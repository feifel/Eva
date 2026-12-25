using System.Text.RegularExpressions;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Vision;
using Eva.Backend.Services.Worklog;

namespace Eva.Tests;

/// <summary>
/// Hermetic worklog test rig: temp vault + SQLite cache + event hub + fakes +
/// controllable clock. Mirrors the CacheRebuildTests fixture shape (temp dir, git-backed
/// vault, real repository) so persistence tests exercise the production code paths.
/// (Wave 2b: no <see cref="EvaStateService"/> — the §5.4 recording toggle is retired,
/// the pipeline is interim always-on.)
/// </summary>
internal sealed class WorklogTestRig : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), $"eva-worklog-test-{Guid.NewGuid():N}");
    public EvaCache Cache { get; }
    public VaultStore Vault { get; }
    public WorklogRepository Repository { get; }
    public EvaEventHub Hub { get; } = new();
    public FakeForegroundWindowProvider Foreground { get; } = new();
    public FakeIdleDetector Idle { get; } = new();
    public FakeWorklogCaptureProbe Capture { get; } = new();
    public WorklogVaultService VaultService { get; }
    public WorklogSessionService Session { get; }
    public WorklogQueryService Query { get; }

    /// <summary>Controlled clock — the rig's "now" (defaults to real UTC now).</summary>
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Fault seam forwarded to <see cref="WorklogVaultService"/> (fires after the daily
    /// file read, before the durable write; receives the resolved daily-file path):
    /// throwing simulates a vault-write failure (review m6); modifying the file
    /// simulates a concurrent external writer (m7). Null in all normal tests.
    /// </summary>
    public Func<string, CancellationToken, Task>? BeforeDurableWrite { get; set; }

    public WorklogTestRig()
    {
        Directory.CreateDirectory(Root);
        Cache = new EvaCache(Path.Combine(Root, "cache.db"));
        Cache.InitializeAsync().GetAwaiter().GetResult();
        Vault = new VaultStore(Root, hashes: new SqliteRecordHashStore(Cache));
        Vault.EnsureRepositoryAsync().GetAwaiter().GetResult();
        Repository = new WorklogRepository(Cache);

        VaultService = new WorklogVaultService(Vault, Repository,
            beforeDurableWrite: (path, ct) => BeforeDurableWrite?.Invoke(path, ct) ?? Task.CompletedTask);
        Session = new WorklogSessionService(VaultService, Hub, Repository, clock: () => Now);
        Query = new WorklogQueryService(Repository);

        Foreground.Context = ("Eva — Rider", "rider");
    }

    /// <summary>A rule engine over the given rules.</summary>
    public static WorklogRuleEngine Engine(params WorklogRule[] rules) =>
        new(new WorklogOptions { Rules = rules });

    /// <summary>A compiled rule (case-insensitive, like <see cref="WorklogOptions.Bind"/>).</summary>
    public static WorklogRule Rule(
        string project, string titleRegex, string? processRegex = null,
        string? task = null, string? activity = null) => new(project, task, activity, titleRegex, processRegex)
    {
        TitleRegex = new Regex(titleRegex, RegexOptions.IgnoreCase | RegexOptions.Compiled),
        ProcessRegex = processRegex is null
            ? null
            : new Regex(processRegex, RegexOptions.IgnoreCase | RegexOptions.Compiled),
    };

    public WorklogPipelineService Pipeline(
        WorklogOptions? options = null,
        IVisionProvider? vision = null,
        TimeSpan? tickOverride = null) => new(
            Idle, Foreground, Capture,
            vision ?? new MockVisionProvider(available: false),
            new VisionOptions(),
            Session, VaultService,
            options ?? new WorklogOptions(),
            clock: () => Now,
            tickIntervalOverride: tickOverride);

    public IReadOnlyList<WorklogEntryRow> Entries() =>
        Repository.QueryAsync(null, null, null, null).GetAwaiter().GetResult();

    public IReadOnlyList<SegmentRow> Segments() =>
        Repository.GetSegmentsAsync(null, null).GetAwaiter().GetResult();

    public string WorklogFileFor(DateTimeOffset startedAt) =>
        Path.Combine(Root, WorklogVaultService.EntryFilePath(startedAt));

    public string SegmentFileFor(DateTimeOffset startedAt) =>
        Path.Combine(Root, WorklogVaultService.SegmentFilePath(startedAt));

    public void Dispose()
    {
        EvaCache.GcTryDelete(Path.Combine(Root, "cache.db"));
        TestDirectory.Delete(Root);
        Hub.Shutdown();
    }
}
