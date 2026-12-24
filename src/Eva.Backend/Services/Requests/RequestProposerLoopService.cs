using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// The proposer's trigger loop (§6.10: "watches 01-Requests (in-process trigger +
/// debounce; no FileSystemWatcher bus)") — a <see cref="BackgroundService"/> +
/// <see cref="PeriodicTimer"/> in the Eva scheduler pattern (ReminderSchedulerService /
/// WorklogPipelineService precedent): the interval is config-bound
/// (<c>requests:proposeScanSeconds</c>, default 60, clamped 1..3600), each tick calls
/// <see cref="RequestProposerService.ScanAndProposeAsync"/> (bounded + single-flight —
/// a busy scan is skipped, never queued), and an empty backlog is a cheap no-op (the
/// scan short-circuits when no <c>01-Requests</c> pointer folders exist).
///
/// The loop is live by default: MockProvider (§13) answers deterministically, so the
/// pipeline runs without models; with a real provider configured, auto-proposing is
/// the intended behavior. Shutdown discipline mirrors <c>CounterRefreshService</c>:
/// exceptions never escape <see cref="ExecuteAsync"/> (that would stop the whole
/// host), cancellation exits cleanly.
/// </summary>
public sealed class RequestProposerLoopService : BackgroundService
{
    public const int DefaultScanSeconds = 60;

    private readonly RequestProposerService _proposer;
    private readonly TimeSpan _tick;
    private readonly bool _enabled;
    private readonly ILogger<RequestProposerLoopService> _logger;

    public RequestProposerLoopService(
        RequestProposerService proposer,
        int scanSeconds = DefaultScanSeconds,
        bool enabled = true,
        ILogger<RequestProposerLoopService>? logger = null)
    {
        _proposer = proposer;
        _tick = TimeSpan.FromSeconds(Math.Clamp(scanSeconds, 1, 3600));
        _enabled = enabled;
        _logger = logger ?? NullLogger<RequestProposerLoopService>.Instance;
    }

    /// <summary>The scan interval (diagnostics/tests).</summary>
    public TimeSpan Tick => _tick;

    /// <summary>
    /// One scan tick — exposed for tests without a host (the loop itself only adds
    /// the timer + the never-throw discipline on top of this).
    /// </summary>
    public async Task ScanOnceAsync(CancellationToken ct = default) =>
        await _proposer.ScanAndProposeAsync(ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_enabled)
        {
            // Kill-switch (requests:proposeLoop:enabled=false — test factory): the
            // service stays registered but never scans.
            _logger.LogInformation(
                "proposer scan loop disabled (requests:proposeLoop:enabled=false) — not running");
            return;
        }

        try
        {
            await ScanOnceAsync(stoppingToken); // initial sweep right after startup
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return; // host is shutting down
        }
        catch (Exception ex)
        {
            // Never let an exception escape ExecuteAsync: BackgroundService's default
            // behavior is to STOP THE WHOLE HOST. Log and continue instead.
            _logger.LogError(ex, "Initial proposer scan failed — will retry on the next tick");
        }

        using var timer = new PeriodicTimer(_tick);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await ScanOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // Per-tick catch-all (log + continue): a leaked exception here would
                // kill the entire host via the BackgroundService default behavior.
                _logger.LogError(ex, "Proposer scan tick failed — will retry on the next tick");
            }
        }
    }
}
