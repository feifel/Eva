using Eva.Backend.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Actions;

/// <summary>
/// The action-handler registry (§6.8: "a small registry of executable proposals").
/// Resolves <see cref="IActionHandler"/> by id and executes proposals through it.
///
/// Failure discipline (binding): an unknown handler id or ANY exception escaping a
/// handler surfaces as a FAILED <see cref="ActionOutcome"/> — the registry never
/// throws at its callers (the execution API, the chat confirmation and the scheduler
/// all rely on that). Cancellation is the one exception: an already-cancelled token
/// propagates (client gone — no outcome may be logged for a dead request).
/// </summary>
public sealed class ActionHandlerRegistry
{
    private readonly IReadOnlyDictionary<string, IActionHandler> _handlers;
    private readonly ILogger<ActionHandlerRegistry> _logger;

    public ActionHandlerRegistry(
        IEnumerable<IActionHandler> handlers,
        ILogger<ActionHandlerRegistry>? logger = null)
    {
        _logger = logger ?? NullLogger<ActionHandlerRegistry>.Instance;

        // Last registration wins on a duplicate id (test overrides use that); log the
        // shadowing so a mis-wired DI never hides silently.
        var map = new Dictionary<string, IActionHandler>(StringComparer.OrdinalIgnoreCase);
        foreach (var handler in handlers)
        {
            if (map.TryGetValue(handler.Id, out var previous))
                _logger.LogWarning(
                    "action handler '{Id}' registered twice — '{First}' is replaced by '{Second}'",
                    handler.Id, previous.GetType().Name, handler.GetType().Name);
            map[handler.Id] = handler;
        }
        _handlers = map;

        var missing = ActionHandlerIds.V1.Where(id => !map.ContainsKey(id)).ToList();
        if (missing.Count > 0)
            _logger.LogWarning("action-handler registry is missing v1 handlers: {Missing}",
                string.Join(", ", missing));
    }

    /// <summary>The registered handler ids (diagnostics/tests).</summary>
    public IReadOnlyCollection<string> RegisteredIds => _handlers.Keys.ToList();

    public bool TryResolve(string handlerId, out IActionHandler handler)
    {
        if (!string.IsNullOrWhiteSpace(handlerId) &&
            _handlers.TryGetValue(handlerId.Trim(), out var found) && found is not null)
        {
            handler = found;
            return true;
        }
        handler = null!;
        return false;
    }

    /// <summary>
    /// Executes one proposal. Unknown handler → failed outcome; handler exception →
    /// failed outcome (logged); cancellation propagates.
    /// </summary>
    public async Task<ActionOutcome> ExecuteAsync(ActionProposal proposal, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(proposal);

        if (!TryResolve(proposal.HandlerId, out var handler))
        {
            _logger.LogWarning("no action handler registered for '{HandlerId}'", proposal.HandlerId);
            return new ActionOutcome(
                Success: false,
                Error: $"no action handler '{proposal.HandlerId}' is registered");
        }

        try
        {
            return await handler.ExecuteAsync(proposal, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // client/host gone — nothing to log
        }
        catch (Exception ex)
        {
            // The backstop: a handler that forgot its own try/catch still yields a
            // clean failed outcome (logged back onto the todo), never a 500.
            _logger.LogError(ex, "action handler '{HandlerId}' threw — recording a failed outcome",
                proposal.HandlerId);
            return new ActionOutcome(Success: false, Error: ex.Message);
        }
    }
}
