using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Todos;

/// <summary>
/// The todo application boundary (§5.5 tab 1). Unit 1a: durable CRUD + filters +
/// FTS search + the <c>todo-updated</c> SSE event + the action-persistence seam.
/// Unit 1b builds action PROPOSALS and the action-handler EXECUTION on top of
/// <see cref="AddActionAsync"/> / <see cref="SetActionOutcomeAsync"/> — execution,
/// chat confirmation and reminder scheduling are deliberately NOT here yet.
/// </summary>
public interface ITodoService
{
    /// <summary>
    /// Filtered list (newest first). Null/empty filters are absent; <paramref name="q"/>
    /// is an ALREADY-SANITIZED FTS5 query (null → plain filter query).
    /// </summary>
    Task<IReadOnlyList<TodoRecord>> ListAsync(
        string? status, string? source, string? project, string? q, CancellationToken ct = default);

    /// <summary>One todo by id — cache first, bounded vault scan fallback (self-healing).</summary>
    Task<TodoRecord?> GetAsync(string id, CancellationToken ct = default);

    /// <summary>Quick-add: validate → durable file (committed) → cache mirror → SSE.</summary>
    Task<TodoRecord> CreateAsync(TodoCreateInput input, CancellationToken ct = default);

    /// <summary>
    /// User edit (title/body/due/status/project — user-owned fields, §6.7). Conflict-
    /// checked RMW: an external vault edit between read and write is preserved
    /// (bounded retry); exhaustion throws <see cref="Storage.Vault.VaultException"/>.
    /// Null when the todo exists neither in cache nor vault.
    /// </summary>
    Task<TodoRecord?> PatchAsync(string id, TodoPatchInput patch, CancellationToken ct = default);

    /// <summary>Delete: durable file + commit first, then cache rows. False when unknown.</summary>
    Task<bool> DeleteAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// Atomically extends an existing todo (the <c>todo.create</c> action handler):
    /// appends <paramref name="note"/> to the body and sets due/project when given.
    /// Null when the todo is unknown.
    /// </summary>
    Task<TodoRecord?> ExtendAsync(
        string id, string? note, string? due, string? project, CancellationToken ct = default);

    /// <summary>
    /// Marks SEVERAL actions of one todo in ONE durable write + one commit (the
    /// reminder scheduler's per-tick batching — Unit-1a note #2: batch the mutations
    /// of a sweep instead of one commit per action). Null when the todo is unknown.
    /// </summary>
    Task<TodoRecord?> SetActionOutcomesBatchAsync(
        string todoId, IReadOnlyList<ActionOutcomeUpdate> updates, CancellationToken ct = default);

    // -- action seam (Unit 1b) ----------------------------------------------------------------

    /// <summary>
    /// Appends a PENDING proposed action to a todo (durable RMW + mirror + SSE).
    /// Null when the todo is unknown.
    /// </summary>
    Task<TodoRecord?> AddActionAsync(string todoId, NewTodoAction action, CancellationToken ct = default);

    /// <summary>
    /// Logs an outcome back onto an existing action (§6.8: "outcomes are logged back
    /// onto the todo"). ExecutedAt is stamped now for executed/failed. Null when the
    /// todo or the action id is unknown.
    /// </summary>
    Task<TodoRecord?> SetActionOutcomeAsync(
        string todoId, string actionId, TodoActionStatus status,
        string? outcomeText, string? error, CancellationToken ct = default);
}

/// <summary>
/// Todo application service (§5.5 tab 1): validation + orchestration of
/// <see cref="TodoVaultService"/> (durable, vault-first) over the SQLite cache, plus
/// the <c>todo-updated</c> SSE event (create/update/delete/complete — event-driven
/// delivery, no polling). All mutations are serialized by one gate (todos are
/// user-paced); external vault changes are handled by the vault layer's
/// conflict-checked RMW, never by this gate.
/// </summary>
public sealed class TodoService : ITodoService
{
    private readonly TodoVaultService _vault;
    private readonly TodoRepository _repository;
    private readonly EvaEventHub _events;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ILogger<TodoService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public TodoService(
        TodoVaultService vault,
        TodoRepository repository,
        EvaEventHub events,
        Func<DateTimeOffset>? clock = null,
        ILogger<TodoService>? logger = null)
    {
        _vault = vault;
        _repository = repository;
        _events = events;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _logger = logger ?? NullLogger<TodoService>.Instance;
    }

