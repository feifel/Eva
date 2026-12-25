using System.Text.Json;

namespace Eva.Shell.Services;

// Chat contract mirrors for the Avalonia widget (§3 "server renders, shell displays") —
// the shell consumes exactly the same REST/SSE surface as the Blazor UI. Kept as local
// records on purpose: Eva.Shell must not reference Eva.Backend or Eva.Web.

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
            value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }

        return null;
    }
}

/// <summary>A chat attachment (Phase 2 widget: text attachments from the clipboard).</summary>
public sealed record ChatAttachmentRequestDto(string Kind, string? Text = null, string? AttachmentId = null);

/// <summary>POST /api/chat/stream — one chat turn. Without conversationId a new
/// conversation is created; the first chat-conversation frame reports the id.
/// (Wave 2b: the template system is retired — no templateId; the wiki-draft intent is
/// a Blazor-composer concern for now, the widget sends plain turns.)
/// Wave 4 (§5.2): <c>attachmentIds</c> are ids from the RAM attachment list
/// (GET /api/attachments) — text/image ids ride the turn and are CONSUMED (dropped)
/// once the turn is accepted (drop-on-attempt); audio ids are rejected (400) until a
/// transcription flow exists. The widget sends ids ONLY (the attachment list is the
/// single source — no legacy kind/text/image block from the widget).</summary>
public sealed record ChatStreamRequestDto(
    string Text,
    string? ConversationId = null,
    IReadOnlyList<ChatAttachmentRequestDto>? Attachments = null,
    string? Title = null,
    IReadOnlyList<string>? AttachmentIds = null);
