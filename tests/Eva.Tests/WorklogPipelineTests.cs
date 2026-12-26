using Eva.Backend.Abstractions;
using Eva.Backend.Services.Vision;
using Eva.Backend.Services.Worklog;
using Microsoft.Extensions.Configuration;

namespace Eva.Tests;

/// <summary>
/// The 60 s pipeline tick (§6.1) end-to-end at the service layer: always-on gating
/// (Wave 2b: the §5.4 recording toggle is RETIRED — only the idle gate remains),
/// stage-0 rule writes, stage-1 VLM path (only with capture AND vision available),
/// dedupe through real ticks, per-tick crash safety and the daily batched-commit
/// boundary (§6.7). No segment is ever written anymore (entries only — Wave 3 owns
/// the segment model).
/// </summary>
public sealed class WorklogPipelineTests : IDisposable
{
    private readonly WorklogTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static WorklogOptions RulesOptions(params WorklogRule[] rules) =>
        new() { Rules = rules };

    [Fact]
    public async Task Tick_NoRecordingToggleGate_AlwaysOn_WritesEntry()
    {
        // Wave 2b (CR 2026-12-25): the §5.4 screen-recording toggle is RETIRED —
        // there is no toggle state to set and no gate to pass. The pipeline is
        // interim always-on: a plain tick with a matching rule writes an entry.
        // (This test pins the gate's REMOVAL: re-introducing a recording-state gate
        // would make it fail.)
        var pipeline = _rig.Pipeline(RulesOptions(WorklogTestRig.Rule("Eva", "rider")));

        await pipeline.TickOnceAsync();

        Assert.Single(_rig.Entries());
        Assert.Empty(_rig.Segments()); // entries only — no segment model until Wave 3
    }

    [Fact]
    public async Task Tick_Idle_NoEntryWritten()
    {
        var pipeline = _rig.Pipeline(RulesOptions(WorklogTestRig.Rule("Eva", "rider")));
        _rig.Idle.IsIdle = true;

        await pipeline.TickOnceAsync();

        Assert.Empty(_rig.Entries());
    }

    [Fact]
    public async Task Tick_Stage0RuleMatch_WritesEntry_ConfidenceOne()
    {
        var pipeline = _rig.Pipeline(RulesOptions(
            WorklogTestRig.Rule("Eva", "rider", task: "Phase 4", activity: "coding")));
        _rig.Foreground.Context = ("Eva — Rider", "rider");

        await pipeline.TickOnceAsync();

        var entry = Assert.Single(_rig.Entries());
        Assert.Equal("stage0", entry.Source);
        Assert.Equal(1.0, entry.Confidence);
        Assert.Equal("Eva", entry.Project);
        Assert.Equal("Phase 4", entry.Task);
        Assert.Equal("coding", entry.Activity);
        Assert.Equal("Eva — Rider", entry.WindowTitle); // persisted context (§6.1)
        Assert.Equal("rider", entry.ProcessName);
        Assert.Null(entry.EndedAt); // open span
    }

    [Fact]
    public async Task Tick_Dedupe_SameContextTwice_OneEntry_ExtendedSpan()
    {
        var pipeline = _rig.Pipeline(RulesOptions(WorklogTestRig.Rule("Eva", "rider")));

        await pipeline.TickOnceAsync();
        var id = _rig.Session.OpenEntry!.Id;

        _rig.Now = _rig.Now.AddSeconds(60);
        await pipeline.TickOnceAsync();
        _rig.Now = _rig.Now.AddSeconds(60);
        await pipeline.TickOnceAsync();

        var entry = Assert.Single(_rig.Entries()); // still ONE entry
        Assert.Equal(id, entry.Id);
        Assert.Equal(_rig.Now.ToString("O"), entry.EndedAt); // extended to the latest tick

        // The vault holds exactly one JSONL line for it (no duplicates from extending).
        var lines = await File.ReadAllLinesAsync(_rig.WorklogFileFor(_rig.Now));
        Assert.Single(lines, l => l.Contains($"\"id\":\"{id}\""));
    }

    [Fact]
    public async Task Tick_Dedupe_ContextChange_ClosesPrevious_OpensNew()
    {
        var pipeline = _rig.Pipeline(RulesOptions(
            WorklogTestRig.Rule("Eva", "rider"),
            WorklogTestRig.Rule("Web", "firefox")));

        _rig.Foreground.Context = ("Eva — Rider", "rider");
        await pipeline.TickOnceAsync();
        var firstId = _rig.Session.OpenEntry!.Id;

        _rig.Now = _rig.Now.AddSeconds(60);
        _rig.Foreground.Context = ("Docs — Firefox", "firefox");
        await pipeline.TickOnceAsync();

        var entries = _rig.Entries();
        Assert.Equal(2, entries.Count);
        var first = entries.Single(e => e.Id == firstId);
        Assert.Equal(_rig.Now.ToString("O"), first.EndedAt); // closed at the change
        var second = entries.Single(e => e.Id != firstId);
        Assert.Null(second.EndedAt);
        Assert.Equal("Web", second.Project);
    }