    /// <summary>Payload of the <c>todo-updated</c> SSE event (action ∈ created | updated | deleted | completed).</summary>
    public sealed record TodoUpdatedPayload(string Action, string Id);

    // -- reads --------------------------------------------------------------------------------

    public async Task<IReadOnlyList<TodoRecord>> ListAsync(
        string? status, string? source, string? project, string? q, CancellationToken ct = default)
    {
        var rows = string.IsNullOrEmpty(q)
            ? await _repository.QueryAsync(status, source, project, ct)
            : await _repository.SearchAsync(q, limit: 200, ct);

        // FTS path: status/source/project are applied in memory on the (rank-ordered,
        // limit-bounded) result set so q can be combined with the other filters.
        if (!string.IsNullOrEmpty(q))
        {
            rows = rows
                .Where(r => status is null || string.Equals(r.Status, status, StringComparison.Ordinal))
                .Where(r => source is null || string.Equals(r.Source, source, StringComparison.Ordinal))
                .Where(r => project is null || string.Equals(r.Project, project, StringComparison.Ordinal))
                .ToList();
        }

        return await MaterializeListAsync(rows, ct);
    }

    public async Task<TodoRecord?> GetAsync(string id, CancellationToken ct = default)
    {
        var row = await _repository.GetAsync(id, ct);
        if (row is not null)
        {
            var record = FromRow(row);
            var actions = await _repository.GetActionsAsync(id, ct);
            return record with { Actions = actions.Select(FromActionRow).ToList() };
        }

        // Cache miss — the durable file may exist without a mirror row (tolerated
        // mirror failure): bounded vault scan, self-heals the cache.
        var found = await _vault.FindInVaultAsync(id, ct);
        return found?.Record;
    }

    // -- mutations ------------------------------------------------------------------------------

