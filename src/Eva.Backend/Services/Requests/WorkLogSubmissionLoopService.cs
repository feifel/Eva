using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Eva.Backend.Services.Storage;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// The built-in daily WorkLogSubmission collector's trigger loop (Wave 6, §6.10 —
/// in-process, scheduler-driven): a <see cref="BackgroundService"/> +
/// <see cref="PeriodicTimer"/> in the Eva scheduler pattern (the
/// <see cref="RequestCollectorLoopService"/> precedent): the interval is config-bound
/// (<c>requests:worklogSubmission:scanSeconds</c>, default 60, clamped 1..3600), each
/// tick calls <see cref="WorkLogSubmissionCollectorService.CollectOnceAsync"/>
/// (single-flight — a busy pass is skipped by the service's own gate), and the actual
/// collection happens once per day at/after the config's local hour (default 18:00) —
/// an idle vault is a cheap no-op (one config read + one hour-gate comparison).
///
/// Live by default (Wave 6 lead decision): the daily submission is the point of the
/// feature, and every leg is bounded/local (MockProvider answers deterministically, §13).
/// Shutdown discipline mirrors the other request loops: exceptions never escape
/// <see cref="ExecuteAsync"/> (that would stop the whole host), cancellation exits
/// cleanly. Kill-switch: <c>requests:worklogSubmission:enabled=false</c> (the test
/// factory uses it).
/// </summary>
public sealed class WorkLogSubmissionLoopService : BackgroundService
{
    public const int DefaultScanSeconds = 60;

    private readonly WorkLogSubmissionCollectorService _collector;
    private readonly TimeSpan _tick;
    private readonly bool _enabled;
    private readonly StartupRebuildSignal? _startup;
    private readonly ILogger<WorkLogSubmissionLoopService> _logger;

    public WorkLogSubmissionLoopService(
        WorkLogSubmissionCollectorService collector,
        int scanSeconds = DefaultScanSeconds,
        bool enabled = true,
        StartupRebuildSignal? startup = null,
        ILogger<WorkLogSubmissionLoopService>? logger = null)
    {
        _collector = collector;
        _tick = TimeSpan.FromSeconds(Math.Clamp(scanSeconds, 1, 3600));
        _enabled = enabled;
        _startup = startup;
        _logger = logger ?? NullLogger<WorkLogSubmissionLoopService>.Instance;
    }

    /// <summary>The scan interval (diagnostics/tests).</summary>
    public TimeSpan Tick => _tick;

    /// <summary>
    /// One collection tick — exposed for tests without a host (the loop itself only adds
    /// the timer + the never-throw discipline on top of this).
    /// </summary>
    public Task<WorkLogSubmissionOutcome> CollectOnceAsync(CancellationToken ct = default) =>
        _collector.CollectOnceAsync(force: false, ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_enabled)
        {
            // Kill-switch (requests:worklogSubmission:enabled=false — test factory): the
            // service stays registered but never collects.
            _logger.LogInformation(
                "worklog submission loop disabled (requests:worklogSubmission:enabled=false) — not running");
            return;
        }

        try
        {
            // Wave 12 (demo-seeding race): the INITIAL sweep waits for the startup
            // reconciliation signal (completes only after the fresh-vault demo seeder
            // ran) — same ordering contract as RequestCollectorLoopService.
            if (_startup is not null)
                await _startup.Completed;

            await CollectOnceAsync(stoppingToken); // initial sweep right after startup
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return; // host is shutting down
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Initial worklog submission pass failed — will retry on the next tick");
        }

        using var timer = new PeriodicTimer(_tick);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await CollectOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // Per-tick catch-all (log + continue): a leaked exception here would
                // kill the entire host via the BackgroundService default behavior.
                _logger.LogError(ex, "Worklog submission tick failed — will retry on the next tick");
            }
        }
    }
}
