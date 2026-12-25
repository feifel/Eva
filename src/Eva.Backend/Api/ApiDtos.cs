namespace Eva.Backend.Api;

/// <summary>GET /api/health.</summary>
public sealed record HealthDto(string Status, string Version, int Port);

/// <summary>One counter tile (widget strip, §5.1/§5.6).</summary>
public sealed record CounterDto(string Id, string Label, int? Value, bool Stale, DateTimeOffset FetchedAt);

/// <summary>Recording toggles (§5.4) — Phase 1: both off.</summary>
public sealed record RecordingStatusDto(bool ScreenRecording, bool AudioRecording);

/// <summary>Template row for widget dropdown / CRUD (§5.3).</summary>
public sealed record TemplateDto(
    string Id,
    string Name,
    string Body,
    string? ContextRequirements,
    string? Target,
    int SortOrder,
    bool Enabled);

/// <summary>GET /api/state — the thin-client snapshot both widget and Blazor UI render.</summary>
public sealed record StateSnapshotDto(
    string Version,
    DateTimeOffset UtcNow,
    IReadOnlyList<CounterDto> Counters,
    IReadOnlyList<TemplateDto> Templates,
    RecordingStatusDto Recording,
    WorklogEnvironmentDto Worklog,
    /// <summary>Audio→TODO block (§5.4, Phase 5 Unit 2) — toggle/indicator state.</summary>
    AudioTodoDto AudioTodo,
    Eva.Backend.Services.M365.M365TokenStatus? M365Token = null,
    /// <summary>
    /// Wave 2a (CR 2026-12-25, §5.4): ● record + ◎ bullseye indicator block — additive,
    /// the Phase-4/5 recording flags above stay untouched until Wave 2b retires them.
    /// </summary>
    RecordingsStateDto? Recordings = null);

/// <summary>POST/PUT template payloads.</summary>
public sealed record TemplateUpsertDto(
    string Name,
    string Body,
    string? ContextRequirements = null,
    string? Target = null,
    int? SortOrder = null,
    bool? Enabled = null);

// -- Chat (§5.5 tab 3) ---------------------------------------------------------------

/// <summary>A chat attachment. `kind` is `text` (clipboard/selected text — persisted as
/// a message attachment) or `image` (RAM-only for the turn, §6.1/§9; only metadata is
/// recorded). Image bytes travel base64 in the request and are NEVER persisted.</summary>
public sealed record ChatAttachmentDto(
    string Kind,
    string? Text = null,
    string? ImageBase64 = null,
    string? MimeType = null,
    string? AttachmentId = null);

/// <summary>POST /api/chat/stream — one chat turn. Without `conversationId` a new
/// conversation is created (title: `title` or a truncation of `text`).</summary>
public sealed record ChatRequestDto(
    string Text,
    string? ConversationId = null,
    string? TemplateId = null,
    IReadOnlyList<ChatAttachmentDto>? Attachments = null,
    string? Title = null);

/// <summary>Conversation row (Chat tab sidebar).</summary>
public sealed record ConversationDto(
    string Id,
    string Provider,
    string? ExternalConversationId,
    string? Title,
    string? CreatedAt);

/// <summary>One message of a conversation thread.</summary>
public sealed record ChatMessageDto(
    string Id,
    string ConversationId,
    string Role,
    string Content,
    string? CreatedAt,
    string? AttachmentJson);

/// <summary>GET /api/conversations/{id}.</summary>
public sealed record ConversationDetailDto(ConversationDto Conversation, IReadOnlyList<ChatMessageDto> Messages);

/// <summary>GET /api/search/messages — one FTS5 hit over all message content (§5.5).</summary>
public sealed record MessageSearchDto(
    string Id,
    string ConversationId,
    string Role,
    string Content,
    string? CreatedAt,
    string? ConversationTitle);

/// <summary>POST /api/templates/{id}/render — placeholder preview (§5.3).</summary>
public sealed record TemplateRenderRequestDto(
    string? Text = null,
    string? Prompt = null,
    string? Screenshot = null,
    string? Worklog = null,
    string? WikiContext = null);

/// <summary>Rendered template body.</summary>
public sealed record TemplateRenderResultDto(string Body, IReadOnlyList<string> KnownPlaceholders);

// -- Voice (§5.2 Talk, §5.3 Read-aloud, §6.5 sidecar contract) -------------------------

/// <summary>POST /api/voice/record/start — Talk button armed (§5.2).</summary>
public sealed record VoiceRecordStartDto(bool Recording, int MaxDurationSeconds, bool SidecarRunning);

/// <summary>
/// Optional body of POST /api/voice/record/start. `language` selects the STT language
/// for the upcoming transcription (m10, §6.5 "configurable"; default from config,
/// validated against the sidecar's supported list). Absent body → defaults.
/// </summary>
public sealed record VoiceRecordStartRequestDto(string? Language = null);

/// <summary>GET /api/voice/state — UI indicators: recording dot, sidecar status, defaults.</summary>
public sealed record VoiceStateDto(
    bool Recording,
    bool SidecarRunning,
    double ElapsedSeconds,
    float PeakLevel,
    string DefaultVoice,
    string DefaultLanguage);

/// <summary>
/// POST /api/voice/speak — Read-aloud (§5.3 template 1). `play` defaults to true;
/// `play=false` returns the WAV bytes instead (tests / later browser path). `speed`
/// is validated (0.5–2.0) and forwarded but NOT applied — Libra-TTS has no rate
/// parameter (sidecar report, open question 2). `stream` (default false) opts into
/// §6.5 streaming TTS (CR 2026-12-25): the sidecar synthesizes sentence-by-sentence
/// and playback of each sentence starts as soon as its chunk arrives — first audio
/// before full synthesis. NOTE: with stream=true the request completes when the
/// LAST sentence's playback has STARTED (the call no longer returns at the first
/// chunk — the HTTP response carries the final outcome).
/// </summary>
public sealed record VoiceSpeakRequestDto(
    string Input,
    string? Voice = null,
    string? Language = null,
    double? Speed = null,
    bool? Play = null,
    bool? Stream = null);

/// <summary>POST /api/voice/speak with play=true — spoken, not returned as bytes.</summary>
public sealed record VoiceSpeakResultDto(
    bool Spoken,
    string Voice,
    string Language,
    int SampleRateHz,
    double? DurationSeconds);
