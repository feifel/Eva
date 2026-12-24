using Eva.Backend.Abstractions;
using Eva.Backend.Services.Todos;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Actions;

/// <summary>
/// <c>todo.create</c> (§6.8: "add/extend a todo") — creates a new todo from the
/// proposal, or EXTENDS an existing one when the context carries a <c>todoId</c>:
/// <list type="bullet">
///   <item><c>title</c> — new-todo title (falls back to the proposal title);</item>
///   <item><c>body</c> — new-todo body / note appended to the extended todo;</item>
///   <item><c>project</c>, <c>due</c> — optional fields on both paths;</item>
///   <item><c>todoId</c> — extend this todo instead of creating one.</item>
/// </list>
/// The newly created todo gets its own proposals attached (the "every todo shows at
/// least one AI-proposed next action" requirement, §5.5) — best effort, never fails
/// the execution itself.
/// </summary>
public sealed class TodoCreateActionHandler : IActionHandler
{
    public const string HandlerId = ActionHandlerIds.TodoCreate;

    private readonly ITodoService _todos;
    private readonly TodoProposalService? _proposals;
    private readonly ILogger<TodoCreateActionHandler> _logger;

    public TodoCreateActionHandler(
        ITodoService todos,
        TodoProposalService? proposals = null,
        ILogger<TodoCreateActionHandler>? logger = null)
    {
        _todos = todos;
        _proposals = proposals;
        _logger = logger ?? NullLogger<TodoCreateActionHandler>.Instance;
    }

    public string Id => HandlerId;

    public async Task<ActionOutcome> ExecuteAsync(ActionProposal proposal, CancellationToken ct = default)
    {
        var context = proposal.Context ?? EmptyContext;

        // -- extend path ---------------------------------------------------------------------
        if (TodoActionContext.TryGet(context, "todoId", out var todoId))
        {
            var existing = await _todos.GetAsync(todoId, ct);
            if (existing is null)
                return new ActionOutcome(false, Error: $"todo '{todoId}' not found — nothing to extend");

            TodoActionContext.TryGet(context, "body", out var extendNote);
            TodoActionContext.TryGet(context, "due", out var extendDue);
            TodoActionContext.TryGet(context, "project", out var extendProject);

            try
            {
                var extended = await _todos.ExtendAsync(todoId, extendNote, extendDue, extendProject, ct);
                if (extended is null)
                    return new ActionOutcome(false, Error: $"todo '{todoId}' not found — nothing to extend");

                return new ActionOutcome(true,
                    ResultText: $"Todo extended: {extended.Title} ({extended.Id})");
            }
            catch (ArgumentException ex)
            {
                return new ActionOutcome(false, Error: ex.Message);
            }
        }

        // -- create path ---------------------------------------------------------------------
        if (!TodoActionContext.TryGet(context, "title", out var title) &&
            string.IsNullOrWhiteSpace(proposal.Title))
            return new ActionOutcome(false, Error: "todo.create needs a title (context 'title' or the proposal title)");

        title = string.IsNullOrWhiteSpace(title) ? proposal.Title!.Trim() : title.Trim();
        TodoActionContext.TryGet(context, "body", out var body);
        TodoActionContext.TryGet(context, "project", out var project);
        TodoActionContext.TryGet(context, "due", out var due);

        // Provenance (§6.7 `source` field): the producer MAY carry a `source` hint
        // in the payload (VoiceTodoExtractionService does — its voice todos must
        // stay source=voice). The executor bridge is deliberately THIN (no
        // synthesis), so the payload carries the data and THIS handler is what
        // maps it. An invalid hint is a producer bug → honest failed outcome,
        // never a silent default.
        TodoSource? source = null;
        if (TodoActionContext.TryGet(context, "source", out var sourceRaw) &&
            !string.IsNullOrWhiteSpace(sourceRaw))
        {
            try
            {
                source = TodoVocabulary.ParseSource(sourceRaw);
            }
            catch (ArgumentException)
            {
                return new ActionOutcome(false, Error:
                    $"todo.create got an invalid source '{sourceRaw}' " +
                    $"(expected one of: {string.Join(", ", TodoVocabulary.Sources)})");
            }
        }

        TodoRecord created;
        try
        {
            created = await _todos.CreateAsync(
                new TodoCreateInput(title, body, source, project, due), ct);
        }
        catch (ArgumentException ex)
        {
            return new ActionOutcome(false, Error: ex.Message);
        }

        _logger.LogInformation("todo.create handler created todo {Id}", created.Id);

        // The new todo earns its own proposals (§5.5) — best effort, the execution
        // outcome never depends on it.
        if (_proposals is not null)
        {
            try
            {
                await _proposals.EnsureProposalsAsync(created.Id, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "proposal attachment failed for newly created todo {Id}", created.Id);
            }
        }

        return new ActionOutcome(true,
            ResultText: $"Todo created: {created.Title} ({created.Id})");
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyContext =
        new Dictionary<string, string>(StringComparer.Ordinal);
}
