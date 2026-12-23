namespace Eva.Web.Services;

// Contract mirrors of the Phase-5 todo/action/voice-proposal REST API (Units 1a/1b/2) —
// Eva.Web consumes exactly the same surface as the Avalonia widget, so the TODO tab and
// any future surface cannot drift. Kept as local records on purpose: Eva.Web must not
// reference Eva.Backend.

/// <summary>
/// Attachment METADATA of a todo (§5.5/§6.1: image/audio bytes are never persisted or
/// rendered — only kind/mime/size/name travel here, the chat-attachment discipline).
/// </summary>
public sealed record TodoAttachmentDto(
    string Kind,
    string? MimeType,
    long SizeBytes,
    string? Name);

/// <summary>
/// One action logged onto a todo (§6.8). <c>Status</c> is one of
/// pending|executed|failed|rejected; <c>Context</c> is a canonical flat-JSON string
/// (the tab renders handlerId/title/status/outcome — it never needs the context fields).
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
    TodoAttachmentDto? Attachment,
    IReadOnlyList<TodoActionDto> Actions);

/// <summary>POST /api/todos — quick-add (§5.5). The 201 body already carries ≥1 proposal.</summary>
public sealed record TodoCreateDto(
    string Title,
    string? Body = null,
    string? Source = null,
    string? Project = null,
    string? Due = null,
    TodoAttachmentDto? Attachment = null);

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

/// <summary>POST /api/actions/{id}/execute — the "Do it" outcome (§6.8).</summary>
public sealed record ActionExecutionDto(
    bool Success,
    string? OutcomeText,
    string? Error,
    string TodoId,
    string? TodoTitle,
    string ActionId,
    string HandlerId);

/// <summary>
/// One voice todo proposal (§5.4: LLM-extracted from transcripts; pending proposals are
/// one-click accept/edit/reject — they are NOT todos until accepted). <c>TodoId</c> is
/// set once accepted. Status: pending|accepted|rejected.
/// </summary>
public sealed record VoiceProposalDto(
    string Id,
    string Status,
    string Title,
    string? Notes,
    string? Due,
    IReadOnlyList<string> TranscriptIds,
    string? TranscriptExcerpt,
    string? TodoId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DecidedAt);

/// <summary>PATCH /api/voice/proposals/{id} — pending proposals only (null keep / "" clear).</summary>
public sealed record VoiceProposalEditDto(
    string? Title = null,
    string? Notes = null,
    string? Due = null);

/// <summary>POST /api/voice/proposals/{id}/accept — proposal + the new todo's id.</summary>
public sealed record VoiceProposalAcceptResultDto(
    VoiceProposalDto Proposal,
    string TodoId);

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
