using Eva.Backend.Services.Capture;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Chat;
using Eva.Backend.Services.Counters;
using Eva.Backend.Services.Llm;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Voice;
using Eva.Backend.Services.Wiki;
using Microsoft.AspNetCore.Mvc;

namespace Eva.Backend.Api;

/// <summary>
/// REST + SSE API under /api — the thin-client contract for the Avalonia widget and the
/// Blazor maximized view (§3 "server renders, shell displays"). Both UIs consume exactly
/// this surface, so widget and browser UI can never drift apart.
/// </summary>
public static class ApiEndpoints
{
    public const string Version = "0.2.0-phase2";

    /// <summary>
    /// Decoded size cap for image attachments (10 MB). Over the cap → 413 Payload Too
    /// Large; malformed base64 → 400 Bad Request (both BEFORE the SSE stream starts).
    /// </summary>
    public const int MaxImageAttachmentBytes = 10 * 1024 * 1024;

    private static readonly IReadOnlyList<(string Id, string Label)> CounterLabels =
    [
        ("mail", "E-Mails to read"),
        ("teams", "Teams messages to answer"),
        ("jira_new", "New Jira tickets"),
        ("roadmap_ready", "Roadmap Ready Tracker"),
    ];

    public static IEndpointRouteBuilder MapEvaApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/health", (EvaPaths paths) =>
            Results.Json(new HealthDto("ok", Version, paths.Port)));

        api.MapGet("/state", async (
            CountersRepository counterCache,
            IWorklogEnvironment worklogEnvironment,
            AudioTodoService audioTodo,
            Eva.Backend.Services.M365.IM365Auth m365,
            Eva.Backend.Services.Attachments.RecordingService recordings,
            Eva.Backend.Services.Attachments.MicOwnerArbiter arbiter,
            CancellationToken ct) =>
        {
            var snapshot = await BuildStateAsync(
                counterCache, worklogEnvironment, audioTodo, ct);
            // Present only in the temporary M365 test-token mode.
            return Results.Json(snapshot with
            {
                M365Token = (m365 as Eva.Backend.Services.M365.GraphExplorerTokenAuth)?.Status,
                // Wave 2a (§5.4): the NEW ● record / ◎ bullseye indicators — additive block.
                Recordings = new RecordingsStateDto(
                    recordings.IsRecording,
                    Math.Round(recordings.Elapsed.TotalSeconds, 1),
                    recordings.MaxSeconds,
                    arbiter.BullseyeActive),
            });
        });

        api.MapGet("/settings", async (SettingsService settings, CancellationToken ct) =>
            Results.Json(await settings.GetAllAsync(ct: ct)));

        api.MapPut("/settings", async (
            [FromBody] Dictionary<string, string> updates,
            SettingsService settings,
            Eva.Backend.Services.Voice.VoiceLanguageSetting voiceLanguage,
            Eva.Backend.Services.Voice.VoiceNameSetting voiceName,
            EvaEventHub events,
            CancellationToken ct) =>
        {
            // 2026-12-31: the shared voice language is validated (en|de) and applied
            // live — no restart; explicit per-request languages still win.
            if (updates.TryGetValue(Eva.Backend.Services.Voice.VoiceLanguageSetting.SettingsKey, out var rawLanguage))
            {
                var normalized = Eva.Backend.Services.Voice.VoiceLanguageSetting.Normalize(rawLanguage);
                if (normalized is null)
                    return Results.Json(new { error = new
                    {
                        message = $"unsupported voiceLanguage '{rawLanguage}'; supported: en, de",
                        type = "invalid_request_error",
                    } }, statusCode: StatusCodes.Status400BadRequest);
                updates = new Dictionary<string, string>(updates)
                {
                    [Eva.Backend.Services.Voice.VoiceLanguageSetting.SettingsKey] = normalized,
                };
            }
            // Voice name: blank = back to the default (nina); otherwise a known voice.
            if (updates.TryGetValue(Eva.Backend.Services.Voice.VoiceNameSetting.SettingsKey, out var rawVoice))
            {
                var normalizedVoice = string.IsNullOrWhiteSpace(rawVoice)
                    ? "" : Eva.Backend.Services.Voice.VoiceNameSetting.Normalize(rawVoice);
                if (normalizedVoice is null)
                    return Results.Json(new { error = new
                    {
                        message = $"unsupported voiceName '{rawVoice}'; supported: "
                            + string.Join(", ", Eva.Backend.Services.Voice.VoiceService.KnownVoices),
                        type = "invalid_request_error",
                    } }, statusCode: StatusCodes.Status400BadRequest);
                updates = new Dictionary<string, string>(updates)
                {
                    [Eva.Backend.Services.Voice.VoiceNameSetting.SettingsKey] = normalizedVoice,
                };
            }
            var merged = await settings.UpdateAsync(updates, ct);
            if (updates.TryGetValue(Eva.Backend.Services.Voice.VoiceNameSetting.SettingsKey, out var appliedVoice))
                voiceName.TryApply(appliedVoice);
            if (updates.TryGetValue(Eva.Backend.Services.Voice.VoiceLanguageSetting.SettingsKey, out var applied))
                voiceLanguage.TryApply(applied);
            events.Publish(ServerEvent.StateChanged(new { settings = merged }));
            return Results.Json(merged);
        });

        // -- chat: SSE streaming turn (§5.5 tab 3) ------------------------------------
        api.MapPost("/chat/stream", async (
            HttpContext context,
            [FromBody] ChatRequestDto dto,
            ChatService chat,
            Eva.Web.Services.ChatWebSearchAccess searchAccess,
            ConversationStore conversations,
            RamAttachmentStore captures,
            Eva.Backend.Services.Attachments.AttachmentStore attachmentList,
            CancellationToken ct) =>
        {
            if (dto.WebSearch && !searchAccess.Allows(context.Request.Headers[Eva.Web.Services.ChatWebSearchAccess.Header].ToString()))
                return Results.Json(new { error = "Web search requires authorization from the Eva Chat UI." },
                    statusCode: StatusCodes.Status403Forbidden);
            if (dto.WebFetchUrl is not null && !searchAccess.Allows(context.Request.Headers[Eva.Web.Services.ChatWebSearchAccess.Header].ToString()))
                return Results.Json(new { error = "Web fetch requires authorization from the Eva Chat UI." },
                    statusCode: StatusCodes.Status403Forbidden);

            if (string.IsNullOrWhiteSpace(dto.Text))
                return Results.BadRequest(new { error = "text is required" });

            // Preflight — clean REST errors BEFORE the SSE stream starts.
            if (dto.WebFetchUrl is not null && chat.ValidateWebFetch(dto.WebFetchUrl, dto.WebSearch, dto.Text, dto.DraftWiki,
                    dto.Attachments is { Count: > 0 } || dto.AttachmentIds is { Count: > 0 }) is { } fetchError)
                return Results.BadRequest(new { error = fetchError });
            if (dto.ConversationId is not null && await conversations.GetAsync(dto.ConversationId, ct) is null)
                return Results.NotFound(new { error = $"conversation '{dto.ConversationId}' not found" });
            if (dto.WebSearch && await chat.ValidateWebSearchAsync(dto.Text, dto.DraftWiki,
                    dto.Attachments is { Count: > 0 } || dto.AttachmentIds is { Count: > 0 }, ct) is { } searchError)
                return Results.BadRequest(new { error = searchError });

            var attachments = new List<ChatAttachment>();
            var screenshotIds = new HashSet<string>(StringComparer.Ordinal);
            IResult Expired() => Results.Json(new { error = "the screenshot expired — capture it again" },
                statusCode: StatusCodes.Status410Gone);
            foreach (var a in dto.Attachments ?? [])
            {
                byte[]? imageBytes = null;
                if (a.AttachmentId is { Length: > 0 } attachmentId)
                {
                    // Backend-held screenshot (§5.2): consumed only once the whole turn is valid.
                    if (!captures.TryPeek(attachmentId, out var shot))
                        return Expired();
                    screenshotIds.Add(attachmentId);
                    attachments.Add(new ChatAttachment("image", null, shot.PngBytes, "image/png"));
                    continue;
                }
                if (a.ImageBase64 is { Length: > 0 } b64)
                {
                    try
                    {
                        imageBytes = Convert.FromBase64String(b64);
                    }
                    catch (FormatException)
                    {
                        return Results.BadRequest(new { error = $"attachment '{a.Kind}': image data is not valid base64" });
                    }
                    if (imageBytes.Length > MaxImageAttachmentBytes)
                        return Results.Json(new { error =
                                $"attachment image exceeds the {MaxImageAttachmentBytes / (1024 * 1024)} MB limit" },
                            statusCode: StatusCodes.Status413PayloadTooLarge);
                }
                attachments.Add(new ChatAttachment(a.Kind, a.Text, imageBytes, a.MimeType));
            }

            foreach (var screenshotId in screenshotIds)
            {
                if (!captures.TryTake(screenshotId, out _))
                    return Expired(); // a concurrent turn or the sweep got there first
            }

            // Wave 4-prep (§5.2): attachment-list ids (GET /api/attachments) ride
            // ALONGSIDE the classic attachment flow above — additive, the Phase-8
            // screenshot/base64 path is untouched. Every id resolves BEFORE the SSE
            // stream starts (clean REST errors), then is consumed.
            var consumedAttachmentIds = new List<string>();
            foreach (var attachmentId in dto.AttachmentIds ?? [])
            {
                if (!AttachmentResolution.TryResolve(
                        attachmentList, attachmentId, out var resolved, out var resolveError))
                    return Results.BadRequest(new { error = resolveError });

                attachments.Add(new ChatAttachment(
                    resolved.Kind, resolved.Text, resolved.ImageBytes, resolved.MimeType));
                consumedAttachmentIds.Add(attachmentId);
            }

            // §5.2 post-send drop — DECISION (Wave 4-prep): DROP-ON-ATTEMPT. The ids
            // are consumed once the whole request is valid (before the stream starts),
            // the SAME semantics as the Phase-8 screenshot TryTake above. A
            // failed/cancelled turn drops them too: holding RAM bytes for turns that
            // never answered would grow the list indefinitely (§6.1 anti-goal), and
            // the user re-captures/re-attaches on a retry. The turn's user message
            // (incl. attachment metadata) is already durable at this point.
            foreach (var consumedId in consumedAttachmentIds)
                attachmentList.Remove(consumedId);

            return await StreamChatAsync(context, new ChatTurn(
                dto.Text, dto.ConversationId, dto.DraftWiki, attachments, dto.Title, dto.WebSearch, dto.WebFetchUrl), chat, ct);
        });

        api.MapGet("/conversations", async (ConversationStore conversations, CancellationToken ct) =>
            Results.Json((await conversations.ListAsync(ct)).Select(ToDto).ToList()));

        api.MapGet("/conversations/{id}", async (
            string id,
            ConversationStore conversations,
            CancellationToken ct) =>
        {
            var conversation = await conversations.GetAsync(id, ct);
            if (conversation is null)
                return Results.NotFound(new { error = $"conversation '{id}' not found" });

            var messages = await conversations.GetMessagesAsync(id, ct);
            return Results.Json(new ConversationDetailDto(
                ToDto(conversation),
                messages.Select(m => new ChatMessageDto(
                    m.Id, m.ConversationId, m.Role, m.Content, m.CreatedAt, m.AttachmentJson)).ToList()));
        });

        // Full-text search over message content (messages_fts, §6.7) — §5.5 tab 3 sidebar.
        api.MapGet("/search/messages", async (
            string? q,
            int? limit,
            ConversationStore conversations,
            CancellationToken ct) =>
        {
            var query = SanitizeFtsQuery(q);
            if (query is null)
                return Results.Json(new List<MessageSearchDto>());

            var rows = await conversations.SearchMessagesWithTitlesAsync(query, Math.Clamp(limit ?? 50, 1, 200), ct);
            var results = new List<MessageSearchDto>(rows.Count);
            foreach (var row in rows)
            {
                // Title comes from the search JOIN itself — no per-hit conversation lookup.
                results.Add(new MessageSearchDto(
                    row.Id, row.ConversationId, row.Role, row.Content, row.CreatedAt, row.ConversationTitle));
            }
            return Results.Json(results);
        });

        // -- SSE stream: heartbeats + state-changed events (Phase 1 scope) ----------
        api.MapGet("/events", async (HttpContext context, EvaEventHub hub, CancellationToken ct) =>
        {
            context.Response.Headers.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
            context.Response.Headers.Connection = "keep-alive";

            var channel = hub.Subscribe();
            context.RequestAborted.Register(() => hub.Unsubscribe(channel));

            // QA-MAJOR-2: link the hub's shutdown token — on ApplicationStopping the
            // hub completes/cancels every subscription so this loop (and therefore
            // Kestrel's graceful drain) ends immediately instead of holding the
            // host for the full ShutdownTimeout and orphaning the sidecar.
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, hub.ShutdownToken);
            var streamCt = linked.Token;

            // Initial frame so clients (and the qa harness) see the stream is live
            // without waiting for the first heartbeat.
            await WriteSseAsync(context.Response,
                new ServerEvent("connected", new { }, DateTimeOffset.UtcNow), streamCt);

            // Event-driven delivery: heartbeats are INJECTED into this connection's
            // channel every 15 s and the loop below simply drains it. Publish() wakes
            // the reader immediately (TryWrite), so events like worklog-updated /
            // recording-state are no longer delayed until the next heartbeat tick
            // (was: up to 15 s latency). One writer loop = frames stay ordered.
            using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(streamCt);
            var injector = Task.Run(async () =>
            {
                try
                {
                    using var heartbeat = new PeriodicTimer(TimeSpan.FromSeconds(15));
                    while (await heartbeat.WaitForNextTickAsync(heartbeatCts.Token))
                        channel.Writer.TryWrite(EvaEventHub.HeartbeatFrame());
                }
                catch (OperationCanceledException)
                {
                    // stream shutdown — injector stops with it
                }
            }, CancellationToken.None);

            try
            {
                // WaitToReadAsync returns false when the hub completes the channel
                // (ApplicationStopping) — the loop ends and the finally block runs.
                while (await channel.Reader.WaitToReadAsync(streamCt))
                {
                    while (channel.Reader.TryRead(out var message))
                        await WriteRawAsync(context.Response, message, streamCt);
                }
            }
            catch (OperationCanceledException)
            {
                // client disconnect or app shutdown — normal
            }
            finally
            {
                heartbeatCts.Cancel();
                hub.Unsubscribe(channel);
                try { await injector; } catch (OperationCanceledException) { }
            }
        });

        // Voice: Talk flow, Read-aloud, sidecar state (§5.2/§5.3/§6.5).
        api.MapVoiceEndpoints();

        // Worklog: Work Log tab APIs, export, sync (§5.5 tab 2/§6.1). Wave 2b: the
        // recording-toggle route is retired — the pipeline is interim always-on.
        api.MapWorklogEndpoints();

        // Todos: quick-add, filters, FTS search, edit, delete + todo-updated SSE (§5.5 tab 1/§6.7/§6.8).
        api.MapTodoEndpoints();

        // Wiki: accepted entries, inbox review gate (approve/discard), FTS search +
        // chat-context toggle + wiki-updated SSE (§5.5 tab 4/§6.7/§6.8, Phase 6).
        api.MapWikiEndpoints();

        // Audio→TODO: voice-proposal lifecycle, transcript search (§5.4). Wave 2b:
        // DORMANT — the listen toggle route is retired, nothing arms the service.
        api.MapVoiceTodoEndpoints();

        // Actions: proposal attach + the single execution path ("Do it" / chat confirm) (§6.8).
        api.MapActionEndpoints();

        // Requests: pipeline state machine — list/detail, manual intake, ReviewApp
        // transitions (approve subset / reject / refine) + the requests:e2e seam (§6.10,
        // Phase 10B). The legacy proposal stores stay untouched until the 10D switch-over.
        api.MapRequestEndpoints();

        // Skills: machine-readable skill definitions for the ReviewApp's action
        // dropdown + typed fields (Wave 12, SPECS §6.10) — read-only discovery surface.
        api.MapSkillEndpoints();

        return app;
    }

    /// <summary>
    /// State snapshot for the thin clients. Counters are READ ONLY from the cache
    /// (§5.6) — CounterRefreshService (BackgroundService) refreshes them on its
    /// schedule; this endpoint never writes counter rows.
    /// </summary>
    public static async Task<StateSnapshotDto> BuildStateAsync(
        CountersRepository counterCache,
        IWorklogEnvironment worklogEnvironment,
        AudioTodoService audioTodo,
        CancellationToken ct)
    {
        var cached = await counterCache.GetAllAsync(ct);
        var counterDtos = CounterLabels.Select(label =>
        {
            if (cached.TryGetValue(label.Id, out var entry))
                return new CounterDto(label.Id, label.Label, entry.Value, entry.Stale, entry.FetchedAt);
            // Nothing cached yet (first moments after startup) — stale placeholder.
            return new CounterDto(label.Id, label.Label, null, true, DateTimeOffset.MinValue);
        }).ToList();

        return new StateSnapshotDto(
            Version,
            DateTimeOffset.UtcNow,
            counterDtos,
            // Wave 2b: the template system is REMOVED (§5.3 retired) — always empty,
            // residual shape for client deserialization until the UI follow-up round.
            [],
            // Wave 2b: the Phase-4/5 recording toggles are RETIRED (worklog pipeline
            // interim always-on, §5.4) — both flags are honestly always false.
            new RecordingStatusDto(false, false),
            // §6.2 degraded-state visibility: the UI renders WHY stage 1 is skipped.
            new WorklogEnvironmentDto(
                worklogEnvironment.CaptureAvailable,
                worklogEnvironment.Reason,
                worklogEnvironment.SessionType),
            // §5.4 Audio→TODO: DORMANT since Wave 2b (toggle retired) — the service
            // stays registered but nothing arms it, so Enabled is always false here.
            new AudioTodoDto(
                audioTodo.Enabled,
                audioTodo.Capturing,
                audioTodo.LastChunkAt,
                audioTodo.SttAvailable,
                audioTodo.Language,
                audioTodo.Snapshot().IncludeSystemAudio,
                audioTodo.SystemAudioAvailable,
                audioTodo.Snapshot().CaptureError,
                audioTodo.Snapshot().SystemAudioError));
    }

    private static ConversationDto ToDto(ConversationRecord c) =>
        new(c.Id, c.Provider, c.ExternalConversationId, c.Title, c.CreatedAt);

    /// <summary>
    /// Streams one chat turn as SSE frames. Lifecycle mirrors /api/events: headers set,
    /// RequestAborted cancels the turn (ChatService then persists nothing), and the
    /// response simply ends — no background subscription exists to clean up here.
    /// </summary>
    internal static async Task<IResult> StreamChatAsync(
        HttpContext context, ChatTurn turn, ChatService chat, CancellationToken ct,
        Func<CancellationToken, CancellationTokenSource>? startFetchDeadline = null)
    {
        context.Response.Headers.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers.Connection = "keep-alive";

        // The provider's own iterator deadline cannot interrupt a caller blocked writing SSE.
        // Abort the transport at the fetch deadline even if SDK cleanup is still in progress.
        using var fetchDeadline = turn.WebFetchUrl is null ? null :
            startFetchDeadline?.Invoke(ct) ?? ChatWebSearch.StartDeadline(ct);
        using var abortOnDeadline = fetchDeadline?.Token.Register(() =>
        {
            if (!ct.IsCancellationRequested)
                context.Abort();
        });
        var turnToken = fetchDeadline?.Token ?? ct;
        try
        {
            await foreach (var evt in chat.StreamTurnAsync(turn, turnToken))
            {
                turnToken.ThrowIfCancellationRequested();
                var frame = new ServerEvent($"chat-{evt.Kind}", new
                {
                    conversationId = evt.ConversationId,
                    messageId = evt.MessageId,
                    text = evt.Text,
                    error = evt.Error,
                    source = evt.Source,
                }, DateTimeOffset.UtcNow);
                await WriteSseAsync(context.Response, frame, turnToken);
            }
        }
        catch (OperationCanceledException) when (turnToken.IsCancellationRequested || (!turn.WebSearch && turn.WebFetchUrl is null))
        {
            // Client disconnect or fetch deadline; a blocked stream cannot reliably send an error frame.
        }
        catch (IOException) when (fetchDeadline?.IsCancellationRequested == true)
        {
            // The deadline callback aborted the transport during a write.
        }
        catch (OperationCanceledException)
        {
            try
            {
                await WriteSseAsync(context.Response, new ServerEvent("chat-error", new
                {
                    error = turn.WebSearch ? "The web-search chat turn was cancelled before it completed." :
                        "The web-fetch chat turn was cancelled before it completed.",
                }, DateTimeOffset.UtcNow), turnToken);
            }
            catch (Exception e) when (fetchDeadline?.IsCancellationRequested == true && e is OperationCanceledException or IOException)
            {
                // The fetch deadline also covers the best-effort error frame.
            }
        }

        return Results.Empty;
    }

    /// <summary>
    /// Makes free-form user input safe for FTS5 MATCH: keeps word characters only and
    /// joins them (FTS5's default AND semantics). Words that collide with FTS5 operator
    /// keywords (AND/OR/NOT/NEAR) are quoted as phrases — bare, they would form a
    /// syntax error in sequence (MATCH 'AND NEAR' → "syntax error near AND"; quoted
    /// '"AND" "NEAR"' is safe and still matches the literal words). Null when nothing
    /// usable remains — callers then answer with an empty result set instead of a
    /// syntax error.
    /// </summary>
    public static string? SanitizeFtsQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return null;

        var words = new List<string>();
        var current = new System.Text.StringBuilder();
        foreach (var ch in query)
        {
            if (char.IsLetterOrDigit(ch) || ch == '_')
                current.Append(ch);
            else if (current.Length > 0)
            {
                words.Add(current.ToString());
                current.Clear();
            }
        }
        if (current.Length > 0)
            words.Add(current.ToString());

        return words.Count == 0
            ? null
            : string.Join(' ', words.Select(w => FtsKeywords.Contains(w) ? $"\"{w}\"" : w));
    }

    private static readonly HashSet<string> FtsKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "AND", "OR", "NOT", "NEAR",
    };

    private static readonly JsonSerializerOptions SseJson = new(JsonSerializerDefaults.Web);

    private static async Task WriteSseAsync(HttpResponse response, ServerEvent evt, CancellationToken ct)
    {
        // camelCase — consistent with every other JSON this API emits (ASP.NET defaults).
        var json = JsonSerializer.Serialize(evt, SseJson);
        await WriteRawAsync(response, json, ct);
    }

    private static async Task WriteRawAsync(HttpResponse response, string json, CancellationToken ct)
    {
        // SSE wire format: one `data:` frame per event, blank line terminates the frame.
        await response.WriteAsync($"data: {json}\n\n", ct);
        await response.Body.FlushAsync(ct);
    }
}
