using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Eva.Backend.Services.Storage;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// The collector's trigger loop (§6.10: in-process, scheduler-driven — the SPECS2
/// four-process split is NOT adopted, §16) — a <see cref="BackgroundService"/> +
/// <see cref="PeriodicTimer"/> in the Eva scheduler pattern, mirroring
/// <see cref="RequestProposerLoopService"/>/<see cref="RequestExecutorLoopService"/>:
/// the interval is config-bound (<c>requests:collectors:scanSeconds</c>, default 60,
/// clamped 1..3600), each tick calls
/// <see cref="RequestCollectorService.CollectScanAsync"/> (bounded + single-flight —
/// a busy scan is skipped, never queued), and the PER-TYPE poll cadence lives in each
/// config's <c>pollIntervalMinutes</c> (default 60 min — the tick only checks which
/// types are DUE). An idle vault is a cheap no-op (no <c>requests/</c> root →
/// immediate return).
///
/// Live by default (proposer/executor lead decision): the v1 registry holds the
/// manual no-op adapter and the seeded graph configs skip honestly until 10E-b —
/// nothing spawns, nothing polls a cloud. Shutdown discipline: exceptions never
/// escape <see cref="ExecuteAsync"/> (that would stop the whole host), cancellation
/// exits cleanly. Kill-switch: <c>requests:collectors:enabled=false</c> (the test
/// factory uses it).
/// </summary>
public sealed class RequestCollectorLoopService : BackgroundService
{
    public const int DefaultScanSeconds = 60;

    private readonly RequestCollectorService _collector;
    private readonly TimeSpan _tick;
    private readonly bool _enabled;
    private readonly StartupRebuildSignal? _startup;
    private readonly ILogger<RequestCollectorLoopService> _logger;

    public RequestCollectorLoopService(
        RequestCollectorService collector,
        int scanSeconds = DefaultScanSeconds,
        bool enabled = true,
        StartupRebuildSignal? startup = null,
        ILogger<RequestCollectorLoopService>? logger = null)
    {
        _collector = collector;
        _tick = TimeSpan.FromSeconds(Math.Clamp(scanSeconds, 1, 3600));
        _enabled = enabled;
        _startup = startup;
        _logger = logger ?? NullLogger<RequestCollectorLoopService>.Instance;
    }

    /// <summary>The scan interval (diagnostics/tests).</summary>
    public TimeSpan Tick => _tick;

    /// <summary>
    /// One scan tick — exposed for tests without a host (the loop itself only adds
    /// the timer + the never-throw discipline on top of this).
    /// </summary>
    public Task<RequestCollectorService.CollectorScanSummary> ScanOnceAsync(
        CancellationToken ct = default) =>
        _collector.CollectScanAsync(ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_enabled)
        {
            // Kill-switch (requests:collectors:enabled=false — test factory): the
            // service stays registered but never scans.
            _logger.LogInformation(
                "collector scan loop disabled (requests:collectors:enabled=false) — not running");
            return;
        }

        try
        {
            // Wave 12 (demo-seeding race): the INITIAL sweep waits for the startup
            // reconciliation signal — it completes only AFTER the fresh-vault demo
            // seeder ran (Program.cs startup block), so the seeder's "vault already
            // carries requests" freshness check can no longer be tripped by a
            // collector item filed milliseconds earlier (observed: the seeder was
            // permanently skipped on a fresh vault when the collector won the race).
            // Periodic ticks need no gate (the signal completes in ~a second; the
            // first tick is a full scan interval away).
            if (_startup is not null)
                await _startup.Completed;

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
            _logger.LogError(ex, "Initial collector scan failed — will retry on the next tick");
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
                _logger.LogError(ex, "Collector scan tick failed — will retry on the next tick");
            }
        }
    }
}
