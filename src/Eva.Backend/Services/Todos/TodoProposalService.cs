using System.Text.RegularExpressions;
using Eva.Backend.Services.M365;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Todos;

/// <summary>
/// One image to persist with a todo's TodoFollowUp request (Wave 4-prep, §5.2 "Add to
/// Todo list persists the screenshot"): the display name + the RAM bytes of an
/// attachment-list image. The persistence (request data folder, sanitized names, size
/// cap) is the explicit user-attached exception to §6.1's RAM-only rule — the same
/// exception template-8 carried.
/// </summary>
public sealed record TodoImageAttachment(string OriginalName, byte[] Content);

/// <summary>
/// Proposal generation (§5.5: "every todo shows at least one AI-proposed next
/// action"). After a todo is created through ANY path (API quick-add, the
/// <c>todo.create</c> handler, the voice accept path),
/// <see cref="EnsureProposalsAsync"/> guarantees the proposal: since Phase 10D-2a
/// the target is the REQUEST PIPELINE — a <c>TodoFollowUp</c> request born-proposed
/// in <c>02-AiActionProposals</c> (source.reference = the todo id, request.md =
/// the todo's title/body, one <c>action-NN.md</c> per proposed action with the
/// handler context as flat-YAML payload). The LLM leg is unchanged:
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
/// pipeline without models. Idempotence: a todo that already carries a
/// <c>TodoFollowUp</c> request (ANY status — <c>source_ref</c> lookup) or a legacy
/// pending action is left alone (no duplicates on repeated Ensure calls).
///
/// <para><b>Phase 10D-2a (structural re-point):</b> this service NO LONGER attaches
/// legacy <c>actions:</c> frontmatter entries — the shared
/// <see cref="ITodoService.AddActionAsync"/> seam stays alive for the MANUAL action
/// API and the handlers (deliberately not frozen), but the producer path is the
/// request pipeline. The legacy pending actions were migrated one-time by
/// <see cref="LegacyProposalMigrationService"/>.</para>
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
    private readonly RequestPipelineService _requests;
    private readonly RequestRepository _requestRepository;
    private readonly ILogger<TodoProposalService> _logger;

    public TodoProposalService(
        ILlmProvider provider,
        ITodoService todos,
        RequestPipelineService requests,
        RequestRepository requestRepository,
        ILogger<TodoProposalService>? logger = null,
        M365Options? m365 = null,
        VaultStore? vault = null)
    {
        _m365 = m365 ?? new M365Options();
        _provider = provider;
        _todos = todos;
        _requests = requests;
        _requestRepository = requestRepository;
        _logger = logger ?? NullLogger<TodoProposalService>.Instance;
        _vault = vault;
    }

    private readonly M365Options _m365;

    /// <summary>The vault — image persistence (Wave 4-prep), the SAME raw VaultStore
    /// the collector injects for its inbound attachment writes. Null in chat-only
    /// test rigs; production DI always supplies it.</summary>
    private readonly VaultStore? _vault;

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
    /// Ensures the todo carries the ≥1-proposal guarantee (Phase 10D-2a: as a
    /// <c>TodoFollowUp</c> request born-proposed in <c>02-AiActionProposals</c> —
    /// source.reference = the todo id). Returns how many proposed actions the request
    /// carries (0 = unknown todo, already-proposed todo, or the create failed — logged).
    /// Idempotent: an existing <c>TodoFollowUp</c> request (ANY status, sourceRef
    /// lookup) OR a legacy pending action short-circuits.
    /// </summary>
    public Task<int> EnsureProposalsAsync(string todoId, CancellationToken ct = default) =>
        EnsureProposalsAsync(todoId, null, ct);

    /// <summary>
    /// Wave 4-prep overload (§5.2 "Add to Todo list"): carries the todo's image
    /// attachments — after the TodoFollowUp request is born-proposed they are
    /// persisted into its data folder (sanitized names, §6.10 size cap, ONE batched
    /// commit, references in <c>request.md</c>) and the <c>todo.create</c> action
    /// payloads (when the proposal pass offers one) gain an <c>attachments</c> key
    /// pointing at the persisted files. Everything is BEST-EFFORT: a failed
    /// persistence is logged, never fails the quick-add (the todo + its proposals
    /// are already durable).
    /// </summary>
    public async Task<int> EnsureProposalsAsync(
        string todoId,
        IReadOnlyList<TodoImageAttachment>? images,
        CancellationToken ct)
    {
        var todo = await _todos.GetAsync(todoId, ct);
        if (todo is null)
            return 0;

        if (todo.Actions.Any(a => a.Status == TodoActionStatus.Pending))
            return 0; // idempotent — a live legacy proposal already exists

        if (await _requestRepository.ExistsBySourceRefAsync("TodoFollowUp", todoId, ct))
            return 0; // idempotent — the todo already earned its follow-up request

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

        var selected = proposals.Take(MaxProposals).ToList();
        var proposeActions = selected
            .Select(p => new ProposeActionInput(
                p.HandlerId,
                p.Title,
                RequestActionPayload.Build(PayloadValues(p.Context, p.Title, p.Body))))
            .ToList();

        try
        {
            var record = await _requests.CreateWithProposalAsync(
                new CreateRequestInput(
                    TaskType: "TodoFollowUp",
                    Subject: todo.Title,
                    Body: todo.Body,
                    Priority: null,
                    ExternalId: "todo:" + todoId,
                    Participants: null,
                    Source: new RequestSource("todo", todoId, null)),
                proposeActions,
                model: _provider.Info.Id,
                ct: ct);

            _logger.LogInformation(
                "todo {Id}: TodoFollowUp request {RequestId} proposed ({Actions} actions)",
                todoId, record.Id, proposeActions.Count);

            if (images is { Count: > 0 })
                await PersistImagesAsync(record, images, proposeActions, ct);

            return proposeActions.Count;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "could not create the TodoFollowUp request for todo {Id}", todoId);
            return 0;
        }
    }

    /// <summary>
    /// Persists the todo's image attachments into its TodoFollowUp request's data
    /// folder (Wave 4-prep, §6.10 "Attachments"): the OUTBOUND writer
    /// (<see cref="RequestAttachments.WriteOutboundAsync"/> — sanitized + collision-free
    /// names, never overwrite, the per-task-type size cap → placeholder note), relative
    /// references in <c>request.md</c> (self-contained folder) and ONE Git commit for
    /// the whole request ("requests: todo attachments for &lt;id&gt;" — never per file),
    /// the SAME discipline as the collector's inbound path. Runs strictly AFTER the
    /// create transaction returned (its gate is closed — no deadlock).
    ///
    /// The <c>todo.create</c> actions among the proposals carry the references (an
    /// <c>attachments</c> payload key, comma-joined relative paths — other handlers
    /// ignore unknown payload keys); the rewrite goes through the pipeline's refine
    /// seam (gated, committed, audited). Best-effort throughout: a failure is logged
    /// and never escapes (the request + proposals are already durable).
    /// </summary>
    private async Task PersistImagesAsync(
        RequestRecord record,
        IReadOnlyList<TodoImageAttachment> images,
        IReadOnlyList<ProposeActionInput> actions,
        CancellationToken ct)
    {
        if (_vault is null)
        {
            _logger.LogWarning(
                "todo {TodoId}: no request vault wired — the {Count} image attachment(s) of " +
                "TodoFollowUp request {RequestId} are NOT persisted",
                record.Subject, images.Count, record.Id);
            return;
        }

        // TodoFollowUp has no collector config of its own — the §6.10 default cap
        // (25 MB) applies; a config-driven cap can follow when the type gets one.
        var maxAttachmentMb = RequestAttachments.DefaultMaxAttachmentMb;
        var results = new List<AttachmentWriteResult>();
        foreach (var image in images)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                results.Add(await RequestAttachments.WriteOutboundAsync(
                    _vault, record.DataPath, image.OriginalName, image.Content,
                    maxAttachmentMb, ct));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "todo {TodoId}: image attachment '{Name}' ({Bytes} bytes) could not be " +
                    "written into {TaskType}/{RequestId} — the todo keeps its proposals without it",
                    record.Subject, RequestAttachments.SanitizeName(image.OriginalName),
                    image.Content.Length, record.TaskType, record.Id);
            }
        }

        if (results.Count == 0)
            return;

        if (!await RequestAttachments.AppendReferencesAsync(_vault, record.DataPath, results, ct))
            _logger.LogWarning(
                "todo {TodoId}: could not reference the attachments in {TaskType}/{RequestId}'s " +
                "request.md (external change?) — the files are on disk",
                record.Subject, record.TaskType, record.Id);

        try
        {
            await _vault.CommitPendingAsync($"requests: todo attachments for {record.Id}", ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "todo {TodoId}: could not commit the attachments of {TaskType}/{RequestId} — " +
                "the startup flush will", record.Subject, record.TaskType, record.Id);
        }

        // The todo.create actions carry the references (best effort — one refine per
        // such action; the pipeline seam validates, commits and audits the rewrite).
        // The CURRENT payload is the one the proposal pass built (actions[i].Payload)
        // — no re-read needed: nothing else touched the file between creation and here.
        var references = string.Join(", ", results.Select(r => r.Reference));
        for (var i = 0; i < actions.Count; i++)
        {
            if (!actions[i].Skill.Equals(ActionHandlerIds.TodoCreate, StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                var actionId = RequestActionFile.BuildId(i + 1);
                var line = RequestActionPayload.Line("attachments", references);
                var payload = actions[i].Payload;
                await _requests.RefineActionAsync(
                    record.TaskType, record.Id, actionId,
                    summary: null,
                    payload: string.IsNullOrWhiteSpace(payload) ? line : payload + "\n" + line,
                    ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "todo {TodoId}: could not attach the reference to a todo.create action of " +
                    "{TaskType}/{RequestId} — request.md still references the files",
                    record.Subject, record.TaskType, record.Id);
            }
        }
    }

    /// <summary>
    /// Builds the flat payload values for a proposed action: the handler context keys
    /// PLUS the action's display fields (title/body — <c>todo.create</c> reads them;
    /// other handlers ignore unknown keys). An existing context key wins. Shared by
    /// the live proposal path and the legacy migration (Phase 10D-2a).
    /// </summary>
    public static List<KeyValuePair<string, string?>> PayloadValues(
        IReadOnlyDictionary<string, string>? context, string? title, string? body)
    {
        var values = new List<KeyValuePair<string, string?>>();
        if (context is not null)
        {
            foreach (var pair in context)
                values.Add(new KeyValuePair<string, string?>(pair.Key, pair.Value));
        }

        var hasTitle = context?.Keys.Any(k => string.Equals(k, "title", StringComparison.OrdinalIgnoreCase)) ?? false;
        var hasBody = context?.Keys.Any(k => string.Equals(k, "body", StringComparison.OrdinalIgnoreCase)) ?? false;
        if (!hasTitle && !string.IsNullOrWhiteSpace(title))
            values.Add(new KeyValuePair<string, string?>("title", title));
        if (!hasBody && !string.IsNullOrWhiteSpace(body))
            values.Add(new KeyValuePair<string, string?>("body", body));

        return values;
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
