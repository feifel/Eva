namespace Eva.Backend.Abstractions;

/// <summary>A counter value (mail | teams | jira_new | roadmap_ready), §5.6.
/// <c>Source</c> says where the number came from (and for whom); values of different sources
/// are never compared.</summary>
public sealed record CounterValue(string Id, int? Value, DateTimeOffset FetchedAt, bool Stale, string? Source = null);

/// <summary>One status-counter source. All sources degrade gracefully (stale indicator).</summary>
public interface ICounterProvider
{
    string Id { get; }
    Task<CounterValue> GetAsync(CancellationToken ct = default);
}
