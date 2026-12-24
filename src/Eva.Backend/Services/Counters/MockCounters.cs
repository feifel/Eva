using Eva.Backend.Abstractions;

namespace Eva.Backend.Services.Counters;

/// <summary>Base for deterministic mock counters (fixed values per §5.1 widget mockup).</summary>
public abstract class MockCounterProviderBase : ICounterProvider
{
    protected MockCounterProviderBase(string id, int value)
    {
        Id = id;
        Value = value;
    }

    public string Id { get; }
    protected int Value { get; }

    public Task<CounterValue> GetAsync(CancellationToken ct = default) =>
        Task.FromResult(new CounterValue(Id, Value, DateTimeOffset.UtcNow, Stale: false, Source: "mock"));
}

/// <summary>✉ E-Mails to read — mock value 3 (widget mockup §5.1).
/// SUPERSEDED (Phase 10E-c): the <c>mail</c> tile is a pipeline backlog count
/// (RequestBacklogCounterService) — no longer registered as an ICounterProvider.
/// The value stays as the §5.1 widget-mockup reference.</summary>
public sealed class MockMailCounterProvider : MockCounterProviderBase
{
    public MockMailCounterProvider() : base("mail", 3) { }
}

/// <summary>💬 Teams messages to answer — mock value 7.
/// SUPERSEDED (Phase 10E-c): the <c>teams</c> tile is a pipeline backlog count
/// (RequestBacklogCounterService) — no longer registered as an ICounterProvider.</summary>
public sealed class MockTeamsCounterProvider : MockCounterProviderBase
{
    public MockTeamsCounterProvider() : base("teams", 7) { }
}

/// <summary>🎫 New Jira tickets — mock value 2.</summary>
public sealed class MockJiraNewCounterProvider : MockCounterProviderBase
{
    public MockJiraNewCounterProvider() : base("jira_new", 2) { }
}

/// <summary>🗺 Roadmap Ready Tracker — mock value 4.</summary>
public sealed class MockRoadmapReadyCounterProvider : MockCounterProviderBase
{
    public MockRoadmapReadyCounterProvider() : base("roadmap_ready", 4) { }
}
