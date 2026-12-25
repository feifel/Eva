namespace Eva.Backend.Api;

/// <summary>
/// Attachment METADATA of a todo (§5.5, §6.1: image bytes are never persisted — only
/// kind/mime/size/name are recorded, the same discipline as chat attachments).
/// </summary>
public sealed record TodoAttachmentDto(
    string Kind,
    string? MimeType,
    long SizeBytes,
    string? Name);

/// <summary>
/// One action logged onto a todo (§6.8). Persisted from Unit 1a; proposals and
/// execution land in Unit 1b — the shape is final for the TODO tab ("every todo shows
/// at least one AI-proposed next action").
/// </summary>
public sealed record TodoActionDto(
    string Id,
    string HandlerId,
    string? Title,
    string? Body,
    string? Context,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExecutedAt,
    string? OutcomeText,
    string? Error,
    string? ConversationId);

/// <summary>
/// One todo (cache-row projection of the durable vault record; consumed by the TODO tab).
/// </summary>
public sealed record TodoDto(
    string Id,
    string Title,
    string? Body,
    string Status,
    string? Due,
    string Source,
    string? Project,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    TodoAttachmentDto? Attachment,
    IReadOnlyList<TodoActionDto> Actions);

/// <summary>
/// POST /api/todos — quick-add (§5.5). Title is required (≤ 2 KB); body/notes ≤ 8 KB;
/// source defaults to <c>manual</c>; due is an optional ISO-8601 date (normalized to
/// <c>yyyy-MM-dd</c>); project ≤ 1 KB; attachment carries METADATA only (§6.1).
/// `attachmentIds` (Wave 4-prep, §5.2 "Add to Todo list"): ids from the RAM attachment
/// list (GET /api/attachments) — text ids ride into the body, image ids PERSIST with
/// the todo (the TodoFollowUp request's data folder — the explicit user-attached
/// exception to §6.1's RAM-only rule); audio ids are rejected (400) until a
/// transcription flow exists. Unknown ids → 400 naming the id; consumed on success.
/// </summary>
public sealed record TodoCreateDto(
    string Title,
    string? Body = null,
    string? Source = null,
    string? Project = null,
    string? Due = null,
    TodoAttachmentDto? Attachment = null,
    IReadOnlyList<string>? AttachmentIds = null);

/// <summary>
/// PATCH /api/todos/{id} — user-editable fields only (§6.7 user-owned partition;
/// id/timestamps/source/attachment are Eva-owned). Field semantics: <c>null</c> =
/// leave unchanged; <c>""</c> = clear (body/due/project); status must be
/// <c>open</c> or <c>done</c> when provided.
/// </summary>
public sealed record TodoPatchDto(
    string? Title = null,
    string? Body = null,
    string? Due = null,
    string? Status = null,
    string? Project = null);

/// <summary>
/// POST /api/todos/{id}/actions — attach a PROPOSAL to a todo (pending; §5.5/§6.8).
/// <c>handlerId</c> must be a registered handler (unknown → 400). <c>context</c> is
/// an optional flat JSON object of scalar values (validated + canonicalized at
/// attach time; <c>todo.schedule_reminder</c> requires <c>context.dueAt</c> — an
/// ISO-8601 timestamp, 400 otherwise). <c>conversationId</c> binds the proposal to
/// a chat conversation so "ok, please do this" can find it (§5.5); the TODO-tab
/// "Do it" executes without one.
/// </summary>
public sealed record TodoActionCreateDto(
    string HandlerId,
    string? Title = null,
    string? Body = null,
    System.Text.Json.JsonElement? Context = null,
    string? ConversationId = null);

/// <summary>
/// POST /api/actions/{actionId}/execute — the execution outcome (§6.8: outcomes are
/// logged back onto the todo; the <c>todo-updated</c> SSE event fires from the log).
/// </summary>
public sealed record ActionExecutionDto(
    bool Success,
    string? OutcomeText,
    string? Error,
    string TodoId,
    string? TodoTitle,
    string ActionId,
    string HandlerId);