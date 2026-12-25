using System.Globalization;
using System.Text.Json;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Todos;

/// <summary>
/// Wave 5a (SPECS.md §16): todos ARE <c>ToDo</c> requests — this facade implements the
/// wire-stable <see cref="ITodoService"/> surface (the <c>/api/todos</c> contract is
/// UNCHANGED for the UI) over the request pipeline. The durable form of a todo is a
/// <c>ToDo</c>-task-type request data folder; the todo-owned fields (due/project/
/// attachment metadata + the user-verification <c>done</c> flag) ride the optional
/// <c>todo</c> metadata extension, ORTHOGONAL to the request lifecycle (the stage
/// describes the AI workflow; the done flag describes the user's verification).
///
/// <list type="bullet">
///   <item><b>Delete = discard:</b> <see cref="RequestPipelineService.DiscardAsync"/>
///     (any state → rejected, every pointer gone, data folder kept); rejected requests
///     are excluded from the todo list — the data folder stays as the audit record.</item>
///   <item><b>Actions:</b> proposals attach as pipeline actions (payload = flat YAML);
///     the wire <c>TodoActionDto</c> maps them back (Skill→HandlerId, Summary→Title,
///     payload body→Body, payload→Context JSON; proposed→pending, approved→approved
///     (the executor has not booked the outcome yet — m1), executed→executed,
///     failed→failed, rejected→rejected). The LIST view carries the bulk
///     action rows (no payload column in the mirror) — the DETAIL view is vault-first
///     and carries the full payload.</item>
///   <item><b>q-search:</b> LIKE over subject+body (requests have no FTS — §16
///     documented deviation); the caller sanitizes the query.</item>
///   <item><b>Legacy action-outcome writes</b> (<see cref="SetActionOutcomeAsync"/> /
///     <see cref="SetActionOutcomesBatchAsync"/>) route to the LEGACY store's durable
///     RMW (review MAJOR-1): the migration is kill-switchable and per-todo-isolated,
///     so failed/skipped todos keep their <c>todos/</c> file AND cache row — and the
///     legacy consumers (<see cref="Eva.Backend.Services.Actions.ActionExecutionService"/>,
///     the reminder sweep) inject THIS facade. The outcome lands in the legacy record (null = the
///     todo/action is unknown — the legacy wire semantics). Outcomes of REQUEST
///     actions are booked by <see cref="Requests.RequestActionExecutionService"/>
///     through the gated pipeline seam, never here.</item>
/// </list>
/// </summary>
public sealed class TodoRequestFacade : ITodoService
{
    /// <summary>The task type every todo lives under (§6.10 — one folder per type).
    /// Derived from <see cref="TaskTypeNames.TodoTaskType"/> — the proposer scan
    /// skips this type because the inline proposal pass owns it.</summary>
    public const string TaskType = TaskTypeNames.TodoTaskType;

    /// <summary>Upper bound of the todo list query (the legacy store was unbounded;
    /// the cache query is paginated — 1000 is far beyond any realistic todo list).</summary>
    public const int ListLimit = 1000;

    private readonly RequestPipelineService _requests;
    private readonly RequestRepository _repository;
    private readonly ILogger<TodoRequestFacade> _logger;

    /// <summary>The LEGACY todo store (review MAJOR-1) — durable RMW for action
    /// outcomes of migration-failed/skipped legacy todos. Null in chat-only rigs:
    /// the legacy outcome path then reports "unknown todo" (null), the pre-Wave-5a
    /// degraded behavior. Production DI always supplies it.</summary>
    private readonly TodoVaultService? _todoVault;

    /// <summary>Event hub for the legacy <c>todo-updated</c> SSE event (wire parity
    /// with the legacy <see cref="TodoService"/> outcome writes). Null → no event.</summary>
    private readonly EvaEventHub? _events;

    public TodoRequestFacade(
        RequestPipelineService requests,
        RequestRepository repository,
        ILogger<TodoRequestFacade>? logger = null,
        TodoVaultService? todoVault = null,
        EvaEventHub? events = null)
    {
        _requests = requests;
        _repository = repository;
        _logger = logger ?? NullLogger<TodoRequestFacade>.Instance;
        _todoVault = todoVault;
        _events = events;
    }

    // -- reads --------------------------------------------------------------------------------

