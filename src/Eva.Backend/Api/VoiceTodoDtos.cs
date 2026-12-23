namespace Eva.Backend.Api;

/// <summary>
/// The Audio→TODO state block (§5.4) — folded into GET /api/state (<c>audioTodo</c>)
/// and pushed on every flip as the <c>audio-todo-state</c> SSE event.
/// </summary>
/// <param name="Enabled">The §5.4 toggle (user intent).</param>
/// <param name="Capturing">Capture is ACTUALLY running (mirrored by
/// <c>Recording.AudioRecording</c> — true only while the capture loop runs).</param>
/// <param name="LastChunkAt">End of the most recently persisted transcript chunk
/// (null = none yet this session).</param>
/// <param name="SttAvailable">Latest sidecar health/transcription outcome
/// (null = never probed — the toggle has not run yet).</param>
/// <param name="Language">STT language in use (§10: config default en, de selectable).</param>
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

/// <summary>
/// Body of <c>POST /api/voice/todo-listen</c> (§5.4 toggle). Absent body (or absent
/// <see cref="Enabled"/> field) FLIPS the current state; an explicit value sets it.
/// </summary>
public sealed record VoiceTodoListenRequestDto(bool? Enabled = null);

/// <summary>
/// One voice todo proposal (§5.4: LLM-extracted, one-click accept/edit/reject while
/// pending). <see cref="TodoId"/> is set once the proposal is accepted.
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

/// <summary>
/// Body of <c>PATCH /api/voice/proposals/{id}</c> (pending proposals only). Field
/// semantics mirror the todo PATCH: null = leave unchanged, "" = clear (notes/due).
/// </summary>
public sealed record VoiceProposalEditDto(
    string? Title = null,
    string? Notes = null,
    string? Due = null);

/// <summary>Response of <c>POST /api/voice/proposals/{id}/accept</c> — proposal + new todo id.</summary>
public sealed record VoiceProposalAcceptResultDto(
    VoiceProposalDto Proposal,
    string TodoId);

/// <summary>
/// One FTS5 hit over transcript text (<c>GET /api/search/transcripts?q=</c>, §6.7
/// transcripts_fts) — the same shape family as <see cref="MessageSearchDto"/>.
/// </summary>
public sealed record TranscriptSearchDto(
    string Id,
    string Text,
    string Language,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt);
