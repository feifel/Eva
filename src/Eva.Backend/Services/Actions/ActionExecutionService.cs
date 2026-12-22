using System.Collections.Concurrent;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Todos;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Actions;

/// <summary>Outcome of <see cref="ActionExecutionService.ExecuteAsync"/> — the API and
/// the chat confirmation map it to their own shapes (404/409/200 vs. a chat message).</summary>
public enum ActionExecutionStatus
{
    /// <summary>No action with that id exists (→ 404).</summary>
    NotFound,

    /// <summary>The action is not pending (already handled) or is being executed right
    /// now (single-flight guard) (→ 409).</summary>
    Conflict,

    /// <summary>The action was executed (or failed) and the outcome is logged.</summary>
    Completed,
}

/// <summary>What one execution did — everything the caller needs to report it.</summary>
public sealed record ActionExecutionResult(
    ActionExecutionStatus Status,
    string? ConflictReason,
    string TodoId,
    string? TodoTitle,
    string ActionId,
    string? ActionTitle,
    string HandlerId,
    bool Success,
    string? OutcomeText,
    string? Error);

/// <summary>
/// The single execution path for action proposals (§6.8 "ok, please do this"):
/// look the action up ACROSS todos, guard against double execution (one in-flight
/// execution per action id), run it through the <see cref="ActionHandlerRegistry"/>
/// and log the outcome back onto the todo (§6.7: outcomes are logged back onto the
/// todo — via <see cref="ITodoService.SetActionOutcomeAsync"/>, which fires the
/// <c>todo-updated</c> SSE event itself).
///
/// Used by BOTH entry points so they can never drift: <c>POST /api/actions/{id}/execute</c>
/// (the TODO-tab "Do it", no conversation binding) and the chat confirmation path
/// (bound to the conversation).
/// </summary>
public sealed class ActionExecutionService
{
    private readonly TodoRepository _repository;
    private readonly ITodoService _todos;
    private readonly ActionHandlerRegistry _registry;
    private readonly ILogger<ActionExecutionService> _logger;

    /// <summary>Single-flight guard: one in-flight execution per action id.</summary>
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.Ordinal);

    public ActionExecutionService(
        TodoRepository repository,
        ITodoService todos,
        ActionHandlerRegistry registry,
        ILogger<ActionExecutionService>? logger = null)
    {
        _repository = repository;
        _todos = todos;
        _registry = registry;
        _logger = logger ?? NullLogger<ActionExecutionService>.Instance;
    }

    public async Task<ActionExecutionResult> ExecuteAsync(string actionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(actionId))
            throw new ArgumentException("actionId is required", nameof(actionId));

        var row = await _repository.FindActionAsync(actionId, ct);
        if (row is null)
            return new ActionExecutionResult(
                ActionExecutionStatus.NotFound, null,
                TodoId: string.Empty, TodoTitle: null,
                ActionId: actionId, ActionTitle: null, HandlerId: string.Empty,
                Success: false, OutcomeText: null, Error: null);

        if (!TodoVocabulary.TryParseActionStatus(row.Status, out var status) || status != TodoActionStatus.Pending)
            return Conflict(row, $"action is already {row.Status}");

        // Single-flight: a second request (or a double click) while the first runs is
        // a conflict — the action executes EXACTLY once.
        if (!_inFlight.TryAdd(actionId, 0))
            return Conflict(row, "action is already being executed");

        try
        {
            var proposal = new ActionProposal(
                Id: row.Id,
                HandlerId: row.HandlerId,
                Title: row.Title ?? string.Empty,
                Body: row.Body,
                Context: TodoActionContext.Parse(row.Context));

            var outcome = await _registry.ExecuteAsync(proposal, ct);

            // Log the outcome back onto the todo (§6.8). A null return means the todo
            // was deleted mid-execution — the execution itself still happened; report
            // it, warn about the lost log (the vault file is gone anyway).
            var logged = await _todos.SetActionOutcomeAsync(
                row.TodoId,
                row.Id,
                outcome.Success ? TodoActionStatus.Executed : TodoActionStatus.Failed,
                outcome.ResultText,
                outcome.Error,
                ct);
            if (logged is null)
                _logger.LogWarning(
                    "action {ActionId} executed but todo {TodoId} vanished — outcome not logged",
                    row.Id, row.TodoId);

            var todoTitle = (await _todos.GetAsync(row.TodoId, ct))?.Title;

            _logger.LogInformation(
                "action {ActionId} ({HandlerId}) executed: success={Success} todo={TodoId}",
                row.Id, row.HandlerId, outcome.Success, row.TodoId);

            return new ActionExecutionResult(
                ActionExecutionStatus.Completed, null,
                row.TodoId, todoTitle,
                row.Id, row.Title, row.HandlerId,
                outcome.Success, outcome.ResultText, outcome.Error);
        }
        finally
        {
            _inFlight.TryRemove(actionId, out _);
        }
    }

    private static ActionExecutionResult Conflict(TodoActionRow row, string reason) =>
        new(ActionExecutionStatus.Conflict, reason,
            row.TodoId, null,
            row.Id, row.Title, row.HandlerId,
            Success: false, OutcomeText: null, Error: reason);
}
