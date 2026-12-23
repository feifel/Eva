using System.Text.Json;

namespace Eva.Shell.Services;

// Chat/template contract mirrors for the Avalonia widget (§3 "server renders, shell
// displays") — the shell consumes exactly the same REST/SSE surface as the Blazor UI.
// Kept as local records on purpose: Eva.Shell must not reference Eva.Backend or Eva.Web.

/// <summary>
/// One SSE frame from POST /api/chat/stream:
/// <c>data: {"type":…,"payload":{…},"at":"…"}</c> followed by a blank line.
/// Types: chat-conversation (always first, carries conversationId), chat-token
/// (conversationId + text delta), chat-done (conversationId + messageId — answer
/// persisted), chat-error (conversationId + error — terminal, nothing persisted).
/// </summary>
public sealed record ChatFrame(string Type, JsonElement Payload, string? At)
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

/// <summary>A chat attachment (Phase 2 widget: text attachments from the clipboard).</summary>
public sealed record ChatAttachmentRequestDto(string Kind, string? Text = null, string? AttachmentId = null);

/// <summary>POST /api/chat/stream — one chat turn. Without conversationId a new
/// conversation is created; the first chat-conversation frame reports the id.</summary>
public sealed record ChatStreamRequestDto(
    string Text,
    string? ConversationId = null,
    string? TemplateId = null,
    IReadOnlyList<ChatAttachmentRequestDto>? Attachments = null,
    string? Title = null);

/// <summary>POST/PUT /api/templates payload (name and body required).</summary>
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
