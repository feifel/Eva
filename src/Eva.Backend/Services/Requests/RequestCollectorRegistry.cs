using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// Resolves <see cref="IRequestCollector"/> implementations by <see cref="IRequestCollector.AdapterId"/>
/// (DI: the registered <see cref="IEnumerable{T}"/> of collectors, ActionHandlerRegistry
/// precedent — last registration wins on a duplicate id, logged).
///
/// N4 (Wave-7a fixes): the shipped adapters are <c>manual</c> (no-op poller, 10E-a),
/// <c>graph</c> (M365 mail/teams, 10E-b), <c>jira</c> + <c>gitlab</c> (Wave 7a) and
/// <c>worklog</c> (the built-in daily WorkLogSubmission collector). An UNREGISTERED
/// adapter (a future one, or a misspelling) is a SKIP, never a crash: the collector
/// service logs "adapter not registered yet" and keeps running (the rest of the task
/// types keep collecting — §6.10 "invalid configs are logged and skipped, the rest of
/// the system keeps running").
/// </summary>
public sealed class RequestCollectorRegistry
{
    private readonly IReadOnlyDictionary<string, IRequestCollector> _collectors;
    private readonly ILogger<RequestCollectorRegistry> _logger;

    public RequestCollectorRegistry(
        IEnumerable<IRequestCollector> collectors,
        ILogger<RequestCollectorRegistry>? logger = null)
    {
        _logger = logger ?? NullLogger<RequestCollectorRegistry>.Instance;

        // Last registration wins on a duplicate id (test overrides use that) — same
        // discipline as ActionHandlerRegistry; the shadowing is logged, never silent.
        var map = new Dictionary<string, IRequestCollector>(StringComparer.OrdinalIgnoreCase);
        foreach (var collector in collectors)
        {
            if (map.TryGetValue(collector.AdapterId, out var previous))
                _logger.LogWarning(
                    "request collector '{AdapterId}' registered twice — '{First}' is replaced by '{Second}'",
                    collector.AdapterId, previous.GetType().Name, collector.GetType().Name);
            map[collector.AdapterId] = collector;
        }
        _collectors = map;
    }

    /// <summary>The registered adapter ids (diagnostics/tests).</summary>
    public IReadOnlyCollection<string> RegisteredIds => _collectors.Keys.ToList();

    public bool TryResolve(string adapterId, out IRequestCollector collector)
    {
        if (!string.IsNullOrWhiteSpace(adapterId) &&
            _collectors.TryGetValue(adapterId.Trim(), out var found) && found is not null)
        {
            collector = found;
            return true;
        }
        collector = null!;
        return false;
    }
}
