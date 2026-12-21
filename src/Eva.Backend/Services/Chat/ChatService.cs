using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Templates;

namespace Eva.Backend.Services.Chat;

/// <summary>An attachment of a chat turn. Text attachments may be persisted (they are
/// user text); image attachments are RAM-only for the turn — only metadata is recorded
/// (§6.1/§9: screenshots are never persisted unless explicitly attached in a later phase).</summary>
public sealed record ChatAttachment(string Kind, string? Text = null, byte[]? ImageBytes = null, string? MimeType = null);

/// <summary>One chat turn: prompt text, optional template, optional attachments.</summary>
public sealed record ChatTurn(
    string Text,
    string? ConversationId = null,
    string? TemplateId = null,
    IReadOnlyList<ChatAttachment>? Attachments = null,
    string? Title = null);

/// <summary>
/// One SSE frame of a chat stream. Kind: `conversation` (id resolved/created — always
/// the FIRST frame), `token` (assistant text delta), `done` (answer complete + persisted;
/// carries the assistant message id), `error` (stream aborted with a diagnostic; nothing
/// further is persisted for the turn).
/// </summary>
public sealed record ChatStreamEvent(
    string Kind,
    string? ConversationId = null,
    string? MessageId = null,
    string? Text = null,
    string? Error = null);

/// <summary>
/// Chat turn pipeline (§5.5 tab 3): resolve/create conversation → persist the user
/// message → render the template (§5.3, backend-side) → stream the LLM answer →
/// assemble → persist the assistant message ONCE when complete.
///
/// Cancellation semantics: an <see cref="OperationCanceledException"/> (client gone,
/// RequestAborted) propagates — NO assistant message is persisted for an incomplete
/// turn ("persisted once complete"). The user message was a real user action and stays
/// durable (uncommitted until the next batch boundary; startup reconciliation flushes).
///
/// Persistence order per §6.7: vault first, cache after; the turn's Git commit happens
/// with the assistant message (bounded batch).
/// </summary>
public sealed class ChatService
{
    /// <summary>How many previous messages of a conversation are sent as LLM context.</summary>
    public const int HistoryLimit = 20;

    private const int TitleMaxLength = 80;

    private static readonly JsonSerializerOptions AttachmentJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ILlmProvider _provider;
    private readonly ConversationStore _store;
    private readonly TemplateStore _templates;
    private readonly EvaEventHub _events;

    public ChatService(
        ILlmProvider provider,
        ConversationStore store,
        TemplateStore templates,
        EvaEventHub events)
    {
        _provider = provider;
        _store = store;
        _templates = templates;
        _events = events;
    }

    public async IAsyncEnumerable<ChatStreamEvent> StreamTurnAsync(
        ChatTurn turn,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        // 1. Conversation — created on first use; the id is reported before any token.
        var conversation = await ResolveConversationAsync(turn, ct);
        yield return new ChatStreamEvent("conversation", ConversationId: conversation.Id);

        // 2. LLM context snapshot BEFORE the new user message lands in the cache —
        //    history + rendered prompt are assembled from it (no double user turn).
        var history = (await _store.GetMessagesAsync(conversation.Id, ct)).TakeLast(HistoryLimit).ToList();

        // 3. User message — durable file (no commit yet), cache mirror, RAM attachments
        //    never serialized as bytes.
        await _store.AppendUserMessageAsync(
            conversation, turn.Text, BuildAttachmentJson(turn.Attachments), ct);

        // 4. LLM request — history + rendered prompt + RAM image attachments.
        var rendered = await RenderPromptAsync(turn, ct);
        var request = new LlmRequest(
            Messages:
            [
                ..history.Select(m => new LlmMessage(m.Role, m.Content)),
                new LlmMessage("user", rendered.Content),
            ],
            Attachments: rendered.Attachments);

        // 5. Stream — tokens go out as they arrive; assembly happens in RAM.
        //    Manual enumeration so provider faults can be surfaced as an `error` frame
        //    (yield cannot live inside a catch clause), while client cancellation
        //    (OperationCanceledException) propagates untouched.
        //
        //    The finally guarantees the provider enumerator (and its HTTP connection)
        //    is disposed on EVERY exit path — including early consumer disposal: when
        //    the client disconnects mid-frame, `await foreach` on the caller side
        //    disposes THIS iterator, and the async-iterator machinery runs the finally.
        var answer = new StringBuilder();
        var enumerator = _provider.StreamAsync(request, ct).GetAsyncEnumerator(ct);
        string? streamError = null;

        try
        {
            while (true)
            {
                bool moved;
                try
                {
                    moved = await enumerator.MoveNextAsync();
                }
                catch (OperationCanceledException)
                {
                    throw; // client disconnect — the finally disposes; nothing is persisted
                }
                catch (Exception ex)
                {
                    streamError = ex.Message;
                    break;
                }

                if (!moved)
                    break;

                var chunk = enumerator.Current;
                if (chunk.Text is { Length: > 0 } text)
                {
                    answer.Append(text);
                    yield return new ChatStreamEvent("token", conversation.Id, Text: text);
                }
            }
        }
        finally
        {
            await enumerator.DisposeAsync();
        }

        if (streamError is not null)
        {
            yield return new ChatStreamEvent("error", conversation.Id, Error: streamError);
            yield break;
        }

        // 6. Complete — persist the assistant answer ONCE (vault commit + cache), then
        //    tell every listener (Chat tab, widget) that the conversation changed.
        var assistant = await _store.AppendAssistantMessageAsync(conversation, answer.ToString(), null, ct);
        _events.Publish(new ServerEvent(
            "conversation-updated",
            new { conversationId = conversation.Id, messageId = assistant.Id },
            DateTimeOffset.UtcNow));

        yield return new ChatStreamEvent("done", conversation.Id, MessageId: assistant.Id);
    }

