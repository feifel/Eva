using Eva.Backend.Abstractions;
using Eva.Backend.Services.Vision;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Worklog;

/// <summary>
/// The worklog pipeline tick (§6.1): every <c>Worklog:TickSeconds</c> (default 60 s) —
/// and ONLY while the user is not idle — it
///
/// <para><b>INTERIM ALWAYS-ON (Wave 2b, CR 2026-12-25):</b> the §5.4 screen-recording
/// toggle is RETIRED — the pipeline no longer gates on a user toggle (the old gate
/// <c>if (!_state.ScreenRecording) return;</c> is GONE on purpose). Ticks run whenever
/// the user is active; Wave 3 replaces this interim behavior with the real segment
/// model (interaction/inactivity/idle-capture kinds) — see WorklogSessionService.</para>
///
/// <list type="number">
///   <item>runs the STAGE-0 rule engine on the foreground window context; an
///     unambiguous match writes an entry (source=stage0, confidence 1.0) and is DONE;</item>
///   <item>otherwise falls through to STAGE 1 — but only when a capture capability is
///     available (<see cref="IWorklogCaptureProbe"/>; the default fake reports
///     unavailable on this Linux dev box, §6.2) AND the vision pipeline is enabled.
///     The snapshot exists in RAM only and is NEVER persisted (§6.1/§9); it is
///     downscaled via <see cref="ImagePreprocessor"/> and classified with the §6.1
///     schema → entry with source=stage1 + the model's confidence.</item>
/// </list>
///
/// Dedupe, vault-first persistence and batched commits live in
/// <see cref="WorklogSessionService"/> / <see cref="WorklogVaultService"/>.
///
/// Resilience (binding): a failing tick is logged and the loop CONTINUES (an escaping
/// exception would stop the whole host via BackgroundService's default behavior);
/// ApplicationStopping ends the loop and a bounded (5 s) shutdown flush commits any
/// pending vault changes — never per-tick commits (§6.7).
/// </summary>
public sealed class WorklogPipelineService : BackgroundService
{
    /// <summary>Graceful-shutdown drain cap for the final vault flush (matches the host's 5 s).</summary>
    private static readonly TimeSpan ShutdownFlushTimeout = TimeSpan.FromSeconds(5);

    private readonly IIdleDetector _idle;
    private readonly IForegroundWindowProvider _foreground;
    private readonly IWorklogCaptureProbe _capture;
    private readonly IVisionProvider _vision;
    private readonly VisionOptions _visionOptions;
    private readonly WorklogSessionService _session;
    private readonly WorklogVaultService _vault;
    private readonly WorklogRuleEngine _rules;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ILogger<WorklogPipelineService> _logger;

    private readonly TimeSpan _tickInterval;
    private DateTimeOffset _lastFlushDate;

    public WorklogPipelineService(
        IIdleDetector idle,
        IForegroundWindowProvider foreground,
        IWorklogCaptureProbe capture,
        IVisionProvider vision,
        VisionOptions visionOptions,
        WorklogSessionService session,
        WorklogVaultService vault,
        WorklogOptions options,
        Func<DateTimeOffset>? clock = null,
        ILogger<WorklogPipelineService>? logger = null,
        TimeSpan? tickIntervalOverride = null)
    {
        _idle = idle;
        _foreground = foreground;
        _capture = capture;
        _vision = vision;
        _visionOptions = visionOptions;
        _session = session;
        _vault = vault;
        _rules = new WorklogRuleEngine(options);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _logger = logger ?? NullLogger<WorklogPipelineService>.Instance;
        // Test seam (like VisionOptions.HttpHandler): tests and probes shrink the
        // 60 s production interval; config binding clamps TickSeconds to >= 1 s.
        _tickInterval = tickIntervalOverride ?? TimeSpan.FromSeconds(options.TickSeconds);
    }

    /// <summary>The configured tick interval (tests assert the config binding).</summary>
    public TimeSpan TickInterval => _tickInterval;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _lastFlushDate = _clock().UtcDateTime.Date;

