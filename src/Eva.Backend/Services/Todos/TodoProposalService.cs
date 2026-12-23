using System.Text.RegularExpressions;
using Eva.Backend.Services.M365;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Todos;

/// <summary>
/// Proposal generation (§5.5: "every todo shows at least one AI-proposed next
/// action"). After a todo is created through ANY path (API quick-add, the
/// <c>todo.create</c> handler, — and Unit 2's voice extraction will call this too),
/// <see cref="EnsureProposalsAsync"/> attaches ≥1 pending proposal:
///
/// <list type="number">
///   <item>the configured <see cref="ILlmProvider"/> answers the strict-JSON proposal
///     prompt (temperature 0);</item>
///   <item><see cref="TodoProposalParser"/> validates the answer (registered handler
///     ids, required context keys, caps) — the same defensive discipline as the §6.1
///     vision parser;</item>
///   <item>ANY failure (malformed JSON, unknown handler, provider down) falls back to
///     the DETERMINISTIC proposal — due date set → <c>todo.schedule_reminder</c>
///     (09:00 UTC on the due date), else <c>text.copy</c> of title+body. Zero
///     proposals is not an allowed outcome.</item>
/// </list>
///
/// The MockProvider answers proposal requests with a valid deterministic proposal
/// (marker-dispatched, chat untouched — §13), so tests and demos exercise the whole
/// pipeline without models. Attach is idempotent: a todo that already carries a
/// pending proposal is left alone (no duplicates on repeated Ensure calls).
/// </summary>
public sealed class TodoProposalService
{
    /// <summary>Upper bound of proposals attached per todo (prompt asks for up to 3).</summary>
    public const int MaxProposals = 3;

    /// <summary>Reminder fallback: 09:00 UTC on the due date — the "morning of" convention.</summary>
    private static readonly TimeOnly FallbackReminderTime = new(9, 0, 0);

    /// <summary>Cap for the fallback text.copy payload (keeps the context under the 8 KB limit).</summary>
    private const int FallbackTextLimit = 4000;

    /// <summary>
    /// Bound on the inline LLM leg (M2 fix): quick-add / accept / chat-confirm are
    /// synchronous user paths — a hung provider must cost at most this long before
    /// the deterministic fallback answers.
    /// </summary>
    private static readonly TimeSpan LlmTimeout = TimeSpan.FromSeconds(15);

    private readonly ILlmProvider _provider;
    private readonly ITodoService _todos;
    private readonly ILogger<TodoProposalService> _logger;

    public TodoProposalService(
        ILlmProvider provider,
        ITodoService todos,
        ILogger<TodoProposalService>? logger = null,
        M365Options? m365 = null)
    {
        _m365 = m365 ?? new M365Options();
        _provider = provider;
        _todos = todos;
        _logger = logger ?? NullLogger<TodoProposalService>.Instance;
    }

    private readonly M365Options _m365;