    // -- helpers -----------------------------------------------------------------------

    private async Task<ConversationRecord> ResolveConversationAsync(ChatTurn turn, CancellationToken ct)
    {
        if (turn.ConversationId is null)
            return await _store.CreateAsync(
                _provider.Info.Id, turn.Title ?? Truncate(turn.Text), ct);

        var existing = await _store.GetRecordAsync(turn.ConversationId, ct)
                       ?? throw new KeyNotFoundException($"conversation '{turn.ConversationId}' not found");

        if (string.IsNullOrWhiteSpace(existing.Title) && !string.IsNullOrWhiteSpace(turn.Text))
            return await _store.SetTitleAsync(existing, Truncate(turn.Text), ct);

        return existing;
    }

    private async Task<RenderedPrompt> RenderPromptAsync(ChatTurn turn, CancellationToken ct)
    {
        var textAttachments = (turn.Attachments ?? [])
            .Where(a => a.Kind.Equals("text", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(a.Text))
            .Select(a => a.Text!)
            .ToList();
        var hasImage = (turn.Attachments ?? []).Any(a => a.ImageBytes is { Length: > 0 });

        string content;
        if (!string.IsNullOrWhiteSpace(turn.TemplateId))
        {
            var template = await _templates.GetAsync(turn.TemplateId, ct)
                             ?? throw new KeyNotFoundException($"template '{turn.TemplateId}' not found");

            // {worklog} (Phase 4) and {wiki_context} (Phase 6) have no producers yet —
            // the renderer turns absent context into empty strings.
            content = TemplateRenderer.Render(template.Body, new TemplateContext(
                Text: string.Join("\n\n", textAttachments),
                Screenshot: hasImage ? "[screenshot attached]" : null,
                Prompt: turn.Text,
                Worklog: null,
                WikiContext: null));
        }
        else
        {
            content = turn.Text;
            if (textAttachments.Count > 0)
            {
                var parts = new List<string> { turn.Text };
                parts.AddRange(textAttachments.Select(t => "Attached text:\n" + t));
                content = string.Join("\n\n", parts);
            }
        }

        // Image attachments ride along RAM-only for this request (§6.1/§9).
        var attachments = (turn.Attachments ?? [])
            .Where(a => a.ImageBytes is { Length: > 0 })
            .Select(a => new LlmAttachment("image", Text: null, ImageBytes: a.ImageBytes, MimeType: a.MimeType))
            .ToList();

        return new RenderedPrompt(content, attachments);
    }

    /// <summary>
    /// Attachment metadata for `messages.attachment_json`: text quotes are persisted
    /// (they are user text); image entries record ONLY kind/mime/size — never bytes.
    /// </summary>
    private static string? BuildAttachmentJson(IReadOnlyList<ChatAttachment>? attachments)
    {
        if (attachments is null || attachments.Count == 0)
            return null;

        var entries = attachments.Select(a => a.Kind.ToLowerInvariant() switch
        {
            "text" => (object)new { kind = "text", text = a.Text },
            "image" => new { kind = "image", mimeType = a.MimeType, sizeBytes = a.ImageBytes?.Length ?? 0 },
            _ => new { kind = a.Kind },
        }).ToList();

        return JsonSerializer.Serialize(entries, AttachmentJsonOptions);
    }

    private static string Truncate(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= TitleMaxLength ? trimmed : string.Concat(trimmed.AsSpan(0, TitleMaxLength), "…");
    }

    private sealed record RenderedPrompt(string Content, IReadOnlyList<LlmAttachment> Attachments);
}
