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
    RecordingStatusDto Recording);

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
    string? MimeType = null);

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
