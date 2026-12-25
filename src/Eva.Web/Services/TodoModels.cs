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

/// <summary>One todo (GET /api/todos — newest first; §5.5 tab 1 row shape).</summary>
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
    TodoAttachmentDto? Attachment);

/// <summary>POST /api/todos — quick-add (§5.5). The todo's ≥1 AI-proposed next action
/// lives in the request pipeline as a <c>TodoFollowUp</c> request (10D-2a), not on the
/// todo record — the TODO band reads it via <c>/api/requests?taskType=TodoFollowUp</c>.
/// `AttachmentIds` (Wave 4-prep, §5.2 "Add to Todo list"): RAM attachment-list ids —
/// text rides into the body, images persist with the todo (the TodoFollowUp request's
/// data folder); audio is rejected until a transcription flow exists.</summary>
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
