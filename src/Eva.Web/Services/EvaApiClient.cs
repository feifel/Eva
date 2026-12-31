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
        _stream = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = baseAddress,
            Timeout = Timeout.InfiniteTimeSpan,
        };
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

    // -- Worklog (§5.5 tab 2, Phase 4; Wave 3a kinds/manual entry) ---------------------------

    /// <summary>GET /api/worklog — day-grouped entries + derived task spans for a range.
    /// <paramref name="kind"/> is the §6.1 entry-kind facet (Wave 3a); null/empty =
    /// unfiltered (the backend treats an empty param as absent too).</summary>
    public async Task<WorklogListDto> GetWorklogAsync(
        string? from,
        string? to,
        string? activity,
        string? project,
        string? kind = null,
        CancellationToken ct = default)
    {
        var url = "/api/worklog?" + BuildQuery(
            ("from", from), ("to", to), ("activity", activity), ("project", project),
            ("kind", kind));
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

    /// <summary>POST /api/worklog — manual entry (§6.1 "Add to worklog", Wave 3a):
    /// kind <c>manual</c>, text required, optional Jira ticket. Returns the created
    /// entry, or the backend's error text (400 missing/oversized text / bad ticket).
    /// The SSE <c>worklog-updated</c>("created") echo arrives for every open tab.</summary>
    public async Task<(WorklogEntryDto? Entry, string? Error)> AddWorklogEntryAsync(
        WorklogEntryCreateDto dto,
        CancellationToken ct = default)
    {
        using var response = await _rest.PostAsync(
            "/api/worklog", JsonContent.Create(dto, options: Json), ct);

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

    /// <summary>POST /api/todos — quick-add. The 201 body carries ≥1 AI-proposed
    /// action whenever the endpoint's best-effort proposal leg succeeded (§5.5);
    /// otherwise it carries none and the SSE echo reconciles — never treat the body
    /// as a guarantee. Returns the backend's error text on 400/409.</summary>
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

    /// <summary>POST /api/actions/{actionId}/execute?todoId=… — the Wave 5a §16
    /// DIRECT execution seam behind the ToDo surface's "Do it": the action flips
    /// proposed → executed/failed through the gated booking (outcome on
    /// action-NN.md + log.jsonl, ONE commit); the request's stage does NOT move —
    /// sibling proposals stay proposed. <paramref name="todoId"/> is the todo's
    /// REQUEST id (todo id = request id); the response carries the outcome text
    /// (or the error on 400/404/409).</summary>
    public async Task<(ActionExecutionResultDto? Result, string? Error)> ExecuteTodoActionAsync(
        string actionId,
        string todoId,
        CancellationToken ct = default)
    {
        using var response = await _rest.PostAsync(
            $"/api/actions/{Uri.EscapeDataString(actionId)}/execute?todoId={Uri.EscapeDataString(todoId)}",
            content: null, ct);

        if (!response.IsSuccessStatusCode)
            return (null, await ReadErrorAsync(response, ct));

        var result = await response.Content.ReadFromJsonAsync<ActionExecutionResultDto>(Json, ct);
        return (result, null);
    }

    // -- Request pipeline (§6.10 / SPECS2, Phase 10) ----------------------------------------
    //    The Requests tab (§5.5 Tab 1) consumes these. Every AI-proposed action is a
    //    pipeline action now (single contract, §3) — the legacy proposal stores are
    //    retired by the 10D-2a migration.

    /// <summary>GET /api/requests/counts — per-task-type BACKLOG counts (§5.6):
    /// { "&lt;TaskType&gt;": &lt;01-Requests pointer count&gt; }. The Requests tab's
    /// subtab labels render these NN numbers; event-driven refresh (request-updated
    /// SSE) + the initial load — no polling storm (§8).</summary>
    public async Task<IReadOnlyDictionary<string, int>> GetRequestCountsAsync(
        CancellationToken ct = default)
    {
        var result = await _rest.GetFromJsonAsync<Dictionary<string, int>>(
            "/api/requests/counts", Json, ct);
        return result is null
            ? new Dictionary<string, int>(StringComparer.Ordinal)
            : new Dictionary<string, int>(result, StringComparer.Ordinal);
    }

    /// <summary>GET /api/requests — list across task types (empty filters omitted;
    /// <see cref="BuildQuery"/> drops them, the backend treats them as absent too).
    /// <paramref name="statusFilter"/> is the wire status; <paramref name="sourceRef"/>
    /// addresses one source object's requests (e.g. a todo's TodoFollowUp request).</summary>
    public async Task<IReadOnlyList<RequestDto>> GetRequestsAsync(
        string? taskType,
        string? statusFilter,
        string? sourceRef,
        int limit = 200,
        CancellationToken ct = default)
    {
        var url = "/api/requests?" + BuildQuery(
            ("taskType", taskType), ("status", statusFilter), ("sourceRef", sourceRef)) +
            $"&limit={limit}";
        var result = await _rest.GetFromJsonAsync<List<RequestDto>>(url, Json, ct);
        return result ?? [];
    }

    /// <summary>GET /api/requests/{taskType}/{id} — the detail view (state + actions +
    /// log.jsonl trail); null when unknown (404). The route carries the task type:
    /// request ids are unique per task type per day (§6.10), not globally.</summary>
    public async Task<RequestDetailDto?> GetRequestAsync(
        string taskType,
        string id,
        CancellationToken ct = default)
    {
        using var response = await _rest.GetAsync(
            $"/api/requests/{Uri.EscapeDataString(taskType)}/{Uri.EscapeDataString(id)}", ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<RequestDetailDto>(Json, ct);
    }

    /// <summary>POST /api/requests/{taskType}/{id}/approve — approve the SUBSET
    /// <paramref name="actionIds"/> (null/empty = every proposed action); 400/409 carry
    /// the error text (illegal transition / vault conflict).</summary>
    public async Task<(bool Approved, string? Error)> ApproveRequestAsync(
        string taskType,
        string id,
        IReadOnlyList<string>? actionIds,
        CancellationToken ct = default)
    {
        using var response = await _rest.PostAsync(
            $"/api/requests/{Uri.EscapeDataString(taskType)}/{Uri.EscapeDataString(id)}/approve",
            JsonContent.Create(new RequestApproveDto(actionIds), options: Json),
            ct);

        if (!response.IsSuccessStatusCode)
            return (false, await ReadErrorAsync(response, ct));

        return (true, null);
    }

    /// <summary>POST /api/requests/{taskType}/{id}/reject — reject the whole request
    /// (pointer deleted, data kept as the audit record).</summary>
    public async Task<(bool Rejected, string? Error)> RejectRequestAsync(
        string taskType,
        string id,
        CancellationToken ct = default)
    {
        using var response = await _rest.PostAsync(
            $"/api/requests/{Uri.EscapeDataString(taskType)}/{Uri.EscapeDataString(id)}/reject",
            content: null, ct);

        if (!response.IsSuccessStatusCode)
            return (false, await ReadErrorAsync(response, ct));

        return (true, null);
    }

    /// <summary>PATCH /api/requests/{taskType}/{id}/actions/{actionId} — refine one
    /// proposed action (rewrite of <c>action-NN.md</c>; null = keep).</summary>
    public async Task<(bool Refined, string? Error)> RefineRequestActionAsync(
        string taskType,
        string id,
        string actionId,
        RequestActionRefineDto patch,
        CancellationToken ct = default)
    {
        using var response = await _rest.PatchAsync(
            $"/api/requests/{Uri.EscapeDataString(taskType)}/{Uri.EscapeDataString(id)}/actions/{Uri.EscapeDataString(actionId)}",
            JsonContent.Create(patch, options: Json),
            ct);

        if (!response.IsSuccessStatusCode)
            return (false, await ReadErrorAsync(response, ct));

        return (true, null);
    }

    /// <summary>POST /api/requests/{taskType}/{id}/retry — manual retry of a FAILED
    /// request (failed → approved, one commit; the executor loop picks it up).</summary>
    public async Task<(bool Retried, string? Error)> RetryRequestAsync(
        string taskType,
        string id,
        CancellationToken ct = default)
    {
        using var response = await _rest.PostAsync(
            $"/api/requests/{Uri.EscapeDataString(taskType)}/{Uri.EscapeDataString(id)}/retry",
            content: null, ct);

        if (!response.IsSuccessStatusCode)
            return (false, await ReadErrorAsync(response, ct));

        return (true, null);
    }

    // -- Wave 12 (Requests UI unification) — the shared workspace surface -----------------

    /// <summary>GET /api/requests/page — the PAGED overview contract (Wave 12 Phase 2):
    /// <paramref name="status"/> ∈ all | pending | done (server-side filter semantics —
    /// pending = requested|proposed|approved|failed, done = completed|rejected), page is
    /// 1-based, pageSize clamps to ≤ 100 server-side, newest-first, filter-before-paginate
    /// (<see cref="RequestPageDto.TotalCount"/> counts the FULL filtered set).</summary>
    public async Task<RequestPageDto?> GetRequestPageAsync(
        string taskType,
        string status,
        int page,
        int pageSize = 100,
        string? sourceRef = null,
        CancellationToken ct = default)
    {
        var url = "/api/requests/page?" + BuildQuery(
            ("taskType", taskType), ("status", status), ("sourceRef", sourceRef)) +
            $"&page={page}&pageSize={pageSize}";
        return await _rest.GetFromJsonAsync<RequestPageDto>(url, Json, ct);
    }

    /// <summary>GET /api/skills?taskType=&lt;Type&gt; — the APPLICABLE skill definitions
    /// (machine-readable field schemas included; Wave 12 Phase 5). The Actions tab's
    /// skill dropdown + typed fields render from this — only applicable definitions.</summary>
    public async Task<IReadOnlyList<SkillDefinitionDto>> GetSkillsAsync(
        string? taskType = null,
        CancellationToken ct = default)
    {
        var url = "/api/skills?" + BuildQuery(("taskType", taskType));
        var result = await _rest.GetFromJsonAsync<List<SkillDefinitionDto>>(url, Json, ct);
        return result ?? [];
    }

    /// <summary>GET /api/skills/{name} — one skill definition; null when unknown (404).</summary>
    public async Task<SkillDefinitionDto?> GetSkillAsync(
        string name,
        CancellationToken ct = default)
    {
        using var response = await _rest.GetAsync(
            $"/api/skills/{Uri.EscapeDataString(name)}", ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<SkillDefinitionDto>(Json, ct);
    }

    /// <summary>POST /api/requests/{taskType}/{id}/actions — ADD a proposed action
    /// (Wave 12 Phase 6A): skill + summary + typed fields (or raw payload). 201 carries
    /// the new action; unknown/inapplicable skill → 400; post-approval → 409.</summary>
    public async Task<(RequestActionDto? Action, string? Error)> CreateRequestActionAsync(
        string taskType,
        string id,
        RequestActionCreateDto dto,
        CancellationToken ct = default)
    {
        using var response = await _rest.PostAsync(
            $"/api/requests/{Uri.EscapeDataString(taskType)}/{Uri.EscapeDataString(id)}/actions",
            JsonContent.Create(dto, options: Json), ct);

        if (!response.IsSuccessStatusCode)
            return (null, await ReadErrorAsync(response, ct));

        var action = await response.Content.ReadFromJsonAsync<RequestActionDto>(Json, ct);
        return (action, null);
    }

    /// <summary>PATCH .../actions/{actionId}/selection — persist the checkbox state
    /// (Wave 12 Phase 7; proposed actions only, idempotent). The SERVER is the truth:
    /// the UI re-reads the detail after the toggle (the SSE echo arrives too).</summary>
    public async Task<(bool Ok, string? Error)> SetActionSelectionAsync(
        string taskType,
        string id,
        string actionId,
        bool selected,
        CancellationToken ct = default)
    {
        using var response = await _rest.PatchAsync(
            $"/api/requests/{Uri.EscapeDataString(taskType)}/{Uri.EscapeDataString(id)}/actions/{Uri.EscapeDataString(actionId)}/selection",
            JsonContent.Create(new RequestActionSelectionDto(selected), options: Json), ct);

        if (!response.IsSuccessStatusCode)
            return (false, await ReadErrorAsync(response, ct));

        return (true, null);
    }

    /// <summary>DELETE .../actions/{actionId} — REMOVE a proposed action from the live
    /// set (Wave 12 Phase 6A; audit-preserving: the removed action keeps its file +
    /// log record, it just leaves the Actions tab + approval subset).</summary>
    public async Task<(bool Removed, string? Error)> RemoveRequestActionAsync(
        string taskType,
        string id,
        string actionId,
        CancellationToken ct = default)
    {
        using var response = await _rest.DeleteAsync(
            $"/api/requests/{Uri.EscapeDataString(taskType)}/{Uri.EscapeDataString(id)}/actions/{Uri.EscapeDataString(actionId)}", ct);

        if (!response.IsSuccessStatusCode)
            return (false, await ReadErrorAsync(response, ct));

        return (true, null);
    }

    /// <summary>The guarded attachment download route (Wave 12 Phase 8): file bytes +
    /// Content-Disposition; the name is validated server-side (hostile name → 400,
    /// missing → 404). Never an absolute vault path.</summary>
    public static string AttachmentDownloadUrl(string taskType, string requestId, string name) =>
        $"/api/requests/{Uri.EscapeDataString(taskType)}/{Uri.EscapeDataString(requestId)}" +
        $"/attachments/{Uri.EscapeDataString(name)}";

    /// <summary>GET /api/todos/{id} — one todo on the /api/todos facade (the ToDo
    /// DETAIL edit contract, Wave 12 Phase 9: title/body/due/project/status editing +
    /// delete stay on the facade — it IS the request API for ToDo). Null when unknown.</summary>
    public async Task<TodoDto?> GetTodoAsync(string id, CancellationToken ct = default)
    {
        using var response = await _rest.GetAsync($"/api/todos/{Uri.EscapeDataString(id)}", ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<TodoDto>(Json, ct);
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
        [EnumeratorCancellation] CancellationToken ct = default,
        ChatWebSearchAccess? searchAccess = null)
    {
        var usesWebTool = request.WebSearch || request.WebFetchUrl is not null;
        var destination = usesWebTool
            ? new Uri((searchAccess ?? throw new InvalidOperationException("Web search requires a local chat credential.")).Origin, "/api/chat/stream")
            : new Uri("/api/chat/stream", UriKind.Relative);
        using var message = new HttpRequestMessage(HttpMethod.Post, destination)
        {
            Content = JsonContent.Create(request, options: Json),
        };
        if (usesWebTool)
            searchAccess?.Authorize(message);
        using var response = await _stream.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureStreamSuccessAsync(response, ct);

        await foreach (var frame in ReadFramesAsync(response.Content, ct))
            yield return frame;
    }

    /// <summary>
    /// Pre-stream error gate: the backend answers malformed requests with clean REST
    /// errors BEFORE the SSE stream starts (400 bad base64/empty text, 404 unknown
    /// conversation, 413 image > 10 MB — Phase 2 contract), each carrying the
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