        using var timer = new PeriodicTimer(_tickInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await TickOnceAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break; // host is shutting down
                }
                catch (Exception ex)
                {
                    // Per-tick catch-all: a leaked exception here would kill the entire
                    // host via BackgroundService's default behavior (log + continue).
                    _logger.LogError(ex, "worklog tick failed — will retry on the next tick");
                }
            }
        }
        finally
        {
            // Graceful shutdown: flush the batched vault commits (§6.7 — "worklog: once
            // per day or on explicit synchronization"; shutdown is a batch boundary)
            // with a bounded drain, exactly like the voice host's shutdown path.
            using var flushCts = new CancellationTokenSource(ShutdownFlushTimeout);
            try
            {
                await _vault.SyncAsync(flushCts.Token);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "worklog shutdown flush failed — pending changes survive uncommitted in the vault");
            }
        }
    }

    /// <summary>
    /// One pipeline tick, testable without a host (the CounterRefreshService pattern).
    /// Gating per §6.1: idle → nothing.
    ///
    /// Wave 2b (CR 2026-12-25): INTERIM ALWAYS-ON — there is NO recording-toggle gate
    /// anymore (§5.4 toggle retired); the only user-state gate is the idle detector.
    /// Wave 3 replaces this with the interaction/inactivity/idle-capture segment model.
    /// </summary>
    public async Task TickOnceAsync(CancellationToken ct = default)
    {
        if (_idle.IsIdle)
            return;

        var now = _clock();

        // Batched daily commit (§6.7): at most one flush per calendar day, on rollover.
        var today = now.UtcDateTime.Date;
        if (today != _lastFlushDate)
        {
            _lastFlushDate = today;
            try
            {
                await _vault.SyncAsync(ct);
                _logger.LogInformation("worklog daily flush committed ({Date})", today.ToString("yyyy-MM-dd"));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "worklog daily flush failed — continuing uncommitted");
            }
        }

        // -- Stage 0: rule engine on the window context (§6.1, ~5 ms, free) ------------
        // Read ONCE per tick: stage 1 is bound to exactly this window.
        var window = _foreground.Read();
        if (window?.IsOwn == true)
            return; // working in Eva itself is neither logged nor captured

        // §6.1 (Wave 3a, lead-approved resolution): a non-Eva foreground window does NOT
        // reset the idle-capture interaction clock — §6.1 defines idle-capture as
        // "active at OS level but has not interacted with THE APP (Eva) for 10 minutes";
        // working in another app IS the app-idle state the capture exists for. The clock
        // is driven solely by genuine app interactions (WorklogInteractionLogger hooks +
        // manual worklog adds).

        var title = window?.Title;
        var process = window?.ProcessName;
        if (window is not null)
        {
            var match = _rules.Match(title, process);
            if (match is not null)
            {
                // Unambiguous match → write the entry, DONE (no VLM call).
                await _session.ObserveAsync(new WorklogObservation(
                    WindowTitle: title,
                    ProcessName: process,
                    Source: WorklogEntryRecord.SourceStage0,
                    Project: match.Project,
                    Task: match.Task,
                    Activity: match.Activity,
                    Confidence: 1.0), ct);
                return;
            }
        }

        // -- Stage 1: VLM classification — only with capture AND vision available ------
        if (!_capture.CaptureAvailable || !_vision.IsAvailable)
            return; // degraded state: surfaced via GET /api/state (IWorklogEnvironment)

        try
        {
            var snapshot = await _capture.TryCaptureSnapshotAsync(window, ct);
            if (snapshot is null)
                return; // transient capture failure — the tick records nothing

            // Focus/title changed or session locked while grabbing → the pixels may not
            // belong to this context: discard them unclassified.
            if (_idle.IsIdle || _foreground.Read() != window)
                return;

            // RAM-only: downscale → classify → the bytes die with this scope (§6.1/§9).
            var prepared = ImagePreprocessor.Prepare(snapshot, _visionOptions.MaxLongEdge);
            var classification = await _vision.ClassifyAsync(
                new ImageInput(prepared.Bytes, prepared.MimeType), ct);

            await _session.ObserveAsync(new WorklogObservation(
                WindowTitle: title,
                ProcessName: process,
                Source: WorklogEntryRecord.SourceStage1,
                Project: classification.Project,
                Task: classification.Task,
                Activity: classification.Activity,
                Confidence: classification.Confidence), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // host shutdown — propagate
        }
        catch (VisionException ex)
        {
            _logger.LogWarning(ex, "stage-1 classification failed — tick skipped");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "stage-1 pipeline error — tick skipped");
        }
    }
}
