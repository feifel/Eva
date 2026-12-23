using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Eva.Web.Services;

/// <summary>
/// Thin-client REST/SSE access to the backend API (§3 "server renders, shell displays").
/// The Blazor view owns NO business state — everything it renders comes from here, the
/// same contract the Avalonia widget consumes.
///
/// The base address is the page's OWN origin (NavigationManager.BaseUri): the maximized
/// view is served by the backend itself, so REST/SSE calls are always same-origin and
/// pass the §9 LocalOriginMiddleware guard without any CORS setup. One instance per
/// Blazor circuit component; dispose it with the component.
/// </summary>
public sealed class EvaApiClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _rest;
    private readonly HttpClient _stream;

    public EvaApiClient(Uri baseAddress)
    {
        _rest = new HttpClient { BaseAddress = baseAddress, Timeout = TimeSpan.FromSeconds(15) };
        // Chat turns can run long (real providers); the event stream lives for the whole
        // circuit — both rely on their CancellationToken, not on HttpClient.Timeout.
        _stream = new HttpClient { BaseAddress = baseAddress, Timeout = Timeout.InfiniteTimeSpan };
    }

    // -- LLM provider / GitHub sign-in (§6.3) ----------------------------------------------

    public Task<LlmStatusDto?> GetLlmStatusAsync(CancellationToken ct = default) =>
        _rest.GetFromJsonAsync<LlmStatusDto>("/api/llm/status", Json, ct);

    /// <summary>Starts the device flow; false when the backend refused (status carries why).</summary>
    public async Task<bool> GitHubSignInAsync(CancellationToken ct = default)
    {
        using var response = await _rest.PostAsync("/api/llm/github/signin", null, ct);
        return response.IsSuccessStatusCode;
    }

    public async Task<M365StatusDto?> GetM365StatusAsync(CancellationToken ct = default) =>
        await _rest.GetFromJsonAsync<M365StatusDto>("/api/m365/status", ct);

    public async Task<bool> M365ActionAsync(string action, CancellationToken ct = default) =>
        (await _rest.PostAsync("/api/m365/" + action, null, ct)).IsSuccessStatusCode;

    public async Task GitHubSignOutAsync(CancellationToken ct = default)
    {
        using var response = await _rest.PostAsync("/api/llm/github/signout", null, ct);
        response.EnsureSuccessStatusCode();
    }

    // -- Conversations (§5.5 tab 3) ----------------------------------------------------

    /// <summary>GET /api/conversations — newest first.</summary>
    public async Task<IReadOnlyList<ConversationDto>> GetConversationsAsync(CancellationToken ct = default)
    {
        var result = await _rest.GetFromJsonAsync<List<ConversationDto>>("/api/conversations", Json, ct);
        return result ?? [];
    }

    /// <summary>GET /api/conversations/{id} — null when the conversation is unknown (404).</summary>
    public async Task<ConversationDetailDto?> GetConversationAsync(string id, CancellationToken ct = default)
    {
        using var response = await _rest.GetAsync($"/api/conversations/{Uri.EscapeDataString(id)}", ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ConversationDetailDto>(Json, ct);
    }

    /// <summary>GET /api/search/messages?q=… — FTS5 full-text search over all messages.</summary>
    public async Task<IReadOnlyList<MessageSearchDto>> SearchMessagesAsync(
        string query,
        int limit = 50,
        CancellationToken ct = default)
    {
        var url = $"/api/search/messages?q={Uri.EscapeDataString(query)}&limit={limit}";
        var result = await _rest.GetFromJsonAsync<List<MessageSearchDto>>(url, Json, ct);
        return result ?? [];
    }

    // -- Templates (§5.3 CRUD + placeholder preview) ------------------------------------

    /// <summary>GET /api/templates — all templates in sort order.</summary>
    public async Task<IReadOnlyList<TemplateDto>> GetTemplatesAsync(CancellationToken ct = default)
    {
        var result = await _rest.GetFromJsonAsync<List<TemplateDto>>("/api/templates", Json, ct);
        return result ?? [];
    }

    /// <summary>POST /api/templates — null when rejected (400).</summary>
    public async Task<TemplateDto?> CreateTemplateAsync(TemplateUpsertDto dto, CancellationToken ct = default)
    {
        using var response = await _rest.PostAsync("/api/templates", JsonContent.Create(dto, options: Json), ct);
        if (!response.IsSuccessStatusCode)
            return null;

        return await response.Content.ReadFromJsonAsync<TemplateDto>(Json, ct);
    }

    /// <summary>PUT /api/templates/{id} — null when rejected (400/404).</summary>
    public async Task<TemplateDto?> UpdateTemplateAsync(string id, TemplateUpsertDto dto, CancellationToken ct = default)
    {
        using var response = await _rest.PutAsync($"/api/templates/{Uri.EscapeDataString(id)}", JsonContent.Create(dto, options: Json), ct);
        if (!response.IsSuccessStatusCode)
            return null;

        return await response.Content.ReadFromJsonAsync<TemplateDto>(Json, ct);
    }

    /// <summary>DELETE /api/templates/{id} — false when rejected (404).</summary>
    public async Task<bool> DeleteTemplateAsync(string id, CancellationToken ct = default)
    {
        using var response = await _rest.DeleteAsync($"/api/templates/{Uri.EscapeDataString(id)}", ct);
        return response.IsSuccessStatusCode;
    }

    /// <summary>
    /// POST /api/templates/{id}/render — placeholder preview. Rendering lives in the
    /// BACKEND (§5.3 decision); this client never re-implements substitution.
    /// </summary>
    public async Task<TemplateRenderResultDto?> RenderTemplateAsync(
        string id,
        TemplateRenderRequestDto request,
        CancellationToken ct = default)
    {
        using var response = await _rest.PostAsync(
            $"/api/templates/{Uri.EscapeDataString(id)}/render",
            JsonContent.Create(request, options: Json),
            ct);
        if (!response.IsSuccessStatusCode)
            return null;

        return await response.Content.ReadFromJsonAsync<TemplateRenderResultDto>(Json, ct);
    }

    // -- Worklog (§5.5 tab 2, Phase 4) ------------------------------------------------------

    /// <summary>GET /api/worklog — day-grouped entries + derived task spans for a range.</summary>
    public async Task<WorklogListDto> GetWorklogAsync(
        string? from,
        string? to,
        string? activity,
        string? project,
        CancellationToken ct = default)
    {
        var url = "/api/worklog?" + BuildQuery(
            ("from", from), ("to", to), ("activity", activity), ("project", project));
        var result = await _rest.GetFromJsonAsync<WorklogListDto>(url, Json, ct);
        return result ?? new WorklogListDto([], []);
    }

    /// <summary>GET /api/worklog/segments — the work/break timeline for a range.</summary>
    public async Task<IReadOnlyList<WorklogSegmentDto>> GetSegmentsAsync(
        string? from,
        string? to,
        CancellationToken ct = default)
    {
        var url = "/api/worklog/segments?" + BuildQuery(("from", from), ("to", to));
        var result = await _rest.GetFromJsonAsync<WorklogSegmentsDto>(url, Json, ct);
        return result?.Segments ?? [];
    }

    /// <summary>
    /// PATCH /api/worklog/{id} — user review/edit. Returns the updated entry, or the
    /// backend's error text (400 invalid activity / 404 unknown) for the detail panel.
    /// </summary>
    public async Task<(WorklogEntryDto? Entry, string? Error)> PatchEntryAsync(
        string id,
        WorklogEntryPatchDto patch,
        CancellationToken ct = default)
    {
        using var response = await _rest.PatchAsync(
            $"/api/worklog/{Uri.EscapeDataString(id)}", JsonContent.Create(patch, options: Json), ct);

        if (!response.IsSuccessStatusCode)
            return (null, await ReadErrorAsync(response, ct));

        var entry = await response.Content.ReadFromJsonAsync<WorklogEntryDto>(Json, ct);
        return (entry, null);
    }

    /// <summary>POST /api/worklog/sync — explicit batched vault commit (§6.7).</summary>
    public async Task<WorklogSyncDto?> SyncWorklogAsync(CancellationToken ct = default)
    {
        using var response = await _rest.PostAsync("/api/worklog/sync", content: null, ct);
        if (!response.IsSuccessStatusCode)
            return null;

        return await response.Content.ReadFromJsonAsync<WorklogSyncDto>(Json, ct);
    }

    // -- Todos / actions / voice proposals (§5.5 tab 1, Phase 5) -----------------------------

    /// <summary>GET /api/todos — filtered list, newest first. Empty filters are omitted
    /// (the backend treats them as absent; <see cref="BuildQuery"/> drops them too).</summary>
    public async Task<IReadOnlyList<TodoDto>> GetTodosAsync(
        string? status,
        string? source,
        string? project,
        string? q,
        CancellationToken ct = default)
    {
        var url = "/api/todos?" + BuildQuery(
            ("status", status), ("source", source), ("project", project), ("q", q));
        var result = await _rest.GetFromJsonAsync<List<TodoDto>>(url, Json, ct);
        return result ?? [];
    }

    /// <summary>POST /api/todos — quick-add. The 201 body already carries ≥1 AI-proposed
    /// action (§5.5); returns the backend's error text on 400/409.</summary>
    public async Task<(TodoDto? Todo, string? Error)> CreateTodoAsync(
        TodoCreateDto dto,
        CancellationToken ct = default)
    {
        using var response = await _rest.PostAsync(
            "/api/todos", JsonContent.Create(dto, options: Json), ct);

        if (!response.IsSuccessStatusCode)
            return (null, await ReadErrorAsync(response, ct));

        var todo = await response.Content.ReadFromJsonAsync<TodoDto>(Json, ct);
        return (todo, null);
    }

    /// <summary>PATCH /api/todos/{id} — user review/edit (null = keep, "" = clear).</summary>
    public async Task<(TodoDto? Todo, string? Error)> PatchTodoAsync(
        string id,
        TodoPatchDto patch,
        CancellationToken ct = default)
    {
        using var response = await _rest.PatchAsync(
            $"/api/todos/{Uri.EscapeDataString(id)}", JsonContent.Create(patch, options: Json), ct);

        if (!response.IsSuccessStatusCode)
            return (null, await ReadErrorAsync(response, ct));

        var todo = await response.Content.ReadFromJsonAsync<TodoDto>(Json, ct);
        return (todo, null);
    }

    /// <summary>DELETE /api/todos/{id} — false on 404; the error text rides the tuple.</summary>
    public async Task<(bool Deleted, string? Error)> DeleteTodoAsync(
        string id,
        CancellationToken ct = default)
    {
        using var response = await _rest.DeleteAsync(
            $"/api/todos/{Uri.EscapeDataString(id)}", ct);

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return (false, await ReadErrorAsync(response, ct));
        if (!response.IsSuccessStatusCode)
            return (false, await ReadErrorAsync(response, ct));

        return (true, null);
    }

    /// <summary>
    /// POST /api/actions/{actionId}/execute — the "Do it" path (§6.8). A 200 carries the
    /// outcome (success OR handler failure); 400/404/409 carry the error text.
    /// </summary>
    public async Task<(ActionExecutionDto? Result, string? Error)> ExecuteActionAsync(
        string actionId,
        CancellationToken ct = default)
    {
        using var response = await _rest.PostAsync(
            $"/api/actions/{Uri.EscapeDataString(actionId)}/execute", content: null, ct);

        if (!response.IsSuccessStatusCode)
            return (null, await ReadErrorAsync(response, ct));

        var result = await response.Content.ReadFromJsonAsync<ActionExecutionDto>(Json, ct);
        return (result, null);
    }

    /// <summary>GET /api/voice/proposals?status= — voice todo proposals (§5.4).</summary>
    public async Task<IReadOnlyList<VoiceProposalDto>> GetVoiceProposalsAsync(
        string? status,
        CancellationToken ct = default)
    {
        var url = "/api/voice/proposals?" + BuildQuery(("status", status));
        var result = await _rest.GetFromJsonAsync<List<VoiceProposalDto>>(url, Json, ct);
        return result ?? [];
    }

    /// <summary>POST /api/voice/proposals/{id}/accept — creates the real todo
    /// (source=voice) + its proposals; 409 when the proposal is no longer pending.</summary>
    public async Task<(VoiceProposalAcceptResultDto? Result, string? Error)> AcceptVoiceProposalAsync(
        string id,
        CancellationToken ct = default)
    {
        using var response = await _rest.PostAsync(
            $"/api/voice/proposals/{Uri.EscapeDataString(id)}/accept", content: null, ct);

        if (!response.IsSuccessStatusCode)
            return (null, await ReadErrorAsync(response, ct));

        var result = await response.Content.ReadFromJsonAsync<VoiceProposalAcceptResultDto>(Json, ct);
        return (result, null);
    }

    /// <summary>POST /api/voice/proposals/{id}/reject — drops a pending proposal.</summary>
    public async Task<(VoiceProposalDto? Proposal, string? Error)> RejectVoiceProposalAsync(
        string id,
        CancellationToken ct = default)
    {
        using var response = await _rest.PostAsync(
            $"/api/voice/proposals/{Uri.EscapeDataString(id)}/reject", content: null, ct);

        if (!response.IsSuccessStatusCode)
            return (null, await ReadErrorAsync(response, ct));

        var proposal = await response.Content.ReadFromJsonAsync<VoiceProposalDto>(Json, ct);
        return (proposal, null);
    }

    /// <summary>PATCH /api/voice/proposals/{id} — edit a pending proposal (null keep / "" clear).</summary>
    public async Task<(VoiceProposalDto? Proposal, string? Error)> EditVoiceProposalAsync(
        string id,
        VoiceProposalEditDto patch,
        CancellationToken ct = default)
    {
        using var response = await _rest.PatchAsync(
            $"/api/voice/proposals/{Uri.EscapeDataString(id)}", JsonContent.Create(patch, options: Json), ct);

        if (!response.IsSuccessStatusCode)
            return (null, await ReadErrorAsync(response, ct));

        var proposal = await response.Content.ReadFromJsonAsync<VoiceProposalDto>(Json, ct);
        return (proposal, null);
    }

    // -- Wiki (§5.5 tab 4, Phase 6) ------------------------------------------------------

    /// <summary>GET /api/wiki — accepted entries, filtered (empty filters omitted).
    /// <paramref name="sort"/>: updated | created | title (backend 400s on anything
    /// else — the panel only ever sends the three constants).</summary>
    public async Task<IReadOnlyList<WikiEntryDto>> GetWikiEntriesAsync(
        string? tag,
        string? sort,
        CancellationToken ct = default)
    {
        var url = "/api/wiki?" + BuildQuery(("tag", tag), ("sort", sort));
        var result = await _rest.GetFromJsonAsync<List<WikiEntryDto>>(url, Json, ct);
        return result ?? [];
    }

    /// <summary>GET /api/wiki/{id} — one entry (used to open a search hit's detail —
    /// search hits carry no body/hash); null when unknown (404).</summary>
    public async Task<WikiEntryDto?> GetWikiEntryAsync(string id, CancellationToken ct = default)
    {
        using var response = await _rest.GetAsync($"/api/wiki/{Uri.EscapeDataString(id)}", ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<WikiEntryDto>(Json, ct);
    }

    /// <summary>POST /api/wiki — manual create (directly accepted, §5.5). Returns the
    /// 201 entry, or the backend's error text on 400/409.</summary>
    public async Task<(WikiEntryDto? Entry, string? Error)> CreateWikiEntryAsync(
        WikiCreateDto dto,
        CancellationToken ct = default)
    {
        using var response = await _rest.PostAsync(
            "/api/wiki", JsonContent.Create(dto, options: Json), ct);

        if (!response.IsSuccessStatusCode)
            return (null, await ReadErrorAsync(response, ct));

        var entry = await response.Content.ReadFromJsonAsync<WikiEntryDto>(Json, ct);
        return (entry, null);
    }

    /// <summary>
    /// PATCH /api/wiki/{id} — user review/edit with the optional <c>expectedHash</c>
    /// token. <paramref name="Conflict"/> is true on 409 (stale token — the panel
    /// reloads the entry and retries once with a visible hint, per the tab-4 spec).
    /// </summary>
    public async Task<(WikiEntryDto? Entry, string? Error, bool Conflict)> PatchWikiEntryAsync(
        string id,
        WikiPatchDto patch,
        CancellationToken ct = default)
    {
        using var response = await _rest.PatchAsync(
            $"/api/wiki/{Uri.EscapeDataString(id)}", JsonContent.Create(patch, options: Json), ct);

        if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
            return (null, await ReadErrorAsync(response, ct), true);
        if (!response.IsSuccessStatusCode)
            return (null, await ReadErrorAsync(response, ct), false);

        var entry = await response.Content.ReadFromJsonAsync<WikiEntryDto>(Json, ct);
        return (entry, null, false);
    }

    /// <summary>DELETE /api/wiki/{id} — false on 404; the error text rides the tuple.</summary>
    public async Task<(bool Deleted, string? Error)> DeleteWikiEntryAsync(
        string id,
        CancellationToken ct = default)
    {
        using var response = await _rest.DeleteAsync(
            $"/api/wiki/{Uri.EscapeDataString(id)}", ct);

        if (!response.IsSuccessStatusCode)
            return (false, await ReadErrorAsync(response, ct));

        return (true, null);
    }

    /// <summary>POST /api/wiki/{id}/context — the §5.5 grounding toggle. The client
    /// always sends the explicit target state (the body-less backend toggle is never
    /// relied on — the UI knows the current state).</summary>
    public async Task<(WikiEntryDto? Entry, string? Error)> SetWikiContextAsync(
        string id,
        bool context,
        CancellationToken ct = default)
    {
        using var response = await _rest.PostAsync(
            $"/api/wiki/{Uri.EscapeDataString(id)}/context",
            JsonContent.Create(new WikiContextSetDto(context), options: Json),
            ct);

        if (!response.IsSuccessStatusCode)
            return (null, await ReadErrorAsync(response, ct));

        var entry = await response.Content.ReadFromJsonAsync<WikiEntryDto>(Json, ct);
        return (entry, null);
    }

    /// <summary>GET /api/wiki/search — full-text (+embedding, Unit 2) search over the
    /// ACCEPTED entries only. The mode ("fts" | "hybrid") rides the response; scores
    /// are mode-dependent and never rendered.</summary>
    public async Task<WikiSearchResponseDto> SearchWikiAsync(
        string query,
        int limit = 20,
        CancellationToken ct = default)
    {
        var url = $"/api/wiki/search?q={Uri.EscapeDataString(query)}&limit={limit}";
        var result = await _rest.GetFromJsonAsync<WikiSearchResponseDto>(url, Json, ct);
        return result ?? new WikiSearchResponseDto([], "fts");
    }

    /// <summary>GET /api/wiki/inbox — pending proposals (list shape, no bodies).</summary>
    public async Task<IReadOnlyList<WikiInboxItemDto>> GetWikiInboxAsync(CancellationToken ct = default)
    {
        var result = await _rest.GetFromJsonAsync<List<WikiInboxItemDto>>("/api/wiki/inbox", Json, ct);
        return result ?? [];
    }

    /// <summary>GET /api/wiki/inbox/{id} — the proposal WITH its Markdown body (the
    /// edit-&-approve editor prefills from here); null when unknown (404).</summary>
    public async Task<WikiInboxDetailDto?> GetWikiInboxDetailAsync(string id, CancellationToken ct = default)
    {
        using var response = await _rest.GetAsync($"/api/wiki/inbox/{Uri.EscapeDataString(id)}", ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<WikiInboxDetailDto>(Json, ct);
    }

    /// <summary>POST /api/wiki/inbox/{id}/approve — moves the proposal into the
    /// accepted wiki (200 entry body); <paramref name="overrides"/> carry the
    /// edit-&-approve values (nulls keep the proposal's).</summary>
    public async Task<(WikiEntryDto? Entry, string? Error)> ApproveWikiInboxAsync(
        string id,
        WikiApproveDto? overrides,
        CancellationToken ct = default)
    {
        using var response = await _rest.PostAsync(
            $"/api/wiki/inbox/{Uri.EscapeDataString(id)}/approve",
            JsonContent.Create(overrides ?? new WikiApproveDto(), options: Json),
            ct);

        if (!response.IsSuccessStatusCode)
            return (null, await ReadErrorAsync(response, ct));

        var entry = await response.Content.ReadFromJsonAsync<WikiEntryDto>(Json, ct);
        return (entry, null);
    }

    /// <summary>POST /api/wiki/inbox/{id}/discard — drops a pending proposal (204).</summary>
    public async Task<(bool Discarded, string? Error)> DiscardWikiInboxAsync(
        string id,
        CancellationToken ct = default)
    {
        using var response = await _rest.PostAsync(
            $"/api/wiki/inbox/{Uri.EscapeDataString(id)}/discard", content: null, ct);

        if (!response.IsSuccessStatusCode)
            return (false, await ReadErrorAsync(response, ct));

        return (true, null);
    }

    /// <summary>
    /// GET /api/state — minimal projection (recording chip + §6.2 degraded-state block);
    /// null when unreachable (the banner/chip simply keep their last known values).
    /// </summary>
    /// <summary>§5.4 "Include system audio". False when the backend refused or is unreachable.</summary>
    public async Task<bool> SetSystemAudioAsync(bool include, CancellationToken ct = default)
    {
        try
        {
            using var response = await _rest.PostAsJsonAsync("/api/voice/system-audio", new { enabled = include }, Json, ct);
            return response.IsSuccessStatusCode;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async Task<WebStateDto?> GetStateAsync(CancellationToken ct = default)
    {
        try
        {
            return await _rest.GetFromJsonAsync<WebStateDto>("/api/state", Json, ct);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Builds a query string omitting empty values — an unset filter must never be sent
    /// as `to=`/`activity=` (QA phase4 MAJOR: empty params 400'd the Work Log tab).
    /// The backend also treats empty/whitespace as absent, so this is defense in depth.
    /// </summary>
    private static string BuildQuery(params (string Key, string? Value)[] parameters)
    {
        var parts = new List<string>(parameters.Length);
        foreach (var (key, value) in parameters)
        {
            if (!string.IsNullOrWhiteSpace(value))
                parts.Add($"{Uri.EscapeDataString(key)}={Uri.EscapeDataString(value)}");
        }
        return string.Join("&", parts);
    }

    /// <summary>Reads the backend's <c>{"error": "…"}</c> body; falls back to the status line.</summary>
    private static async Task<string> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var json = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.String)
            {
                return error.GetString()!;
            }
        }
        catch (Exception)
        {
            // no body / not JSON — fall through to the status line
        }

        return $"HTTP {(int)response.StatusCode}: {response.ReasonPhrase}";
    }

    // -- Chat streaming (SSE) ------------------------------------------------------------

    /// <summary>
    /// POST /api/chat/stream — one turn as SSE frames:
    /// chat-conversation (always first) → chat-token* → chat-done | chat-error.
    /// Cancelling <paramref name="ct"/> ends the connection; the backend then persists
    /// nothing for the incomplete turn.
    /// </summary>
    public async IAsyncEnumerable<ServerFrame> StreamChatAsync(
        ChatRequestDto request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/chat/stream")
        {
            Content = JsonContent.Create(request, options: Json),
        };
        using var response = await _stream.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureStreamSuccessAsync(response, ct);

        await foreach (var frame in ReadFramesAsync(response.Content, ct))
            yield return frame;
    }

    /// <summary>
    /// Pre-stream error gate: the backend answers malformed requests with clean REST
    /// errors BEFORE the SSE stream starts (400 bad base64/empty text, 404 unknown
    /// conversation/template, 413 image > 10 MB — Phase 2 contract), each carrying the
    /// reason as <c>{"error": "…"}</c>. Surface that text so the chat error banner shows
    /// something actionable instead of a bare status line.
    /// </summary>
    private static async Task EnsureStreamSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;

        string? detail = null;
        try
        {
            var json = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.String)
            {
                detail = error.GetString();
            }
        }
        catch (Exception)
        {
            // no body / not JSON — fall back to the status line
        }

        throw new HttpRequestException(
            string.IsNullOrWhiteSpace(detail)
                ? $"HTTP {(int)response.StatusCode}: {response.ReasonPhrase}"
                : detail);
    }

    /// <summary>
    /// GET /api/events — the shared SSE event stream (connected / heartbeat /
    /// state-changed / conversation-updated). Runs until <paramref name="ct"/> fires.
    /// </summary>
    public async IAsyncEnumerable<ServerFrame> OpenEventStreamAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var response = await _stream.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        await foreach (var frame in ReadFramesAsync(response.Content, ct))
            yield return frame;
    }

    private static async IAsyncEnumerable<ServerFrame> ReadFramesAsync(
        HttpContent content,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var json in SseReader.ReadFramesAsync(content, ct))
        {
            ServerFrame? frame;
            try
            {
                frame = JsonSerializer.Deserialize<ServerFrame>(json, Json);
            }
            catch (JsonException)
            {
                continue; // unparseable frame — skip, never tear down the stream
            }

            if (frame is not null && !string.IsNullOrEmpty(frame.Type))
                yield return frame;
        }
    }

    public void Dispose()
    {
        _rest.Dispose();
        _stream.Dispose();
    }
}