    /// <summary>
    /// Model output for draft actions: dropped unless the feature is on, and recipients
    /// survive only if the address literally occurs in the todo's title or body.
    /// </summary>
    internal IReadOnlyList<ProposedAction> Vet(TodoRecord todo, IReadOnlyList<ProposedAction> proposals)
    {
        var text = todo.Title + "\n" + todo.Body;
        var result = new List<ProposedAction>();
        foreach (var proposal in proposals)
        {
            var teams = proposal.HandlerId.Equals(ActionHandlerIds.TeamsDraft, StringComparison.OrdinalIgnoreCase);
            if (!teams && !proposal.HandlerId.Equals(ActionHandlerIds.MailDraft, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(proposal);
                continue;
            }
            if (!_m365.Offers(proposal.HandlerId))
                continue;

            var context = proposal.Context?.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal)
                          ?? new Dictionary<string, string>(StringComparer.Ordinal);
            var to = string.Empty;
            foreach (var key in context.Keys.Where(k => k.Equals("to", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                to = string.Join(", ", context[key]
                    .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(address => Regex.IsMatch(text,
                        @"(?<![\w.+-])" + Regex.Escape(address) + @"(?![\w+-]|\.\w)", RegexOptions.IgnoreCase)));
                context.Remove(key);
            }
            if (to.Length > 0)
                context["to"] = to;
            else if (teams)
                continue;
            result.Add(proposal with { Context = context });
        }
        return result;
    }

    /// <summary>
    /// Ensures the todo carries ≥1 pending proposal. Returns how many were attached
    /// (0 = unknown todo, already-proposed todo, or every attach failed — logged).
    /// </summary>
    public async Task<int> EnsureProposalsAsync(string todoId, CancellationToken ct = default)
    {
        var todo = await _todos.GetAsync(todoId, ct);
        if (todo is null)
            return 0;

        if (todo.Actions.Any(a => a.Status == TodoActionStatus.Pending))
            return 0; // idempotent — a live proposal already exists

        IReadOnlyList<ProposedAction> proposals;
        try
        {
            proposals = await GenerateAsync(todo, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // GenerateAsync already falls back internally; this is the belt-and-braces
            // path so a todo NEVER ends up without suggestions because of a surprise.
            _logger.LogWarning(ex, "proposal generation failed for todo {Id} — deterministic fallback", todoId);
            proposals = Fallback(todo);
        }

        var attached = 0;
        foreach (var proposal in proposals.Take(MaxProposals))
        {
            try
            {
                await _todos.AddActionAsync(todoId, new NewTodoAction(
                    proposal.HandlerId,
                    proposal.Title,
                    proposal.Body,
                    proposal.Context is null ? null : TodoActionContext.Serialize(proposal.Context),
                    ConversationId: null,
                    Id: Guid.NewGuid().ToString("N")), ct);
                attached++;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "could not attach proposal '{HandlerId}' to todo {Id}",
                    proposal.HandlerId, todoId);
            }
        }

        if (attached == 0)
            _logger.LogWarning("todo {Id} got NO proposals — every attach attempt failed", todoId);

        return attached;
    }

    /// <summary>
    /// LLM path → strict parse → validated proposals; ANY failure falls back to the
    /// deterministic proposal (never throws except cancellation).
    /// </summary>
    public async Task<IReadOnlyList<ProposedAction>> GenerateAsync(TodoRecord todo, CancellationToken ct = default)
    {
        try
        {
            var request = new LlmRequest(
                Messages: [new LlmMessage("user", TodoProposalPrompts.Build(todo,
                    _m365.Offers(ActionHandlerIds.MailDraft), _m365.Offers(ActionHandlerIds.TeamsDraft)))],
                Temperature: 0, Background: true);

            // M2 (code review phase 5): this runs on SYNCHRONOUS user paths
            // (quick-add awaits it, accept holds the gate, chat-confirm executes
            // it) — a busy/hung provider must not stall those indefinitely. Bound
            // the LLM leg; on timeout the deterministic fallback preserves the
            // "≥1 proposal, never zero" contract by design.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(LlmTimeout);

            var response = await _provider.CompleteAsync(request, timeout.Token);
            var vetted = Vet(todo, TodoProposalParser.Parse(response.Text));
            return vetted.Count > 0 ? vetted : Fallback(todo);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Linked timeout fired (not a caller disconnect) → degrade, don't throw.
            _logger.LogWarning(
                "LLM proposal path timed out after {Seconds}s ({Provider}) — using the deterministic fallback",
                LlmTimeout.TotalSeconds, _provider.Info.Id);
            return Fallback(todo);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "LLM proposal path failed ({Provider}) — using the deterministic fallback",
                _provider.Info.Id);
            return Fallback(todo);
        }
    }

    /// <summary>
    /// The deterministic fallback (§5.5 hard requirement): due date set →
    /// <c>todo.schedule_reminder</c> (09:00 UTC on the due date); otherwise
    /// <c>text.copy</c> of title (+body). Always exactly one valid proposal.
    /// </summary>
    public static IReadOnlyList<ProposedAction> Fallback(TodoRecord todo)
    {
        if (!string.IsNullOrWhiteSpace(todo.Due) &&
            DateOnly.TryParse(todo.Due, System.Globalization.CultureInfo.InvariantCulture,
                out var dueDate))
        {
            var dueAt = new DateTimeOffset(dueDate.ToDateTime(FallbackReminderTime), TimeSpan.Zero);

            return
            [
                new ProposedAction(
                    ActionHandlerIds.TodoScheduleReminder,
                    Title: $"Remind me about '{Truncate(todo.Title, 120)}'",
                    Body: null,
                    Context: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["dueAt"] = dueAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                    }),
            ];
        }

        var text = string.IsNullOrWhiteSpace(todo.Body)
            ? todo.Title
            : todo.Title + "\n\n" + todo.Body;

        return
        [
            new ProposedAction(
                ActionHandlerIds.TextCopy,
                Title: "Copy to clipboard",
                Body: null,
                Context: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["text"] = Truncate(text, FallbackTextLimit),
                }),
        ];
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : string.Concat(value.AsSpan(0, max), "…");
}
