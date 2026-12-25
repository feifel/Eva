using Eva.Backend.Abstractions;
using Eva.Backend.Services.Counters;
using Eva.Backend.Services.Storage;

namespace Eva.Tests;

/// <summary>Counter refresh scheduling (MAJOR 3): per-provider intervals, cache-only
/// state reads, no duplicate refreshes while fresh.</summary>
public sealed class CounterRefreshServiceTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"eva-counters-test-{Guid.NewGuid():N}.db");
    private readonly EvaCache _cache;
    private readonly CountersRepository _repository;

    public CounterRefreshServiceTests()
    {
        _cache = new EvaCache(_dbPath);
        _cache.InitializeAsync().GetAwaiter().GetResult();
        _repository = new CountersRepository(_cache);
    }

    public void Dispose() => EvaCache.GcTryDelete(_dbPath);

    private sealed class CountingCounterProvider(string id, int value) : ICounterProvider
    {
        public int Calls { get; private set; }
        public string Id { get; } = id;

        public Task<CounterValue> GetAsync(CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new CounterValue(Id, value, DateTimeOffset.UtcNow, Stale: false));
        }
    }

    private sealed class FakeClock
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    }

    private static (CounterRefreshService Service, Dictionary<string, CountingCounterProvider> Providers) Build(
        CountersRepository repository, FakeClock clock)
    {
        var providers = new Dictionary<string, CountingCounterProvider>
        {
            ["mail"] = new("mail", 3),
            ["teams"] = new("teams", 7),
            ["jira_new"] = new("jira_new", 2),
            ["roadmap_ready"] = new("roadmap_ready", 4),
        };
        var service = new CounterRefreshService(providers.Values, repository, clock: () => clock.Now);
        return (service, providers);
    }

    [Fact]
    public async Task RefreshDue_AllProviders_FetchedOnceAndCached()
    {
        var (service, providers) = Build(_repository, new FakeClock());

        await service.RefreshDueAsync();

        foreach (var provider in providers.Values)
            Assert.Equal(1, provider.Calls);

        var cached = await _repository.GetAllAsync();
        Assert.Equal(4, cached.Count);
        Assert.Equal(3, cached["mail"].Value);
        Assert.False(cached["mail"].Stale);
    }

    [Fact]
    public async Task RefreshDue_WithinInterval_DoesNotRefetch()
    {
        var clock = new FakeClock();
        var (service, providers) = Build(_repository, clock);

        await service.RefreshDueAsync();
        clock.Now = clock.Now.AddMinutes(9); // still inside the 10-minute window
        await service.RefreshDueAsync();

        Assert.All(providers.Values, p => Assert.Equal(1, p.Calls));
    }

    [Fact]
    public async Task RefreshDue_PerCounterIntervals_AreRespected()
    {
        var clock = new FakeClock();
        var (service, providers) = Build(_repository, clock);
        await service.RefreshDueAsync();
        Assert.All(providers.Values, p => Assert.Equal(1, p.Calls));

        clock.Now = clock.Now.AddMinutes(11); // teams due (10 min), mail/jira/roadmap not
        await service.RefreshDueAsync();
        Assert.Equal(1, providers["mail"].Calls);
        Assert.Equal(2, providers["teams"].Calls);
        Assert.Equal(1, providers["jira_new"].Calls);
        Assert.Equal(1, providers["roadmap_ready"].Calls);

        clock.Now = clock.Now.AddMinutes(50); // t=61 min: mail/jira due (60 min), roadmap (4 h) not
        await service.RefreshDueAsync();
        Assert.Equal(2, providers["mail"].Calls);
        Assert.Equal(2, providers["jira_new"].Calls);
        Assert.Equal(1, providers["roadmap_ready"].Calls);

        clock.Now = clock.Now.AddMinutes(180); // t=241 min ≥ 4 h: roadmap due
        await service.RefreshDueAsync();
        Assert.Equal(2, providers["roadmap_ready"].Calls);
    }

    [Fact]
    public async Task RefreshDue_FailingProvider_MarksCachedValueStale()
    {
        var clock = new FakeClock();
        var (service, _) = Build(_repository, clock);
        await service.RefreshDueAsync(); // populate cache

        var failing = new FailingCounter("mail");
        var retry = new CounterRefreshService([failing], _repository, clock: () => clock.Now);
        clock.Now = clock.Now.AddMinutes(61);
        await retry.RefreshDueAsync();

        var cached = await _repository.GetAllAsync();
        Assert.True(cached["mail"].Stale);
        Assert.Equal(3, cached["mail"].Value); // old value kept
    }

    private sealed class FailingCounter(string id) : ICounterProvider
    {
        public string Id { get; } = id;
        public Task<CounterValue> GetAsync(CancellationToken ct = default) =>
            throw new InvalidOperationException("provider down");
    }

    // -- Phase 10E-c: pipeline backlog ownership + the unwired counter-todo bridge -------------------------

    [Fact]
    public async Task RefreshDue_PipelineOwnedIds_ProvidersNeverOverwriteBacklogTile()
    {
        // §5.6 "one number, one source": the mail tile is owned by the backlog counter
        // (RequestBacklogCounterService). Even a REGISTERED mock provider must never be
        // invoked and never touch the row — defense-in-depth for re-registrations.
        await _repository.UpsertAsync("mail", 5, DateTimeOffset.UtcNow, stale: false,
            source: "pipeline:Mails");
        var before = (await _repository.GetAllAsync())["mail"];

        var mockMail = new CountingCounterProvider("mail", 99);
        // Wave 7a: jira_new joined the pipeline-owned tiles (the JiraTickets backlog) —
        // a registered provider for it must be skipped just like mail.
        var mockJiraNew = new CountingCounterProvider("jira_new", 2);
        var unowned = new CountingCounterProvider("custom", 5);
        var service = new CounterRefreshService([mockMail, mockJiraNew, unowned], _repository,
            pipelineOwnedIds: RequestBacklogCounterService.OwnedTileIds);

        await service.RefreshDueAsync();

        Assert.Equal(0, mockMail.Calls);    // the owned provider is never invoked
        Assert.Equal(0, mockJiraNew.Calls); // …and neither is the Wave-7a owned jira_new
        Assert.Equal(1, unowned.Calls);     // unowned providers refresh as usual
        var after = (await _repository.GetAllAsync())["mail"];
        Assert.Equal(before.Value, after.Value);
        Assert.Equal(before.FetchedAt, after.FetchedAt);
        Assert.False(after.Stale);
        Assert.Equal("pipeline:Mails", (await _repository.GetSourcesAsync())["mail"]);
    }

    [Fact]
    public async Task RefreshDue_WithoutOnIncrementBridge_RunsCleanly()
    {
        // Phase 10E-c: production wiring no longer passes onIncrement (the counter-todo
        // bridge is unwired — §16 superseded rows). The default-null construction must
        // refresh every provider cleanly, without any todo side effect.
        var clock = new FakeClock();
        var (service, providers) = Build(_repository, clock);

        await service.RefreshDueAsync();

        Assert.All(providers.Values, p => Assert.Equal(1, p.Calls));
        var cached = await _repository.GetAllAsync();
        Assert.Equal(4, cached.Count);
        Assert.Equal(3, cached["mail"].Value);
        Assert.Equal(7, cached["teams"].Value);
        Assert.All(cached.Values, entry => Assert.False(entry.Stale));
    }
}
