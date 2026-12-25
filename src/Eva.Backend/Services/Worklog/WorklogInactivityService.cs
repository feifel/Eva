using Eva.Backend.Abstractions;
using Eva.Backend.Services.State;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Worklog;

/// <summary>
/// The §6.1 inactivity sampler (Wave 3a, CR 2026-12-25): watches the OS idle source
/// (the <see cref="IIdleDetector"/> seam — Linux ScreenSaver D-Bus / Windows
/// GetLastInputInfo; the raw reading via <see cref="IIdleDetector.TryGetIdleMilliseconds"/>)
/// and files ONE `inactivity` entry per idle period:
///
/// <list type="bullet">
///   <item>OS idle ≥ <c>Worklog:InactivityThresholdSeconds</c> (default 120 s) → the
///     period OPENS in memory (started_at).</item>
///   <item>OS activity again (idle &lt; threshold) → the period CLOSES: the entry
///     (started_at + ended_at) is written vault-first, mirrored and published on
///     <c>worklog-updated</c>.</item>
///   <item>Shutdown with an open period → persisted with ended_at = shutdown time
///     (committed — the shutdown is a batch boundary, §6.7).</item>
/// </list>
///
/// Consolidation (binding): NOTHING is written per poll — an entry exists only after
/// its period closed, so a poll storm or a long idle never spams the vault; short idle
/// blips below the threshold never open a period at all. An unavailable idle source
/// (null reading) is treated as UNKNOWN: no period opens, an open period stays open
/// (no fabricated end) — degradations suppress work, they never invent it (§6.1).
///
/// The sample interval adapts to the threshold (threshold/4, clamped 5..60 s) so the
/// open/close detection stays accurate without extra D-Bus load; tests inject it.
/// </summary>
public sealed class WorklogInactivityService : BackgroundService
{
    public const int DefaultSampleSeconds = 15;

    private readonly IIdleDetector _idle;
    private readonly WorklogVaultService _vault;
    private readonly EvaEventHub _events;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ILogger<WorklogInactivityService> _logger;
    private readonly long _thresholdMilliseconds;
    private readonly TimeSpan _sampleInterval;

    /// <summary>The open inactivity period (in memory — persisted only at close).</summary>
    private DateTimeOffset? _openStartedAt;
    private bool _unavailabilityLogged;

    public WorklogInactivityService(
        IIdleDetector idle,
        WorklogVaultService vault,
        EvaEventHub events,
        WorklogOptions options,
        Func<DateTimeOffset>? clock = null,
        ILogger<WorklogInactivityService>? logger = null,
        TimeSpan? sampleIntervalOverride = null)
    {
        _idle = idle;
        _vault = vault;
        _events = events;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _logger = logger ?? NullLogger<WorklogInactivityService>.Instance;
        _thresholdMilliseconds = Math.Clamp(
            options.InactivityThresholdSeconds,
            WorklogOptions.MinInactivityThresholdSeconds,
            WorklogOptions.MaxInactivityThresholdSeconds) * 1000L;
        _sampleInterval = sampleIntervalOverride
            ?? TimeSpan.FromSeconds(Math.Clamp(
                options.InactivityThresholdSeconds / 4, 5, 60));
    }

    /// <summary>The configured threshold (tests assert the config binding).</summary>
    public TimeSpan Threshold => TimeSpan.FromMilliseconds(_thresholdMilliseconds);

    /// <summary>The open period's start (null when none is open — tests/diagnostics).</summary>
    public DateTimeOffset? OpenStartedAt => _openStartedAt;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_sampleInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await SampleOnceAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // Per-sample catch-all: a leaked exception would kill the host.
                    _logger.LogError(ex, "inactivity sample failed — will retry on the next sample");
                }
            }
        }
        finally
        {
            // Shutdown with an open period: persist it (ended_at = now) — the shutdown
            // is a batch boundary (§6.7), so this write COMMITS.
            await CloseOpenPeriodAsync(commit: true);
        }
    }

    /// <summary>One sample, testable without a host (the TickOnceAsync pattern).</summary>
    public async Task SampleOnceAsync(CancellationToken ct = default)
    {
        var idleMilliseconds = _idle.TryGetIdleMilliseconds();
        if (idleMilliseconds is null)
        {
            // UNKNOWN source: never open, never close on a guess (an open period
            // stays open until the source returns or shutdown persists it).
            if (!_unavailabilityLogged)
            {
                _unavailabilityLogged = true;
                _logger.LogWarning(
                    "inactivity sampler: idle source unavailable — no inactivity entries while it stays down (§6.1 honesty)");
            }
            return;
        }

        _unavailabilityLogged = false;
        var now = _clock();

        if (idleMilliseconds.Value >= _thresholdMilliseconds)
        {
            if (_openStartedAt is null)
            {
                _openStartedAt = now; // OPEN — in memory only until the period closes
                _logger.LogInformation(
                    "inactivity period opened (idle {IdleSeconds}s ≥ {ThresholdSeconds}s)",
                    idleMilliseconds.Value / 1000.0, _thresholdMilliseconds / 1000.0);
            }
            return;
        }

        if (_openStartedAt is { } started)
            await CloseOpenPeriodAsync(started, now, commit: false, ct);
    }

    /// <summary>Closes the open period (if any): writes the entry vault-first,
    /// mirrors it and publishes <c>worklog-updated</c>. <paramref name="commit"/>
    /// marks the shutdown path (§6.7 batch boundary).</summary>
    private async Task CloseOpenPeriodAsync(bool commit)
    {
        if (_openStartedAt is not { } started)
            return;
        var opened = started;
        _openStartedAt = null; // clear FIRST — a failing write must not re-close forever
        try
        {
            await WriteEntryAsync(opened, _clock(), commit);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "closing the open inactivity period failed — the period is lost (the vault keeps whatever was written)");
        }
    }

    private async Task CloseOpenPeriodAsync(DateTimeOffset started, DateTimeOffset ended, bool commit, CancellationToken ct)
    {
        _openStartedAt = null;
        try
        {
            await WriteEntryAsync(started, ended, commit);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "closing the inactivity period failed — will retry on the next sample");
            // Put it back so the next sample retries the close (the vault write may
            // have failed transiently; the period is still real).
            _openStartedAt = started;
        }
    }

    private async Task WriteEntryAsync(DateTimeOffset started, DateTimeOffset ended, bool commit)
    {
        var entry = new WorklogEntryRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            StartedAt = started,
            EndedAt = ended,
            Kind = WorklogEntryRecord.KindInactivity,
            Source = WorklogEntryRecord.KindInactivity,
        };
        await _vault.AppendEntryAsync(entry, commit, default);
        _events.Publish(new ServerEvent(
            "worklog-updated",
            new WorklogSessionService.WorklogUpdatedPayload("created", entry.Id),
            DateTimeOffset.UtcNow));
        _logger.LogInformation(
            "inactivity period {Id} closed ({Minutes:0.#} min)",
            entry.Id, (ended - started).TotalMinutes);
    }
}