    [Fact]
    public async Task Tick_Stage1_Skipped_WhenCaptureUnavailable_AndNoRuleMatch()
    {
        // No rules configured + capture probe unavailable (the default Linux dev-box
        // state) → the tick records NOTHING (honest §6.2 degradation, no guessing).
        var pipeline = _rig.Pipeline();
        _rig.Capture.CaptureAvailable = false;

        await pipeline.TickOnceAsync();

        Assert.Empty(_rig.Entries());
    }

    [Fact]
    public async Task Tick_Stage1_Classifies_WhenCaptureAndVisionAvailable()
    {
        var pipeline = _rig.Pipeline(
            vision: new MockVisionProvider(available: true),
            options: null);
        _rig.Capture.CaptureAvailable = true;
        _rig.Capture.SnapshotFactory = _ => Task.FromResult<ImageInput?>(
            new ImageInput(MinimalPng(), "image/png"));
        // No foreground context → stage 0 cannot match → stage 1 decides.
        _rig.Foreground.Context = null;

        await pipeline.TickOnceAsync();

        var entry = Assert.Single(_rig.Entries());
        Assert.Equal("stage1", entry.Source);
        Assert.Equal("mock-project", entry.Project); // MockVisionProvider's canned answer
        Assert.Equal("coding", entry.Activity);
        Assert.Equal(0.9, entry.Confidence); // the model's confidence (§6.1)
        Assert.Null(entry.WindowTitle); // no stage-0 context on a degraded stage-0 path
    }

    [Fact]
    public async Task Tick_Stage1_Skipped_WhenCaptureAvailableButVisionDisabled()
    {
        // Capture works but the vision pipeline is off (vision:useLocalVisionOnly=false default,
        // §13): stage 1 must not run — no MockVisionProvider answers on a live path.
        var pipeline = _rig.Pipeline(vision: new MockVisionProvider(available: false));
        _rig.Capture.CaptureAvailable = true;
        var captured = false;
        _rig.Capture.SnapshotFactory = _ =>
        {
            captured = true;
            return Task.FromResult<ImageInput?>(null);
        };

        await pipeline.TickOnceAsync();

        Assert.Empty(_rig.Entries());
        Assert.False(captured); // no snapshot was even taken
    }

    [Fact]
    public async Task Tick_ThrowingForegroundProvider_LoopSurvivesAndKeepsTicking()
    {
        // Crash safety (binding): a provider that throws must not kill the loop —
        // the tick is logged and the next tick still runs.

        var throwing = new ThrowingForegroundProvider();
        var resilient = new WorklogPipelineService(
            _rig.Idle, throwing, _rig.Capture,
            new MockVisionProvider(available: false), new VisionOptions(),
            _rig.Session, _rig.VaultService, new WorklogOptions(),
            clock: () => _rig.Now,
            tickIntervalOverride: TimeSpan.FromMilliseconds(40));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await resilient.StartAsync(cts.Token);
        await TestWait.UntilAsync(() => throwing.Calls >= 3, "the loop kept ticking after failures",
            TimeSpan.FromSeconds(5));

        // Stop gracefully — the shutdown flush must not throw either.
        await resilient.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Tick_DailyRollover_CommitsOncePerDay_NotPerTick()
    {
        var pipeline = _rig.Pipeline(RulesOptions(WorklogTestRig.Rule("Eva", "rider")));

        var baselineCommits = await _rig.Vault.Git.CommitCountAsync();

        // Day 1: three ticks — entries accumulate, NOTHING is committed per tick.
        _rig.Now = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
        await pipeline.TickOnceAsync();
        _rig.Now = _rig.Now.AddSeconds(60);
        await pipeline.TickOnceAsync();
        _rig.Now = _rig.Now.AddSeconds(60);
        await pipeline.TickOnceAsync();
        Assert.Equal(baselineCommits, await _rig.Vault.Git.CommitCountAsync());

        // Same context all three ticks → ONE open entry, extended twice (no per-tick
        // commits, no duplicate entries).
        Assert.Single(_rig.Entries());

        // Day 2 (rollover): the first tick flushes the pending day-1 changes.
        _rig.Now = new DateTimeOffset(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);
        await pipeline.TickOnceAsync();
        Assert.Equal(baselineCommits + 1, await _rig.Vault.Git.CommitCountAsync());

        // Further ticks the SAME day do not commit again (batched, at most once/day).
        _rig.Now = _rig.Now.AddSeconds(60);
        await pipeline.TickOnceAsync();
        Assert.Equal(baselineCommits + 1, await _rig.Vault.Git.CommitCountAsync());
    }

    [Fact]
    public void TickInterval_ComesFromConfig_ClampedToOneSecondMinimum()
    {
        var options = WorklogOptions.Bind(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Worklog:TickSeconds"] = "0" })
            .Build());
        var pipeline = _rig.Pipeline(options);

        Assert.Equal(TimeSpan.FromSeconds(WorklogOptions.MinTickSeconds), pipeline.TickInterval);
    }

    /// <summary>Smallest valid PNG (1×1) — enough for the ImagePreprocessor path.</summary>
    private static byte[] MinimalPng() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    private sealed class ThrowingForegroundProvider : IForegroundWindowProvider
    {
        public int Calls;

        public bool TryGetForeground(out string? windowTitle, out string? processName)
        {
            Interlocked.Increment(ref Calls);
            throw new InvalidOperationException("simulated stage-0 provider failure");
        }
    }
}
