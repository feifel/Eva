using Eva.Backend.Abstractions;
using Eva.Backend.Services.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Counters;

/// <summary>
/// Refreshes the status counters (§5.6) on a schedule — the API only READS the cache.
/// BackgroundService + PeriodicTimer per §6.8; per-counter intervals (mock-bar values,
/// configurable later via settings):
/// mail/teams 10 min, jira_new 60 min, roadmap_ready 4 h.
/// A failing provider leaves the cached value in place and marks it stale.
/// </summary>
public sealed class CounterRefreshService : BackgroundService
{
    /// <summary>Per-counter refresh intervals (keyed by ICounterProvider.Id).</summary>
    public static readonly IReadOnlyDictionary<string, TimeSpan> Intervals =
        new Dictionary<string, TimeSpan>(StringComparer.OrdinalIgnoreCase)
        {
            ["mail"] = TimeSpan.FromMinutes(10),
            ["teams"] = TimeSpan.FromMinutes(10),
            ["jira_new"] = TimeSpan.FromMinutes(60),
            ["roadmap_ready"] = TimeSpan.FromHours(4),
        };

    private static readonly TimeSpan MasterTick = TimeSpan.FromSeconds(60);

    private readonly IEnumerable<ICounterProvider> _providers;
    private readonly CountersRepository _repository;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ILogger<CounterRefreshService> _logger;

    public CounterRefreshService(
        IEnumerable<ICounterProvider> providers,
        CountersRepository repository,
        Func<DateTimeOffset>? clock = null,
        ILogger<CounterRefreshService>? logger = null)
    {
        _providers = providers;
        _repository = repository;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _logger = logger ?? NullLogger<CounterRefreshService>.Instance;
    }

    /// <summary>Refreshes every provider whose interval has elapsed. Testable without a host.</summary>
    public async Task RefreshDueAsync(CancellationToken ct = default)
    {
        var now = _clock();
        var cached = await _repository.GetAllAsync(ct);

        foreach (var provider in _providers)
        {
            var interval = Intervals.TryGetValue(provider.Id, out var configured)
                ? configured
                : TimeSpan.FromMinutes(10);

            if (cached.TryGetValue(provider.Id, out var entry) && now - entry.FetchedAt < interval)
                continue;

            try
            {
                var value = await provider.GetAsync(ct);
                // Stamp with the SERVICE clock (single time source; in production
                // identical to DateTimeOffset.UtcNow, testable with an injected clock).
                await _repository.UpsertAsync(provider.Id, value.Value, _clock(), value.Stale, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Counter provider '{Id}' failed — keeping cached value", provider.Id);
                if (cached.TryGetValue(provider.Id, out var previous))
                {
                    try
                    {
                        await _repository.UpsertAsync(provider.Id, previous.Value, previous.FetchedAt, stale: true, ct);
                    }
                    catch (Exception fallbackEx)
                    {
                        // The fallback write itself must never escape — it would abort
                        // the remaining providers and, from ExecuteAsync, the host.
                        _logger.LogError(fallbackEx, "Could not persist stale fallback for counter '{Id}'", provider.Id);
                    }
                }
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RefreshDueAsync(stoppingToken); // initial refresh right after startup
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return; // host is shutting down
        }
        catch (Exception ex)
        {
            // Never let an exception escape ExecuteAsync: BackgroundService's default
            // behavior is to STOP THE WHOLE HOST. Log and continue instead.
            _logger.LogError(ex, "Initial counter refresh failed — continuing with cached values");
        }

        using var timer = new PeriodicTimer(MasterTick);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await RefreshDueAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // Per-tick catch-all (log + continue): a leaked exception here would
                // kill the entire host via the BackgroundService default behavior.
                _logger.LogError(ex, "Counter refresh tick failed — will retry on the next tick");
            }
        }
    }
}