    public async Task<IReadOnlyList<TodoRecord>> ListAsync(
        string? status, string? source, string? project, string? q, CancellationToken ct = default)
    {
        bool? done = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            try { done = TodoVocabulary.ParseStatus(status) == TodoStatus.Done; }
            catch (ArgumentException) { done = null; } // the endpoint validates first — defensive
        }

        var rows = await _repository.QueryTodosAsync(
            done,
            string.IsNullOrWhiteSpace(source) ? null : source,
            string.IsNullOrWhiteSpace(project) ? null : project,
            string.IsNullOrWhiteSpace(q) ? null : q,
            offset: 0, limit: ListLimit, ct: ct);

        if (rows.Count == 0)
            return [];

        var actionsByRequest = (await _requests.GetActionsForAsync(rows, ct))
            .ToDictionary(g => g.Key, g => (IReadOnlyList<RequestActionRow>)g.Value);

        return rows
            .Select(r => FromRow(r, actionsByRequest.GetValueOrDefault((r.TaskType, r.Id)) ?? []))
            .ToList();
    }

    public async Task<TodoRecord?> GetAsync(string id, CancellationToken ct = default)
    {
        if (!RequestIds.IsValid(id))
            return null;

        var detail = await _requests.GetAsync(TaskType, id, ct);
        if (detail is null)
            return null;

        // P1 (Wave 5a): a DISCARDED todo is gone from the todo surface — the request's
        // data folder survives as the audit record, but the facade must report 404,
        // exactly like the legacy store's post-delete read.
        if (detail.Request.Status == RequestStatus.Rejected)
            return null;

        return new TodoRecord(
            detail.Request.Id,
            detail.Request.Subject,
            detail.RequestMarkdown is { } md ? RequestDescriptionFile.TryParseBody(md) : null,
            detail.Request.TodoDone == true ? TodoStatus.Done : TodoStatus.Open,
            detail.Request.TodoDue,
            ParseSource(detail.Request.Source.Kind),
            detail.Request.TodoProject,
            detail.Request.CreatedAt,
            detail.Request.CreatedAt, // requests carry no updated-at in metadata — the cache row does (list view)
            detail.Request.TodoAttachmentKind is null
                ? null
                : new TodoAttachment(
                    detail.Request.TodoAttachmentKind, detail.Request.TodoAttachmentMimeType,
                    detail.Request.TodoAttachmentSizeBytes ?? 0, detail.Request.TodoAttachmentName),
            detail.Actions.Select(a => FromActionRecord(a, detail.Request.CreatedAt)).ToList());
    }

    // -- mutations ------------------------------------------------------------------------------

    public async Task<TodoRecord> CreateAsync(TodoCreateInput input, CancellationToken ct = default)
    {
        ValidateCreate(input);

        var title = input.Title.Trim();
        var externalId = "todo:" + Guid.NewGuid().ToString("N");
        var sourceKind = TodoVocabulary.ToWire(input.Source ?? TodoSource.Manual);

        var created = await _requests.CreateAsync(
            new CreateRequestInput(
                TaskType: TaskType,
                Subject: title,
                Body: NormalizeOptional(input.Body, TodoLimits.MaxBodyLength, "body"),
                Priority: null,
                ExternalId: externalId,
                Participants: null,
                Source: new RequestSource(sourceKind, externalId, null),
                TodoDue: TodoVocabulary.NormalizeDue(input.Due),
                TodoDone: false,
                TodoProject: NormalizeOptional(input.Project, TodoLimits.MaxProjectLength, "project"),
                TodoAttachmentKind: input.Attachment?.Kind,
                TodoAttachmentMimeType: input.Attachment?.MimeType,
                TodoAttachmentSizeBytes: input.Attachment?.SizeBytes,
                TodoAttachmentName: input.Attachment?.Name),
            ct,
            RequestLogEvent.ActorUser);

        _logger.LogInformation("todo {Id} created (request {TaskType}/{RequestId})",
            created.Id, TaskType, created.Id);
        return new TodoRecord(
            created.Id, created.Subject, input.Body,
            TodoStatus.Open, created.TodoDue, ParseSource(sourceKind), created.TodoProject,
            created.CreatedAt, created.CreatedAt, input.Attachment, []);
    }

    public async Task<TodoRecord?> PatchAsync(string id, TodoPatchInput patch, CancellationToken ct = default)
    {
        ValidatePatch(patch);
        if (!RequestIds.IsValid(id))
            return null;

        // "" clears (body/due/project), null keeps — the legacy wire semantics. The
        // body clear passes an EMPTY string (PatchRequestAsync rewrites the description
        // with the placeholder); null means "leave unchanged".
        var body = patch.Body is null ? null
            : string.IsNullOrWhiteSpace(patch.Body) ? string.Empty : patch.Body.Trim();

        Func<RequestRecord, RequestRecord>? mutateTodo = null;
        if (patch.Due is not null || patch.Status is not null || patch.Project is not null)
        {
            // Wire semantics: "" CLEARS, null KEEPS — the tri-state is resolved with
            // touched flags so "clear" is never conflated with "no value".
            var dueTouched = patch.Due is not null;
            var projectTouched = patch.Project is not null;
            var due = !dueTouched ? null
                : string.IsNullOrWhiteSpace(patch.Due) ? null : TodoVocabulary.NormalizeDue(patch.Due);
            var project = !projectTouched ? null
                : string.IsNullOrWhiteSpace(patch.Project) ? null : patch.Project.Trim();
            var done = patch.Status switch
            {
                TodoStatus.Done => true,
                TodoStatus.Open => false,
                _ => (bool?)null,
            };

            mutateTodo = r => r with
            {
                TodoDue = !dueTouched ? r.TodoDue : due,
                TodoDone = done ?? r.TodoDone,
                TodoProject = !projectTouched ? r.TodoProject : project,
            };
        }

        var updated = await PatchCoreAsync(id, patch.Title, body, mutateTodo, ct);
        return updated;
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        if (!RequestIds.IsValid(id))
            return false;

        try
        {
            await _requests.DiscardAsync(TaskType, id, ct);
            _logger.LogInformation("todo {Id} deleted (request discarded)", id);
            return true;
        }
        catch (RequestConflictException)
        {
            return false; // unknown id — the endpoint maps false to 404
        }
    }

    public async Task<TodoRecord?> ExtendAsync(
        string id, string? note, string? due, string? project, CancellationToken ct = default)
    {
        CheckLength(note, TodoLimits.MaxBodyLength, "note");
        CheckLength(project, TodoLimits.MaxProjectLength, "project");
        if (!string.IsNullOrWhiteSpace(due))
            TodoVocabulary.NormalizeDue(due); // throws on invalid
        if (!RequestIds.IsValid(id))
            return null;

        var trimmedNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();

        // Append (never replace) — the note is additive by contract. The current body
        // comes from the vault-first detail (the list mirror may lag).
        var current = await GetAsync(id, ct);
        if (current is null)
            return null;

        var body = trimmedNote is null
            ? current.Body
            : string.IsNullOrWhiteSpace(current.Body)
                ? trimmedNote
                : current.Body + "\n\n" + trimmedNote;

        Func<RequestRecord, RequestRecord>? mutateTodo = null;
        if (!string.IsNullOrWhiteSpace(due) || !string.IsNullOrWhiteSpace(project))
        {
            var normalizedDue = string.IsNullOrWhiteSpace(due) ? null : TodoVocabulary.NormalizeDue(due);
            var trimmedProject = string.IsNullOrWhiteSpace(project) ? null : project.Trim();
            mutateTodo = r => r with
            {
                TodoDue = normalizedDue ?? r.TodoDue,
                TodoProject = trimmedProject ?? r.TodoProject,
            };
        }

        return await PatchCoreAsync(id, null, body, mutateTodo, ct);
    }

    // -- the shared edit core ---------------------------------------------------------------------

    private async Task<TodoRecord?> PatchCoreAsync(
        string id, string? title, string? body,
        Func<RequestRecord, RequestRecord>? mutateTodo, CancellationToken ct)
    {
        try
        {
            var updated = await _requests.PatchRequestAsync(
                TaskType, id,
                title is null ? null : title.Trim(),
                body,
                mutateTodo,
                ct);

            // The wire record carries the EFFECTIVE body — when the patch kept it OR
            // cleared it ("" → the placeholder), re-resolve from the vault-first
            // detail so a cleared body reads back as null (legacy wire semantics).
            var effectiveBody = body;
            if (string.IsNullOrEmpty(effectiveBody))
            {
                var current = await _requests.GetAsync(TaskType, id, ct);
                effectiveBody = current is null ? null : RequestDescriptionFile.TryParseBody(current.RequestMarkdown ?? string.Empty);
            }

            return new TodoRecord(
                updated.Id, updated.Subject, effectiveBody,
                updated.TodoDone == true ? TodoStatus.Done : TodoStatus.Open,
                updated.TodoDue, ParseSource(updated.Source.Kind), updated.TodoProject,
                updated.CreatedAt, updated.CreatedAt,
                updated.TodoAttachmentKind is null
                    ? null
                    : new TodoAttachment(
                        updated.TodoAttachmentKind, updated.TodoAttachmentMimeType,
                        updated.TodoAttachmentSizeBytes ?? 0, updated.TodoAttachmentName),
                []);
        }
        catch (RequestConflictException ex)
        {
            // Conflict retries exhausted / external change — the endpoint's 409 shape.
            throw new Storage.Vault.VaultException(ex.Message);
        }
    }

    // -- action seam ------------------------------------------------------------------------------

    public async Task<TodoRecord?> AddActionAsync(string todoId, NewTodoAction action, CancellationToken ct = default)
    {
        ValidateAction(action);
        if (!RequestIds.IsValid(todoId))
            return null;

        // The legacy context JSON + display fields ride the action payload (the same
        // shape TodoProposalService builds); conversationId binds the chat confirmation.
        var values = new List<KeyValuePair<string, string?>>();
        foreach (var pair in TodoActionContext.Parse(action.Context))
            values.Add(new KeyValuePair<string, string?>(pair.Key, pair.Value));
        foreach (var pair in TodoProposalService.PayloadValues(null, action.Title, action.Body))
        {
            if (!values.Any(v => string.Equals(v.Key, pair.Key, StringComparison.OrdinalIgnoreCase)))
                values.Add(pair);
        }
        if (!string.IsNullOrWhiteSpace(action.ConversationId))
            values.Add(new KeyValuePair<string, string?>("conversationId", action.ConversationId.Trim()));

        try
        {
            await _requests.AttachActionAsync(
                TaskType, todoId,
                new ProposeActionInput(action.HandlerId.Trim(), action.Title, RequestActionPayload.Build(values)),
                ct);
        }
        catch (RequestConflictException ex)
        {
            throw new Storage.Vault.VaultException(ex.Message);
        }

        return await GetAsync(todoId, ct);
    }

    // -- legacy action-outcome seam (review MAJOR-1) ------------------------------------------------
    //
    // The migration is kill-switchable and per-todo-isolated: FAILED/SKIPPED todos
    // keep their todos/ file AND legacy cache row, and the legacy consumers
    // (ActionExecutionService — chat confirmations / "Do it" on legacy actions — and
    // the reminder sweep) inject THIS facade as ITodoService. Returning null here
    // (the first Wave 5a shape) meant the outcome NEVER booked: the action stayed
    // pending → repeatable side effects on re-execute (the status gate never tripped)
    // and due reminders re-fired every tick + a "todo vanished" warning forever.
    // These methods therefore route to the LEGACY store's durable conflict-checked
    // RMW (TodoVaultService.UpdateAsync — vault-first, cache mirror inside), with
    // the legacy wire semantics (null = todo/action unknown) + the todo-updated SSE.

    public async Task<TodoRecord?> SetActionOutcomeAsync(
        string todoId, string actionId, TodoActionStatus status,
        string? outcomeText, string? error, CancellationToken ct = default)
    {
        CheckLength(outcomeText, TodoLimits.MaxActionBodyLength, "outcomeText");
        CheckLength(error, TodoLimits.MaxActionBodyLength, "error");

        if (_todoVault is null)
        {
            _logger.LogWarning(
                "legacy action outcome for {ActionId}: no legacy todo vault wired — NOT booked",
                actionId);
            return null;
        }

        var path = await _todoVault.FindPathAsync(todoId, ct);
        if (path is null)
            return null; // the todo exists neither in cache nor vault

        var found = false;
        var now = DateTimeOffset.UtcNow;
        var updated = await _todoVault.UpdateAsync(
            path,
            record =>
            {
                var actions = record.Actions.ToList();
                var index = actions.FindIndex(a =>
                    string.Equals(a.Id, actionId, StringComparison.Ordinal));
                if (index < 0)
                    return record;
                found = true;

                actions[index] = actions[index].WithStatus(
                    status,
                    status is TodoActionStatus.Executed or TodoActionStatus.Failed ? now : null,
                    outcomeText,
                    error);
                return record with { Actions = actions, UpdatedAt = now };
            },
            $"todos: log action outcome on {todoId}",
            ct);

        if (!found)
            return null; // the action id is unknown on this todo

        PublishTodoUpdated("updated", todoId);
        return updated;
    }

    public async Task<TodoRecord?> SetActionOutcomesBatchAsync(
        string todoId, IReadOnlyList<ActionOutcomeUpdate> updates, CancellationToken ct = default)
    {
        if (updates.Count == 0)
            return null;

        foreach (var update in updates)
        {
            CheckLength(update.OutcomeText, TodoLimits.MaxActionBodyLength, "outcomeText");
            CheckLength(update.Error, TodoLimits.MaxActionBodyLength, "error");
        }

        if (_todoVault is null)
        {
            _logger.LogWarning(
                "legacy batch outcome on {TodoId}: no legacy todo vault wired — NOT booked",
                todoId);
            return null;
        }

        var path = await _todoVault.FindPathAsync(todoId, ct);
        if (path is null)
            return null;

        var now = DateTimeOffset.UtcNow;
        var byId = updates.ToDictionary(u => u.ActionId, StringComparer.Ordinal);
        var applied = new HashSet<string>(StringComparer.Ordinal);

        var updated = await _todoVault.UpdateAsync(
            path,
            record =>
            {
                var actions = record.Actions.ToList();
                for (var i = 0; i < actions.Count; i++)
                {
                    if (!byId.TryGetValue(actions[i].Id, out var update))
                        continue;
                    applied.Add(update.ActionId);
                    actions[i] = actions[i].WithStatus(
                        update.Status,
                        update.Status is TodoActionStatus.Executed or TodoActionStatus.Failed
                            ? now
                            : null,
                        update.OutcomeText,
                        update.Error);
                }
                return record with { Actions = actions, UpdatedAt = now };
            },
            $"todos: log {updates.Count} action outcome(s) on {todoId}",
            ct);

        if (applied.Count == 0)
            return null; // none of the requested actions exist on this todo

        if (applied.Count < updates.Count)
            _logger.LogWarning(
                "batch outcome on legacy todo {Id}: {Applied}/{Requested} action(s) existed — the rest were skipped",
                todoId, applied.Count, updates.Count);

        PublishTodoUpdated("updated", todoId);
        return updated;
    }

    private void PublishTodoUpdated(string action, string id) =>
        _events?.Publish(new ServerEvent(
            "todo-updated", new TodoService.TodoUpdatedPayload(action, id), DateTimeOffset.UtcNow));

    // -- mapping ------------------------------------------------------------------------------------

    private static TodoRecord FromRow(RequestRow row, IReadOnlyList<RequestActionRow> actions) => new(
        row.Id,
        row.Subject ?? string.Empty,
        row.Body,
        row.TodoDone == true ? TodoStatus.Done : TodoStatus.Open,
        row.TodoDue,
        ParseSource(row.SourceKind),
        row.TodoProject,
        ParseTimestamp(row.CreatedAt) ?? DateTimeOffset.MinValue,
        ParseTimestamp(row.UpdatedAt) ?? ParseTimestamp(row.CreatedAt) ?? DateTimeOffset.MinValue,
        row.TodoAttKind is null
            ? null
            : new TodoAttachment(row.TodoAttKind, row.TodoAttMime, row.TodoAttSize ?? 0, row.TodoAttName),
        actions.Select(FromActionRow).ToList());

    private static TodoActionRecord FromActionRow(RequestActionRow row) => new(
        row.Id,
        row.Skill,
        row.Summary,
        null, // the bulk mirror carries no payload — the DETAIL view fills Body/Context
        null,
        MapActionStatus(row.Status),
        ParseTimestamp(row.ApprovedAt) ?? ParseTimestamp(row.ExecutedAt) ?? DateTimeOffset.MinValue,
        ParseTimestamp(row.ExecutedAt),
        row.Outcome,
        null,
        row.ConversationId);

    private static TodoActionRecord FromActionRecord(RequestActionRecord action, DateTimeOffset requestCreatedAt)
    {
        // The payload is flat YAML — parse it (the executor's tolerant wrap) into the
        // wire's Context JSON + Body. Unknown/corrupt shapes degrade to empty.
        var fields = ParsePayloadFields(action.Payload);
        var body = fields.GetValueOrDefault("body");
        var context = fields.Count == 0
            ? null
            : JsonSerializer.Serialize(fields, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var wireStatus = RequestVocabulary.ToWire(action.Status);
        var failed = wireStatus == "failed";

        return new TodoActionRecord(
            action.Id,
            action.Skill,
            action.Summary,
            string.IsNullOrWhiteSpace(body) ? null : body,
            context,
            MapActionStatus(wireStatus),
            action.ApprovedAt ?? action.ExecutedAt ?? requestCreatedAt,
            action.ExecutedAt,
            // Legacy wire semantics: a FAILED action carries its error text in Error
            // (OutcomeText stays null); a success carries it in OutcomeText.
            failed ? null : action.Result,
            failed ? action.Result : null,
            fields.GetValueOrDefault("conversationId"));
    }

    private static IReadOnlyDictionary<string, string> ParsePayloadFields(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return new Dictionary<string, string>(StringComparer.Ordinal);
        var (fields, _) = Frontmatter.Parse("---\n" + payload + "\n---");
        return fields;
    }

    private static TodoActionStatus MapActionStatus(string wire) => wire switch
    {
        "approved" => TodoActionStatus.Approved,
        "executed" => TodoActionStatus.Executed,
        "failed" => TodoActionStatus.Failed,
        "rejected" => TodoActionStatus.Rejected,
        _ => TodoActionStatus.Pending, // proposed — the only directly executable state (m1)
    };

    private static TodoSource ParseSource(string? kind)
    {
        try { return TodoVocabulary.ParseSource(kind ?? "manual"); }
        catch (ArgumentException) { return TodoSource.Manual; }
    }

    // -- validation (the legacy caps — the wire contract is unchanged) ------------------------------

    private static void ValidateCreate(TodoCreateInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Title))
            throw new ArgumentException("title is required");
        CheckLength(input.Title, TodoLimits.MaxTitleLength, "title");
        CheckLength(input.Body, TodoLimits.MaxBodyLength, "body");
        CheckLength(input.Project, TodoLimits.MaxProjectLength, "project");
        TodoVocabulary.NormalizeDue(input.Due); // throws on invalid
        ValidateAttachment(input.Attachment);
    }

    private static void ValidatePatch(TodoPatchInput patch)
    {
        if (patch.Title is not null)
        {
            if (string.IsNullOrWhiteSpace(patch.Title))
                throw new ArgumentException("title must not be empty");
            CheckLength(patch.Title, TodoLimits.MaxTitleLength, "title");
        }
        CheckLength(patch.Body, TodoLimits.MaxBodyLength, "body");
        CheckLength(patch.Project, TodoLimits.MaxProjectLength, "project");
        if (!string.IsNullOrWhiteSpace(patch.Due))
            TodoVocabulary.NormalizeDue(patch.Due); // throws on invalid
    }

    private static void ValidateAction(NewTodoAction action)
    {
        if (string.IsNullOrWhiteSpace(action.HandlerId))
            throw new ArgumentException("action handlerId is required");
        CheckLength(action.HandlerId, TodoLimits.MaxActionHandlerLength, "handlerId");
        CheckLength(action.Id, 128, "actionId");
        CheckLength(action.Title, TodoLimits.MaxActionTitleLength, "action title");
        CheckLength(action.Body, TodoLimits.MaxActionBodyLength, "action body");
        CheckLength(action.Context, TodoLimits.MaxActionContextLength, "action context");
        CheckLength(action.ConversationId, 128, "conversationId");
    }

    private static void ValidateAttachment(TodoAttachment? attachment)
    {
        if (attachment is null)
            return;
        if (string.IsNullOrWhiteSpace(attachment.Kind))
            throw new ArgumentException("attachment kind is required");
        CheckLength(attachment.Kind, TodoLimits.MaxAttachmentKindLength, "attachment kind");
        CheckLength(attachment.MimeType, TodoLimits.MaxAttachmentMimeTypeLength, "attachment mime type");
        CheckLength(attachment.Name, TodoLimits.MaxAttachmentNameLength, "attachment name");
        if (attachment.SizeBytes < 0)
            throw new ArgumentException("attachment size must not be negative");
    }

    private static void CheckLength(string? value, int max, string field)
    {
        if (value is not null && value.Length > max)
            throw new ArgumentException($"{field} must be at most {max} characters");
    }

    private static string? NormalizeOptional(string? value, int max, string field)
    {
        CheckLength(value, max, field);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static DateTimeOffset? ParseTimestamp(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : null;
}