    public async Task<TodoRecord> CreateAsync(TodoCreateInput input, CancellationToken ct = default)
    {
        ValidateCreate(input);

        await _gate.WaitAsync(ct);
        try
        {
            var now = _clock();
            var record = new TodoRecord(
                Id: Guid.NewGuid().ToString("N"),
                Title: input.Title.Trim(),
                Body: NormalizeOptional(input.Body, TodoLimits.MaxBodyLength, "body"),
                Status: TodoStatus.Open,
                Due: TodoVocabulary.NormalizeDue(input.Due),
                Source: input.Source ?? TodoSource.Manual,
                Project: NormalizeOptional(input.Project, TodoLimits.MaxProjectLength, "project"),
                CreatedAt: now,
                UpdatedAt: now,
                Attachment: input.Attachment,
                Actions: []);

            var path = await _vault.CreateAsync(record, ct);
            _logger.LogInformation("todo {Id} created at {Path}", record.Id, path);
            Publish("created", record.Id);
            return record;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<TodoRecord?> PatchAsync(string id, TodoPatchInput patch, CancellationToken ct = default)
    {
        ValidatePatch(patch);

        await _gate.WaitAsync(ct);
        try
        {
            var path = await _vault.FindPathAsync(id, ct);
            if (path is null)
                return null;

            var now = _clock();
            var flippedToDone = false;

            var updated = await _vault.UpdateAsync(
                path,
                record =>
                {
                    flippedToDone = record.Status == TodoStatus.Open;
                    return ApplyPatch(record, patch, now);
                },
                $"todos: update {id}",
                ct);

            // "completed" fires only on an actual open → done transition.
            Publish(flippedToDone && updated.Status == TodoStatus.Done ? "completed" : "updated", id);
            return updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var path = await _vault.FindPathAsync(id, ct);
            if (path is null)
                return false;

            await _vault.DeleteAsync(path, id, ct);
            _logger.LogInformation("todo {Id} deleted", id);
            Publish("deleted", id);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<TodoRecord?> ExtendAsync(
        string id, string? note, string? due, string? project, CancellationToken ct = default)
    {
        CheckLength(note, TodoLimits.MaxBodyLength, "note");
        CheckLength(project, TodoLimits.MaxProjectLength, "project");
        if (!string.IsNullOrWhiteSpace(due))
            TodoVocabulary.NormalizeDue(due); // throws on invalid

        await _gate.WaitAsync(ct);
        try
        {
            var path = await _vault.FindPathAsync(id, ct);
            if (path is null)
                return null;

            var now = _clock();
            var trimmedNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();

            var updated = await _vault.UpdateAsync(
                path,
                record => record with
                {
                    // Append (never replace) — the note is additive by contract.
                    Body = trimmedNote is null
                        ? record.Body
                        : string.IsNullOrWhiteSpace(record.Body)
                            ? trimmedNote
                            : record.Body + "\n\n" + trimmedNote,
                    Due = string.IsNullOrWhiteSpace(due) ? record.Due : TodoVocabulary.NormalizeDue(due),
                    Project = string.IsNullOrWhiteSpace(project) ? record.Project : project.Trim(),
                    UpdatedAt = now,
                },
                $"todos: extend {id}",
                ct);

            Publish("updated", id);
            return updated;
        }
        finally
        {
            _gate.Release();
        }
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

        await _gate.WaitAsync(ct);
        try
        {
            var path = await _vault.FindPathAsync(todoId, ct);
            if (path is null)
                return null;

            var now = _clock();
            var byId = updates.ToDictionary(u => u.ActionId, StringComparer.Ordinal);
            var applied = new HashSet<string>(StringComparer.Ordinal);

            var updated = await _vault.UpdateAsync(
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
                    "batch outcome on todo {Id}: {Applied}/{Requested} action(s) existed — the rest were skipped",
                    todoId, applied.Count, updates.Count);

            Publish("updated", todoId);
            return updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    // -- action seam (Unit 1b builds proposals + execution on these) ---------------------------

    public async Task<TodoRecord?> AddActionAsync(string todoId, NewTodoAction action, CancellationToken ct = default)
    {
        ValidateAction(action);

        await _gate.WaitAsync(ct);
        try
        {
            var path = await _vault.FindPathAsync(todoId, ct);
            if (path is null)
                return null;

            var now = _clock();
            var updated = await _vault.UpdateAsync(
                path,
                record =>
                {
                    if (record.Actions.Count >= TodoLimits.MaxActionsPerTodo)
                        throw new ArgumentException(
                            $"todo '{todoId}' already has the maximum of {TodoLimits.MaxActionsPerTodo} actions");

                    var entry = new TodoActionRecord(
                        Id: string.IsNullOrWhiteSpace(action.Id)
                            ? Guid.NewGuid().ToString("N")
                            : action.Id.Trim(),
                        HandlerId: action.HandlerId.Trim(),
                        Title: NormalizeOptional(action.Title, TodoLimits.MaxActionTitleLength, "action title"),
                        Body: NormalizeOptional(action.Body, TodoLimits.MaxActionBodyLength, "action body"),
                        Context: NormalizeOptional(action.Context, TodoLimits.MaxActionContextLength, "action context"),
                        Status: TodoActionStatus.Pending,
                        CreatedAt: now,
                        ExecutedAt: null,
                        OutcomeText: null,
                        Error: null,
                        ConversationId: NormalizeOptional(action.ConversationId, 128, "conversationId"));

                    return record with { Actions = [.. record.Actions, entry], UpdatedAt = now };
                },
                $"todos: add action to {todoId}",
                ct);

            Publish("updated", todoId);
            return updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<TodoRecord?> SetActionOutcomeAsync(
        string todoId, string actionId, TodoActionStatus status,
        string? outcomeText, string? error, CancellationToken ct = default)
    {
        CheckLength(outcomeText, TodoLimits.MaxActionBodyLength, "outcomeText");
        CheckLength(error, TodoLimits.MaxActionBodyLength, "error");

        await _gate.WaitAsync(ct);
        try
        {
            var path = await _vault.FindPathAsync(todoId, ct);
            if (path is null)
                return null;

            var now = _clock();
            var found = false;
            var updated = await _vault.UpdateAsync(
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
                return null;

            Publish("updated", todoId);
            return updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    // -- validation ------------------------------------------------------------------------------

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

    /// <summary>
    /// Optional-text normalization for user input: null stays null; whitespace-only
    /// becomes null (clear); otherwise the trimmed value (length already checked).
    /// </summary>
    private static string? NormalizeOptional(string? value, int max, string field)
    {
        CheckLength(value, max, field);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static TodoRecord ApplyPatch(TodoRecord record, TodoPatchInput patch, DateTimeOffset now) =>
        record with
        {
            Title = patch.Title is null ? record.Title : patch.Title.Trim(),
            Body = patch.Body is null ? record.Body
                : string.IsNullOrWhiteSpace(patch.Body) ? null : patch.Body.Trim(),
            Due = patch.Due is null ? record.Due
                : string.IsNullOrWhiteSpace(patch.Due) ? null : TodoVocabulary.NormalizeDue(patch.Due),
            Status = patch.Status ?? record.Status,
            Project = patch.Project is null ? record.Project
                : string.IsNullOrWhiteSpace(patch.Project) ? null : patch.Project.Trim(),
            UpdatedAt = now,
        };

    // -- mapping + events ---------------------------------------------------------------------------

    private async Task<IReadOnlyList<TodoRecord>> MaterializeListAsync(
        IReadOnlyList<TodoRow> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
            return [];

        var actionsByTodo = (await _repository.GetActionsForAsync(rows.Select(r => r.Id).ToList(), ct))
            .GroupBy(a => a.TodoId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<TodoActionRecord>)g.Select(FromActionRow).ToList());

        return rows
            .Select(r => FromRow(r) with
            {
                Actions = actionsByTodo.GetValueOrDefault(r.Id) ?? []
            })
            .ToList();
    }

    private static TodoRecord FromRow(TodoRow row)
    {
        TodoStatus status;
        try { status = TodoVocabulary.ParseStatus(row.Status ?? "open"); }
        catch (ArgumentException) { status = TodoStatus.Open; }

        TodoSource source;
        try { source = TodoVocabulary.ParseSource(row.Source ?? "manual"); }
        catch (ArgumentException) { source = TodoSource.Manual; }

        return new TodoRecord(
            row.Id,
            row.Title ?? string.Empty,
            row.Body,
            status,
            row.Due,
            source,
            row.Project,
            ParseTimestamp(row.CreatedAt) ?? DateTimeOffset.MinValue,
            ParseTimestamp(row.UpdatedAt) ?? ParseTimestamp(row.CreatedAt) ?? DateTimeOffset.MinValue,
            row.AttachmentKind is null
                ? null
                : new TodoAttachment(row.AttachmentKind, row.AttachmentMimeType,
                    row.AttachmentSizeBytes ?? 0, row.AttachmentName),
            []);
    }

    private static TodoActionRecord FromActionRow(TodoActionRow row)
    {
        TodoActionStatus status;
        try { status = TodoVocabulary.ParseActionStatus(row.Status); }
        catch (ArgumentException) { status = TodoActionStatus.Pending; }

        return new TodoActionRecord(
            row.Id, row.HandlerId,
            row.Title, row.Body, row.Context, status,
            ParseTimestamp(row.CreatedAt) ?? DateTimeOffset.MinValue,
            ParseTimestamp(row.ExecutedAt),
            row.OutcomeText, row.Error, row.ConversationId);
    }

    private static DateTimeOffset? ParseTimestamp(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : null;

    private void Publish(string action, string id) =>
        _events.Publish(new ServerEvent(
            "todo-updated", new TodoUpdatedPayload(action, id), DateTimeOffset.UtcNow));
}