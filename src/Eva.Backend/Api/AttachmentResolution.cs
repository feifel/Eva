using System.Diagnostics.CodeAnalysis;
using System.Text;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Attachments;

namespace Eva.Backend.Api;

/// <summary>
/// Wave 4-prep (CR 2026-12-25): resolves RAM attachment-list ids (§5.2) into their
/// in-process payloads — shared by the chat-turn path (<c>POST /api/chat/stream</c>
/// <c>attachmentIds</c>), the refine path (<c>POST /api/llm/refine</c>) and the
/// add-to-todo path (<c>POST /api/todos</c> <c>attachmentIds</c>). The bytes NEVER
/// leave the process (§6.1): the REST surface carries ids and metadata only; the
/// store's <c>TryGetData</c> is the consumption seam.
///
/// Honest rules (documented Wave 4-prep decisions):
/// <list type="bullet">
///   <item>unknown/blank id → an honest 400 message naming the offending id — a
///     silent skip would hide client bugs and data loss;</item>
///   <item><b>audio is NOT auto-transcribed</b> → 400 "needs transcription first".
///     The on-demand STT flow for audio attachments is a later wave; silently
///     dropping or echoing raw audio would hide the gap (§5.2 defers it to
///     "transcribed via STT on demand or when an action needs text");</item>
///   <item>text → the UTF-8 payload (user text — a consumer MAY persist it as
///     content, like the todo body does);</item>
///   <item>image → the raw bytes + <c>image/png</c> (every image producer in the
///     list is a screenshot: 📷 capture + the bullseye ring — PNG by construction).</item>
/// </list>
/// </summary>
internal static class AttachmentResolution
{
    /// <summary>
    /// Resolves one attachment-list id into an <see cref="LlmAttachment"/> (the
    /// provider-neutral payload shape — chat and todo consumers map it to their own
    /// record type). Returns true on success (with <paramref name="attachment"/>);
    /// false with the honest 400 <paramref name="error"/> message otherwise. The
    /// store is read-only here — CONSUMPTION (removing the ids) is the caller's
    /// decision per flow (chat/todo drop-on-attempt; refine keeps them).
    /// </summary>
    public static bool TryResolve(
        AttachmentStore store,
        string id,
        [NotNullWhen(true)] out LlmAttachment? attachment,
        out string? error)
    {
        attachment = null;
        error = null;

        if (string.IsNullOrWhiteSpace(id))
        {
            error = "attachment id is required";
            return false;
        }

        // Meta first (the kind decides the payload), then the bytes — a concurrent
        // remove between the two lookups surfaces as "not found", never as garbage.
        if (!store.TryGetMeta(id, out var meta) || !store.TryGetData(id, out var data))
        {
            error = $"attachment '{id}' not found";
            return false;
        }

        switch (meta.Kind)
        {
            case AttachmentKind.Text:
                attachment = new LlmAttachment("text", Encoding.UTF8.GetString(data));
                return true;
            case AttachmentKind.Image:
                attachment = new LlmAttachment("image", ImageBytes: data, MimeType: "image/png");
                return true;
            default: // audio — §5.2: transcription is on-demand, never automatic
                error = $"audio attachment '{id}' needs transcription first — " +
                        "audio attachments are not transcribed automatically";
                return false;
        }
    }
}