namespace Eva.Web.Services;

// Contract mirrors of the todo REST API (§5.5 tab 1) — Eva.Web consumes exactly the same
// surface as the Avalonia widget, so the TODO tab and any future surface cannot drift.
// The legacy action/voice-proposal stores are retired by the 10D-2a migration — the
// pipeline's TodoFollowUp requests carry the proposals now (see RequestModels.cs).
// Kept as local records on purpose: Eva.Web must not reference Eva.Backend.

/// <summary>
/// Attachment METADATA of a todo (§5.5/§6.1: image/audio bytes are never persisted or
/// rendered — only kind/mime/size/name travel here, the chat-attachment discipline).
/// </summary>
public sealed record TodoAttachmentDto(
    string Kind,
    string? MimeType,
    long SizeBytes,
    string? Name);

/// <summary>One action of a todo on the wire (§6.8, mapped back from the todo's OWN
/// pipeline request by <c>TodoRequestFacade</c> — Wave 5a: <c>HandlerId</c> = the
/// action's skill, <c>Title</c> = the action summary, the payload body → <c>Body</c>,
/// the payload → <c>Context</c>; status <c>pending</c> = proposed (the directly
/// executable state), <c>approved</c> = approved but not yet booked by the executor
/// (m1 — NOT executable), then <c>executed</c> / <c>failed</c> / <c>rejected</c>.
/// The bulk LIST mirror carries no payload — the DETAIL view (GET /api/requests/ToDo/{id})
/// is vault-first and carries it.</summary>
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

/// <summary>One todo (GET /api/todos — newest first; §5.5 ToDo-subtab row shape).
/// <see cref="Actions"/> are the todo's OWN request's actions (Wave 5a §16: the ≥1
/// AI-proposed-next-action guarantee lives on the todo's request — the suggestion
/// band + per-row "Do it" strip render from THIS array, not from a follow-up
/// request).</summary>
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
    IReadOnlyList<TodoActionDto>? Actions = null);

/// <summary>POST /api/actions/{actionId}/execute?todoId=… outcome (Wave 5a §16:
/// direct gated booking — the action flips proposed → executed/failed and the
/// outcome is booked onto action-NN.md + log.jsonl; the REQUEST's stage does NOT
/// move, sibling proposals stay proposed).</summary>
public sealed record ActionExecutionResultDto(
    bool Success,
    string? OutcomeText,
    string? Error,
    string TodoId,
    string? TodoTitle,
    string ActionId,
    string HandlerId);

/// <summary>POST /api/todos — quick-add (§5.5). Wave 5a: the todo IS a <c>ToDo</c>
/// request — the endpoint attaches the ≥1-proposal guarantee right after creation and
/// re-reads the record, so the 201 body carries the proposal action WHENEVER that
/// best-effort leg succeeded; on a failed proposal leg the body carries NO actions
/// (the facade's create itself projects an empty action list) and they arrive later
/// via the <c>todo-updated</c>/<c>request-updated</c> SSE echo — the UI must never
/// treat the body as a guarantee. Rendered by the suggestion band + per-row strip.
/// `AttachmentIds` (Wave 4-prep, §5.2 "Add to Todo list"): RAM attachment-list ids —
/// text rides into the body, images persist with the todo (the request's data
/// folder); audio is rejected until a transcription flow exists.</summary>
public sealed record TodoCreateDto(
    string Title,
    string? Body = null,
    string? Source = null,
    string? Project = null,
    string? Due = null,
    TodoAttachmentDto? Attachment = null,
    IReadOnlyList<string>? AttachmentIds = null);

/// <summary>
/// PATCH /api/todos/{id} — user-editable fields only (§6.7). <c>null</c> = keep,
/// <c>""</c> = clear (body/due/project); status must be open|done when provided.
/// </summary>
public sealed record TodoPatchDto(
    string? Title = null,
    string? Body = null,
    string? Due = null,
    string? Status = null,
    string? Project = null);

/// <summary>
/// The Audio→TODO state block (§5.4, Phase 5 Unit 2) — part of GET /api/state (<c>audioTodo</c>)
/// and pushed on every flip as the <c>audio-todo-state</c> SSE event.
/// </summary>
public sealed record AudioTodoDto(
    bool Enabled,
    bool Capturing,
    DateTimeOffset? LastChunkAt,
    bool? SttAvailable,
    string Language,
    bool IncludeSystemAudio = false,
    bool SystemAudioAvailable = false,
    string? CaptureError = null,
    string? SystemAudioError = null);
