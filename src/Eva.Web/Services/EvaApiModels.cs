using System.Text.Json;

namespace Eva.Web.Services;

// Contract mirrors of the backend REST/SSE API (§3/§7) — Eva.Web consumes exactly the
// same surface as the Avalonia widget, so the maximized view and the widget can never
// drift apart. Kept as local records on purpose: Eva.Web must not reference Eva.Backend.

/// <summary>Conversation row (Chat tab sidebar, §5.5 tab 3).</summary>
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
public sealed record ConversationDetailDto(
    ConversationDto Conversation,
    IReadOnlyList<ChatMessageDto> Messages);

/// <summary>GET /api/search/messages — one FTS5 hit over all message content (§5.5).</summary>
public sealed record MessageSearchDto(
    string Id,
    string ConversationId,
    string Role,
    string Content,
    string? CreatedAt,
    string? ConversationTitle);

/// <summary>Template row (picker + manager, §5.3).</summary>
public sealed record TemplateDto(
    string Id,
    string Name,
    string Body,
    string? ContextRequirements,
    string? Target,
    int SortOrder,
    bool Enabled);

/// <summary>POST/PUT /api/templates payload.</summary>
public sealed record TemplateUpsertDto(
    string Name,
    string Body,
    string? ContextRequirements = null,
    string? Target = null,
    int? SortOrder = null,
    bool? Enabled = null);

/// <summary>POST /api/templates/{id}/render — placeholder preview request.</summary>
public sealed record TemplateRenderRequestDto(
    string? Text = null,
    string? Prompt = null,
    string? Screenshot = null,
    string? Worklog = null,
    string? WikiContext = null);

/// <summary>Rendered template body + the known placeholder names.</summary>
public sealed record TemplateRenderResultDto(string Body, IReadOnlyList<string> KnownPlaceholders);

/// <summary>A chat attachment (mirrors ChatAttachmentDto — Phase 2 UI sends text attachments only).</summary>
public sealed record ChatAttachmentDto(
    string Kind,
    string? Text = null,
    string? ImageBase64 = null,
    string? MimeType = null);

/// <summary>POST /api/chat/stream — one chat turn.</summary>
public sealed record ChatRequestDto(
    string Text,
    string? ConversationId = null,
    string? TemplateId = null,
    IReadOnlyList<ChatAttachmentDto>? Attachments = null,
    string? Title = null);

/// <summary>
/// One SSE frame from /api/chat/stream or /api/events:
/// <c>data: {"type":…,"payload":{…},"at":"…"}</c>. The payload shape depends on the type
/// (chat-conversation/chat-token/chat-done/chat-error, conversation-updated, state-changed,
/// connected, heartbeat) — consumers read the fields they need via <see cref="JsonElement"/>.
/// </summary>
public sealed record ServerFrame(string Type, JsonElement Payload, string? At)
{
    /// <summary>Reads a string property from the frame payload (null when absent).</summary>
    public string? GetString(string property)
    {
        if (Payload.ValueKind == JsonValueKind.Object &&
            Payload.TryGetProperty(property, out var value) &&
            value.ValueKind is JsonValueKind.String)
        {
            return value.GetString();
        }

        return null;
    }
}

/// <summary>
/// One persisted attachment of a message (parsed from <c>messages.attachment_json</c>).
/// Text attachments quote the attached text; image attachments record metadata only —
/// never bytes (§6.1/§9).
/// </summary>
public sealed record MessageAttachment(string Kind, string? Text, string? MimeType, long? SizeBytes)
{
    /// <summary>Parses the attachment_json column; null/blank/unparseable → empty list.</summary>
    public static IReadOnlyList<MessageAttachment> Parse(string? attachmentJson)
    {
        if (string.IsNullOrWhiteSpace(attachmentJson))
            return [];

        var result = new List<MessageAttachment>();
        try
        {
            using var doc = JsonDocument.Parse(attachmentJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return result;

            foreach (var element in doc.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object)
                    continue;

                var kind = element.TryGetProperty("kind", out var kindEl) && kindEl.ValueKind == JsonValueKind.String
                    ? kindEl.GetString() ?? "text"
                    : "text";
                var text = element.TryGetProperty("text", out var textEl) && textEl.ValueKind == JsonValueKind.String
                    ? textEl.GetString()
                    : null;
                var mimeType = element.TryGetProperty("mimeType", out var mimeEl) && mimeEl.ValueKind == JsonValueKind.String
                    ? mimeEl.GetString()
                    : null;
                long? sizeBytes = element.TryGetProperty("sizeBytes", out var sizeEl) &&
                                  sizeEl.ValueKind == JsonValueKind.Number
                    ? sizeEl.GetInt64()
                    : null;

                result.Add(new MessageAttachment(kind, text, mimeType, sizeBytes));
            }
        }
        catch (JsonException)
        {
            // Corrupt attachment metadata must not break the thread view.
        }

        return result;
    }
}

/// <summary>GET /api/llm/status (§6.3).</summary>
public sealed record LlmStatusDto(string Provider, string DisplayName, GitHubStatusDto GitHub);

public sealed record GitHubStatusDto(
    bool ClientIdConfigured, bool SecretStoreAvailable, bool CliAvailable,
    bool SignedIn, string? Login, GitHubSignInDto? Pending, string? Error);

public sealed record GitHubSignInDto(string UserCode, string VerificationUri, DateTimeOffset ExpiresAt);

/// <summary>GET /api/m365/status (§6.4).</summary>
public sealed record M365StatusDto(
    bool Enabled, bool Configured, bool Supported, bool SignedIn, string? Account,
    bool SigningIn, bool ConsentRequired, bool BackgroundPolling, IReadOnlyList<string> Scopes, string? Error, string? TokenState = null);
