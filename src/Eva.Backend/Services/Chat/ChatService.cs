using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Templates;
using Eva.Backend.Services.Todos;
using Eva.Backend.Services.Vision;
using Eva.Backend.Services.Wiki;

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
/// carries the assistant message id and — when the turn was answered by the vision
/// pipeline — a provenance `source`, e.g. "screenshot"), `error` (stream aborted with a
/// diagnostic; nothing further is persisted for the turn).
/// </summary>
public sealed record ChatStreamEvent(
    string Kind,
    string? ConversationId = null,
    string? MessageId = null,
    string? Text = null,
    string? Error = null,
    string? Source = null);

/// <summary>
/// Chat turn pipeline (§5.5 tab 3): resolve/create conversation → persist the user
/// message → render the template (§5.3, backend-side) → stream the LLM answer →
/// assemble → persist the assistant message ONCE when complete.
///
/// Vision integration (§5.3 templates 6/8, §6.3): when a turn carries an image
/// attachment AND the vision pipeline is available, template #6 answers directly with
/// the VLM's Markdown extraction (no chat-LLM call) and template #8 feeds the
/// extraction into an LLM todo-proposal pass (Phase-3 chat-only; the Phase-5 TODO
/// store is the hookup point). All other turns — including plain image attachments —
/// ride the normal path, where image bytes travel RAM-only to the LLM provider as
/// OpenAI content parts (§6.1/§9: metadata-only in the vault, bytes never persisted).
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
    private readonly IVisionProvider _vision;
    private readonly TodosOptions _todosOptions;
    private readonly TodoRepository? _todoRepository;
    private readonly ActionExecutionService? _actionExecution;

    // Wiki domain (Phase 6 Unit 1) — optional seams: chat-only tests build ChatService
    // without wiki infrastructure; production DI always supplies them.
    private readonly WikiService? _wiki;
    private readonly WikiDraftService? _wikiDraft;

    public ChatService(
        ILlmProvider provider,
        ConversationStore store,
        TemplateStore templates,
        EvaEventHub events,
        IVisionProvider vision,
        // Confirmation dependencies are optional test seams (chat-only tests build
        // ChatService without todo infrastructure); production DI always supplies them.
        TodosOptions? todosOptions = null,
        TodoRepository? todoRepository = null,
        ActionExecutionService? actionExecution = null,
        WikiService? wiki = null,
        WikiDraftService? wikiDraft = null)
    {
        _provider = provider;
        _store = store;
        _templates = templates;
        _events = events;
        _vision = vision;
        _todosOptions = todosOptions ?? new TodosOptions();
        _todoRepository = todoRepository;
        _actionExecution = actionExecution;
        _wiki = wiki;
        _wikiDraft = wikiDraft;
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

        // 3b. Chat confirmation (§5.5: "ok, please do this") — intercepted BEFORE any
        //     LLM call: a plain-text turn matching a configured phrase executes the
        //     most recent PENDING action BOUND TO THIS CONVERSATION through the same
        //     single-flight path as the API; an unbound confirmation streams a
        //     deterministic clarification and executes NOTHING. Templates and image
        //     turns keep their own explicit intents and never confirm.
        if (_todoRepository is not null && _actionExecution is not null &&
            IsPlainTurn(turn) &&
            ChatConfirmation.IsConfirmation(turn.Text, _todosOptions.ConfirmationPhrases))
        {
            await foreach (var evt in StreamConfirmationAsync(
                               conversation, _todoRepository, _actionExecution, ct))
                yield return evt;
            yield break;
        }

        // 3c. Wiki draft turn (§5.5 tab 4 / template 3): ANY template whose target is
        //     "wiki" turns the turn into a wiki-draft turn — the LLM answers with a
        //     strict-JSON draft, the inbox proposal is written durably and the client
        //     receives ONE readable preview message (the raw JSON is never streamed to
        //     the user). Bounded LLM leg (WikiDraftService) — the turn can never hang
        //     and always ends with an inbox proposal. Template turns are never
        //     confirm-eligible (IsPlainTurn above), so a wiki draft turn is never
        //     confirm-eligible either.
        var draftTemplate = !string.IsNullOrWhiteSpace(turn.TemplateId)
            ? await _templates.GetAsync(turn.TemplateId, ct)
            : null;
        if (draftTemplate?.Target == "wiki" && _wikiDraft is not null)
        {
            await foreach (var evt in StreamWikiDraftAsync(conversation, turn, ct))
                yield return evt;
            yield break;
        }

        // 4. What answers this turn?
        //    - Template #6 + image + vision available: the VLM extraction IS the answer
        //      (Markdown, copyable per §5.3) — no chat-LLM call.
        //    - Template #8 + image + vision available: the extraction feeds an LLM
        //      todo-proposal pass (Phase-3 chat-only form; the Phase-5 TODO store —
        //      source=screenshot todos with one-click accept — is the hookup point).
        //    - Everything else (incl. plain image attachments): template rendering;
        //      image bytes ride RAM-only to the LLM provider as content parts.
        var image = FirstImage(turn);
        var visionTurn = image is not null && _vision.IsAvailable &&
                         (turn.TemplateId == TemplateIds.ExtractText ||
                          turn.TemplateId == TemplateIds.ScreenshotTodo);

        string? directAnswer = null;
        string? source = null;
        string llmContent;
        IReadOnlyList<LlmAttachment> llmAttachments;

        if (visionTurn)
        {
            // Manual catch-then-yield (a yield cannot live inside a catch clause):
            // provider faults surface as an `error` frame, client cancellation
            // (OperationCanceledException) propagates untouched.
            string extracted = string.Empty;
            string? visionError = null;
            try
            {
                extracted = await _vision.ExtractTextAsync(image!, ct);
            }
            catch (OperationCanceledException)
            {
                throw; // client disconnect — nothing further is persisted for the turn
            }
            catch (Exception ex)
            {
                visionError = ex.Message;
            }

            if (visionError is not null)
            {
                yield return new ChatStreamEvent("error", conversation.Id, Error: visionError);
                yield break;
            }

            source = "screenshot"; // provenance marker on the done frame (chat-only in Phase 3)

            if (turn.TemplateId == TemplateIds.ExtractText)
            {
                // #6: the extraction itself is the chat answer.
                directAnswer = extracted;
                llmContent = string.Empty; // unused on the direct path
                llmAttachments = [];
            }
            else
            {
                // #8: extraction → LLM proposes a todo entry (title + next action).
                // The image is already consumed by the VLM; the proposal pass is text-only.
                llmContent = VisionPrompts.BuildScreenshotTodoPrompt(extracted, turn.Text);
                llmAttachments = [];
            }
        }
        else
        {
            var rendered = await RenderPromptAsync(turn, ct);
            llmContent = rendered.Content;
            llmAttachments = rendered.Attachments;
        }

        // 5. Answer — either the direct VLM result (template #6) or a streamed LLM turn.
        //
        //    Manual enumeration on the LLM path so provider faults can be surfaced as
        //    an `error` frame (yield cannot live inside a catch clause), while client
        //    cancellation (OperationCanceledException) propagates untouched.
        //
        //    The finally guarantees the provider enumerator (and its HTTP connection)
        //    is disposed on EVERY exit path — including early consumer disposal: when
        //    the client disconnects mid-frame, `await foreach` on the caller side
        //    disposes THIS iterator, and the async-iterator machinery runs the finally.
        var answer = new StringBuilder();
        if (directAnswer is not null)
        {
            answer.Append(directAnswer);
            yield return new ChatStreamEvent("token", conversation.Id, Text: directAnswer);
        }
        else
        {
            var messages = history.Select(m => new LlmMessage(m.Role, m.Content)).ToList();

            // Wiki grounding as SYSTEM context (§5.5: toggled entries are "system
            // context for local/cloud LLM calls") — plain turns only: template turns
            // receive the same context through the {wiki_context} placeholder inside
            // their rendered body (no duplication). MockProvider is unaffected (its
            // echo reads the last USER message).
            if (string.IsNullOrWhiteSpace(turn.TemplateId) && _wiki is not null)
            {
                var wikiContext = await _wiki.BuildContextAsync(ct);
                if (!string.IsNullOrWhiteSpace(wikiContext))
                    messages.Insert(0, new LlmMessage("system", "Wiki context (grounding):\n" + wikiContext));
            }

            var request = new LlmRequest(
                Messages:
                [
                    ..messages,
                    new LlmMessage("user", llmContent),
                ],
                Attachments: llmAttachments);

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
        }

        // 6. Complete — persist the assistant answer ONCE (vault commit + cache), then
        //    tell every listener (Chat tab, widget) that the conversation changed.
        var assistant = await _store.AppendAssistantMessageAsync(conversation, answer.ToString(), null, ct);
        _events.Publish(new ServerEvent(
            "conversation-updated",
            new { conversationId = conversation.Id, messageId = assistant.Id },
            DateTimeOffset.UtcNow));

        yield return new ChatStreamEvent("done", conversation.Id, MessageId: assistant.Id, Source: source);
    }

    // -- chat confirmation (§5.5 "ok, please do this") ----------------------------------

    /// <summary>
    /// A turn that can confirm a proposal: no template (templates are explicit
    /// intents) and no attachments (image/text attachments carry their own payload).
    /// </summary>
    private static bool IsPlainTurn(ChatTurn turn) =>
        string.IsNullOrWhiteSpace(turn.TemplateId) &&
        (turn.Attachments is null || turn.Attachments.Count == 0);

    /// <summary>
    /// The deterministic confirmation turn: resolve the most recent PENDING action
    /// bound to THIS conversation (never an unbound one — §5.5), execute it through
    /// the shared single-flight path, stream the outcome and persist it like any
    /// other turn (the assistant message commits the turn — the same vault-first,
    /// one-commit-per-completed-turn discipline as the LLM path). No LLM call, ever.
    /// </summary>
    private async IAsyncEnumerable<ChatStreamEvent> StreamConfirmationAsync(
        ConversationRecord conversation,
        TodoRepository todoRepository,
        ActionExecutionService actionExecution,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var bound = await todoRepository.FindLatestPendingActionByConversationAsync(conversation.Id, ct);

        string answer;
        if (bound is null)
        {
            // Nothing is bound to this conversation — do NOT execute anything, just
            // clarify (deterministic text, no model).
            answer = "No pending action proposals in this conversation — add a todo (or ask me for one) " +
                     "and I'll suggest a next action you can confirm right here.";
        }
        else if (bound.HandlerId is ActionHandlerIds.MailDraft or ActionHandlerIds.TeamsDraft)
        {
            // Drafts need the preview and second click of the TODO tab (§6.8).
            answer = $"I don't create drafts from chat. Nothing was done.\nTo: " +
                     $"{(bound.Context is { } c && TodoActionContext.Parse(c) is { } values && values.TryGetValue("to", out var to) ? to : "(no recipient)")}\n" +
                     $"Subject: {bound.Title}\n{bound.Body}\n\nCheck it on the TODO tab and confirm there.";
        }
        else
        {
            var result = await actionExecution.ExecuteAsync(bound.Id, ct);
            answer = FormatConfirmationAnswer(result);
        }

        yield return new ChatStreamEvent("token", conversation.Id, Text: answer);

        // Persist ONCE — the assistant message commits the turn (bounded batch, §6.7)
        // and tells every listener the conversation changed.
        var assistant = await _store.AppendAssistantMessageAsync(conversation, answer, null, ct);
        _events.Publish(new ServerEvent(
            "conversation-updated",
            new { conversationId = conversation.Id, messageId = assistant.Id },
            DateTimeOffset.UtcNow));

        yield return new ChatStreamEvent("done", conversation.Id, MessageId: assistant.Id);
    }

    /// <summary>Success/failure text + action title for the confirmation answer.</summary>
    private static string FormatConfirmationAnswer(ActionExecutionResult result)
    {
        var title = !string.IsNullOrWhiteSpace(result.ActionTitle) ? result.ActionTitle! : result.HandlerId;

        return result.Status switch
        {
            ActionExecutionStatus.NotFound =>
                "That action proposal no longer exists — it may have been deleted.",
            ActionExecutionStatus.Conflict =>
                $"That action proposal is already being handled — {result.ConflictReason}.",
            _ => result.Success
                ? $"Done — {title}." +
                  (string.IsNullOrWhiteSpace(result.OutcomeText) ? string.Empty : "\n" + result.OutcomeText)
                : $"I couldn't complete '{title}'." +
                  (string.IsNullOrWhiteSpace(result.Error) ? string.Empty : " " + result.Error),
        };
    }

    // -- wiki draft turns (§5.5 tab 4 / template 3) ---------------------------------------

    /// <summary>
    /// The wiki-context string for template rendering (null when no wiki service is
    /// wired or nothing is toggled — the renderer then emits an empty string).
    /// </summary>
    private async Task<string?> BuildWikiContextAsync(CancellationToken ct) =>
        _wiki is null ? null : await _wiki.BuildContextAsync(ct);

    /// <summary>
    /// The deterministic wiki-draft turn: render the template (with {wiki_context}),
    /// run the bounded draft pipeline (LLM → strict parse → deterministic fallback),
    /// create the BORN-PROPOSED <c>WikiDraft</c> REQUEST durably (Phase 10D-2a — the
    /// request pipeline is the only wiki producer now; the legacy inbox is frozen) and
    /// stream ONE readable preview message — the raw draft JSON never reaches the
    /// client. The assistant message is persisted once (same vault-first discipline as
    /// every turn); the <c>request-updated</c>(proposed) event is emitted by
    /// <see cref="Eva.Backend.Services.Requests.RequestPipelineService"/> from
    /// <see cref="WikiDraftService"/>.
    /// </summary>
    private async IAsyncEnumerable<ChatStreamEvent> StreamWikiDraftAsync(
        ConversationRecord conversation,
        ChatTurn turn,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var rendered = await RenderPromptAsync(turn, ct);

        // Manual try/catch (a yield cannot live inside a catch clause — same pattern
        // as the vision path above): a durable-write surprise surfaces as an `error`
        // frame with nothing persisted for the turn; GenerateAsync itself swallows
        // provider faults/parse failures by design, so this is the rare path.
        WikiDraftOutcome? outcome = null;
        string? draftError = null;
        try
        {
            outcome = await _wikiDraft!.GenerateAsync(new WikiDraftRequest(
                rendered.Content,
                turn.Text,
                BuildDraftSourceContext(conversation, turn)), ct);
        }
        catch (OperationCanceledException)
        {
            throw; // client disconnect — nothing further is persisted for the turn
        }
        catch (Exception ex)
        {
            draftError = ex.Message;
        }

        if (draftError is not null)
        {
            yield return new ChatStreamEvent("error", conversation.Id, Error: draftError);
            yield break;
        }

        // ONE full assistant message with the readable preview (title + body + the
        // inbox note) — the user must never see raw draft JSON.
        yield return new ChatStreamEvent("token", conversation.Id, Text: outcome!.Preview);

        var assistant = await _store.AppendAssistantMessageAsync(conversation, outcome!.Preview, null, ct);
        _events.Publish(new ServerEvent(
            "conversation-updated",
            new { conversationId = conversation.Id, messageId = assistant.Id },
            DateTimeOffset.UtcNow));

        yield return new ChatStreamEvent("done", conversation.Id, MessageId: assistant.Id);
    }

    /// <summary>
    /// Provenance note for the inbox proposal: the conversation id plus an attachment
    /// summary (text excerpts capped, images as a marker — bytes are NEVER described
    /// beyond presence, §6.1). Capped again at write time by WikiDraftService.
    /// </summary>
    private static string BuildDraftSourceContext(ConversationRecord conversation, ChatTurn turn)
    {
        var parts = new List<string> { $"conversation {conversation.Id}" };
        foreach (var a in turn.Attachments ?? [])
        {
            if (a.ImageBytes is { Length: > 0 })
                parts.Add("screenshot attached");
            else if (!string.IsNullOrWhiteSpace(a.Text))
                parts.Add("text attachment: " + ClipForContext(a.Text!));
        }
        return string.Join("\n", parts);
    }

    /// <summary>Context-excerpt clip for the inbox provenance note (500 chars).</summary>
    private static string ClipForContext(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= 500 ? trimmed : string.Concat(trimmed.AsSpan(0, 500), "…");
    }

    // -- helpers -----------------------------------------------------------------------

    /// <summary>The first image attachment of a turn as RAM-only <see cref="ImageInput"/>, or null.</summary>
    private static ImageInput? FirstImage(ChatTurn turn)
    {
        var attachment = (turn.Attachments ?? [])
            .FirstOrDefault(a => a.ImageBytes is { Length: > 0 });
        return attachment is null
            ? null
            : new ImageInput(attachment.ImageBytes!, attachment.MimeType ?? "image/png");
    }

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

            // {wiki_context} (Phase 6 Unit 1) is produced from the ACCEPTED entries
            // toggled as chat context (§5.5); {worklog} still has no producer — the
            // renderer turns absent context into empty strings (§5.3 semantics).
            content = TemplateRenderer.Render(template.Body, new TemplateContext(
                Text: string.Join("\n\n", textAttachments),
                Screenshot: hasImage ? "[screenshot attached]" : null,
                Prompt: turn.Text,
                Worklog: null,
                WikiContext: await BuildWikiContextAsync(ct)));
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
