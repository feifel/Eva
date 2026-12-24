using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// The executor's trigger loop (§6.10/SPECS2 §7 — the in-process executor watches
/// <c>03-ApprovedActions</c>): a <see cref="BackgroundService"/> + <see cref="PeriodicTimer"/>
/// in the Eva scheduler pattern (<see cref="RequestProposerLoopService"/> /
/// ReminderSchedulerService precedent): the interval is config-bound
/// (<c>requests:executeScanSeconds</c>, default 10, clamped 1..3600), each tick calls
/// <see cref="RequestExecutorService.ScanAndExecuteAsync"/> (bounded + single-flight —
/// a busy scan is skipped, never queued), and an empty 03 folder is a cheap no-op.
///
/// The loop is live by default: execution is the point of the pipeline, and the v1
/// handlers are local/deterministic (todo/wiki file writes, clipboard, URL) — no models,
/// no cloud. Shutdown discipline mirrors <c>CounterRefreshService</c>: exceptions never
/// escape <see cref="ExecuteAsync"/> (that would stop the whole host), cancellation exits
/// cleanly. Kill-switch: <c>requests:executeLoop:enabled=false</c> (the test factory).
/// </summary>
public sealed class RequestExecutorLoopService : BackgroundService
{
    public const int DefaultScanSeconds = 10;

    private readonly RequestExecutorService _executor;
    private readonly TimeSpan _tick;
    private readonly bool _enabled;
    private readonly ILogger<RequestExecutorLoopService> _logger;

    public RequestExecutorLoopService(
        RequestExecutorService executor,
        int scanSeconds = DefaultScanSeconds,
        bool enabled = true,
        ILogger<RequestExecutorLoopService>? logger = null)
    {
        _executor = executor;
        _tick = TimeSpan.FromSeconds(Math.Clamp(scanSeconds, 1, 3600));
        _enabled = enabled;
        _logger = logger ?? NullLogger<RequestExecutorLoopService>.Instance;
    }

    /// <summary>The scan interval (diagnostics/tests).</summary>
    public TimeSpan Tick => _tick;

    /// <summary>
    /// One scan tick — exposed for tests without a host (the loop itself only adds
    /// the timer + the never-throw discipline on top of this).
    /// </summary>
    public async Task ScanOnceAsync(CancellationToken ct = default) =>
        await _executor.ScanAndExecuteAsync(ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_enabled)
        {
            // Kill-switch (requests:executeLoop:enabled=false — test factory): the
            // service stays registered but never scans.
            _logger.LogInformation(
                "executor scan loop disabled (requests:executeLoop:enabled=false) — not running");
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
            _logger.LogError(ex, "Initial executor scan failed — will retry on the next tick");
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
                _logger.LogError(ex, "Executor scan tick failed — will retry on the next tick");
            }
        }
    }
}