namespace Eva.Web.Components.Requests;

using System.Text.Json;
using Eva.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

// The data/SSE/tab half of the Wave-12 RequestsPanel container (partial class —
// the markup + fragments live in RequestsPanel.razor, the ToDo toolbar logic in
// RequestsPanel.Todo.cs). Owns: the discovery list + NN counts, the per-task-type
// paged overview state, the SSE event loop and the open detail tabs (composite
// key taskType|id — plan01.md Phase 3 state).
public sealed partial class RequestsPanel
{
    protected override async Task OnInitializedAsync()
    {
        if (!_stringsLoaded)
        {
            Strings.Load(Strings.ResolveLanguage());
            _stringsLoaded = true;
        }

        _api = new EvaApiClient(new Uri(NavigationManager.BaseUri));

        // Deep link: /?taskType=<Type> selects the subtab (§5.6 tile click). Unknown
        // types get a dynamic subtab (Subtabs adds InitialTaskType up front).
        _activeSubtab = ResolveSubtabId(InitialTaskType);
        _todoProjectFilter = InitialTodoProject ?? "";

        await ReloadAllAsync();
        await LoadOverviewAsync(_activeTaskType, true);
        await LoadAudioStateAsync();
    }

    protected override Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            // Shared SSE event stream (§5.5): request-updated refreshes the discovery
            // list + NN counts + the active overview + the affected detail tabs;
            // todo-updated keeps the ToDo overview in sync; audio-todo-state keeps
            // the §5.4 chip in sync. No polling here.
            _ = Task.Run(EventLoopAsync);
        }

        return Task.CompletedTask;
    }

    private static string ResolveSubtabId(string? taskType)
    {
        if (string.IsNullOrWhiteSpace(taskType))
            return "todo";

        var fixed_ = _subtabDefs.FirstOrDefault(d =>
            string.Equals(d.TaskType, taskType, StringComparison.Ordinal));
        return fixed_.Id ?? "dyn:" + taskType;
    }

    /// <summary>Switching subtabs keeps EVERYTHING — the open detail tabs survive
    /// (§5.5 Wave 12), each task type remembers its active tab, overview page and
    /// filter (the per-type state dictionaries). A FIRST visit to a type loads its
    /// overview (the cached-load path skips types already loaded for the current
    /// filter — no refetch storm on back-and-forth switches).</summary>
    private void SelectSubtab(string id)
    {
        if (_activeSubtab == id)
            return;

        _activeSubtab = id;
        _ = LoadOverviewAsync(_activeTaskType);
        StateHasChanged();
    }

    // -- data loading -------------------------------------------------------------------

    /// <summary>The cross-type discovery list + the NN backlog counts — refreshed on
    /// load and on every request-updated SSE echo.</summary>
    private async Task ReloadAllAsync()
    {
        if (_api is null)
            return;

        try
        {
            var listTask = _api.GetRequestsAsync(null, null, null, DiscoveryLimit, _disposeCts.Token);
            var countsTask = _api.GetRequestCountsAsync(_disposeCts.Token);
            await Task.WhenAll(listTask, countsTask);

            _requests = [.. listTask.Result];
            _counts = countsTask.Result;
            _loadFailed = false;
        }
        catch (OperationCanceledException)
        {
            return; // circuit shutting down
        }
        catch (Exception)
        {
            _loadFailed = true; // keep the last rendered data; the error block owns the view
        }
    }

    private OverviewPageState GetOrCreateOverviewState(string taskType)
    {
        if (!_overviewStates.TryGetValue(taskType, out var state))
        {
            state = new OverviewPageState();
            _overviewStates[taskType] = state;
        }
        return state;
    }

    /// <summary>Fetches one task type's overview page (GET /api/requests/page —
    /// status filter + 1-based page, 100 records). Skipped when the cache already
    /// matches the live filter and <paramref name="force"/> is not set. Generation-
    /// guarded (the 10D-2b pattern, review m1): overlapping loads (rapid filter
    /// switch, SSE re-page mid page-change) can complete out of order — a stale
    /// completion never clobbers the newer page.</summary>
    private async Task LoadOverviewAsync(string taskType, bool force = false)
    {
        if (_api is null)
            return;

        var state = GetOrCreateOverviewState(taskType);
        var status = StatusFilterOf(taskType);
        if (!force && state.Data is not null && state.LoadedStatus == status)
            return;

        var generation = ++state.Generation;
        state.Loading = true;
        state.LoadFailed = false;
        StateHasChanged();

        try
        {
            var page = await _api.GetRequestPageAsync(
                taskType, status, state.Page, pageSize: 100, sourceRef: null, _disposeCts.Token);

            if (generation != state.Generation)
                return; // a newer load superseded this fetch — never clobber the newer page

            state.Data = page;
            state.LoadedStatus = status;
            state.LoadFailed = page is null;
        }
        catch (OperationCanceledException)
        {
            return; // circuit shutting down
        }
        catch (Exception)
        {
            if (generation != state.Generation)
                return; // superseded — the newer load owns the error state
            state.LoadFailed = true; // keep the last rendered page; the error block owns the view
        }

        state.Loading = false;
        StateHasChanged();
    }

    /// <summary>The All / Pending / Done filter switch — invalidates the page cache
    /// and jumps back to page 1 (the count is now server-side).</summary>
    private void SetStatusFilter(string status)
    {
        var taskType = _activeTaskType;
        if (StatusFilterOf(taskType) == status)
            return;

        _statusFilters[taskType] = status;
        var state = GetOrCreateOverviewState(taskType);
        state.Page = 1;
        state.Data = null;
        _ = LoadOverviewAsync(taskType, true);
        StateHasChanged();
    }

    private void GoToPage(int page)
    {
        var taskType = _activeTaskType;
        var state = GetOrCreateOverviewState(taskType);
        if (page < 1 || page == state.Page)
            return;

        state.Page = page;
        _ = LoadOverviewAsync(taskType, true);
        StateHasChanged();
    }

    /// <summary>The §5.4 audio state (GET /api/state — the chip keeps its last known
    /// values when the backend is unreachable).</summary>
    private async Task LoadAudioStateAsync()
    {
        if (_api is null)
            return;

        try
        {
            if (await _api.GetStateAsync(_disposeCts.Token) is { } state)
            {
                _audioCapturing = state.AudioTodo?.Capturing ?? false;
                _systemAudioOn = state.AudioTodo?.IncludeSystemAudio ?? false;
                _systemAudioAvailable = state.AudioTodo?.SystemAudioAvailable ?? false;
                _captureError = state.AudioTodo?.CaptureError;
                _systemAudioError = state.AudioTodo?.SystemAudioError;
            }
        }
        catch (OperationCanceledException)
        {
            // circuit shutting down
        }
        catch (Exception)
        {
            // keep the last known chip values
        }
    }

    // -- the rows of the active overview (client-side filters applied) --------------------

    /// <summary>The current page's rows AFTER the client-side filters: the Jira/
    /// GitLab saved-view chips (Wave 7b — RequestDto.View) and the ToDo
    /// source/project/search toolbar. The paged endpoint filters status server-side;
    /// these filters ride the loaded page (a documented Wave-12 limitation — the
    /// page caps at 100 records).</summary>
    private IReadOnlyList<RequestDto> VisibleRows()
    {
        var state = _overviewStates.GetValueOrDefault(_activeTaskType);
        IEnumerable<RequestDto> rows = state?.Data?.Items ?? [];

        if (IsViewFilterActive && _viewFilterKey is { } viewKey)
            rows = rows.Where(r => MatchesViewFilter(r, viewKey));

        if (_activeTaskType == "ToDo")
        {
            if (!string.IsNullOrEmpty(_todoSourceFilter))
                rows = rows.Where(r => r.SourceKind == _todoSourceFilter);
            if (!string.IsNullOrEmpty(_todoProjectFilter))
                rows = rows.Where(r => string.Equals(r.TodoProject, _todoProjectFilter, StringComparison.Ordinal));
            var query = _todoSearchQuery.Trim();
            if (query.Length > 0)
                rows = rows.Where(r => (r.Subject ?? string.Empty)
                    .Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        return [.. rows];
    }

    /// <summary>The View marker is a comma-joined key list ("veracode-open,
    /// mp-unassigned"). A chip matches when ANY comma-separated element equals the
    /// chip's key (Ordinal) — never a substring test.</summary>
    private static bool MatchesViewFilter(RequestDto request, string viewKey) =>
        (request.View ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(v => string.Equals(v, viewKey, StringComparison.Ordinal));

    // -- shared SSE event stream (no polling) ---------------------------------------------

    private const int EventReconnectMs = 2000;

    private async Task EventLoopAsync()
    {
        var ct = _disposeCts.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await foreach (var frame in _api!.OpenEventStreamAsync(ct))
                {
                    ct.ThrowIfCancellationRequested();
                    await InvokeAsync(async () => await HandleEventAsync(frame));
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                // stream dropped — fall through to the reconnect delay
            }

            if (ct.IsCancellationRequested)
                break;

            try
            {
                await Task.Delay(EventReconnectMs, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task HandleEventAsync(ServerFrame frame)
    {
        switch (frame.Type)
        {
            case "request-updated":
                // Payload: {kind, id, taskType} — every kind refreshes the discovery
                // list + NN counts; the affected detail tab refreshes when active
                // (hidden tabs mark NeedsRefresh and re-fetch on activation) and the
                // active overview re-pages.
                await ReloadAllAsync();
                var taskType = frame.GetString("taskType");
                var id = frame.GetString("id");
                if (taskType is not null && id is not null)
                {
                    if (_openTabs.TryGetValue(taskType + "|" + id, out var tab))
                    {
                        if (tab.TaskType == _activeTaskType &&
                            _activeDetail.GetValueOrDefault(taskType) == tab.Key)
                            await LoadDetailAsync(tab);
                        else
                            tab.NeedsRefresh = true;
                    }

                    if (taskType == _activeTaskType)
                        await LoadOverviewAsync(taskType, true);
                }
                break;

            case "todo-updated":
                // The /api/todos facade echo (created/updated/deleted/completed) —
                // the ToDo overview re-pages; the detail tabs refresh through their
                // own request-updated echoes.
                if (_activeTaskType == "ToDo")
                    await LoadOverviewAsync("ToDo", true);
                break;

            case "audio-todo-state":
                // §5.4: keep the toolbar chip in sync with backend truth.
                var payload = frame.Payload;
                if (payload.ValueKind == JsonValueKind.Object)
                {
                    _audioCapturing = payload.TryGetProperty("capturing", out var capturing) &&
                                      capturing.ValueKind == JsonValueKind.True;
                    _systemAudioOn = Flag(payload, "includeSystemAudio");
                    _systemAudioAvailable = Flag(payload, "systemAudioAvailable");
                    _captureError = Text(payload, "captureError");
                    _systemAudioError = Text(payload, "systemAudioError");
                }
                break;

            case "notification":
                // reminder toasts are owned by the maximized view shell (EvaShell.razor).
                break;
        }

        StateHasChanged();
    }

    private static bool Flag(JsonElement payload, string name) =>
        payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? Text(JsonElement payload, string name) =>
        payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    // -- the open detail tabs (Wave 12 Phase 3) ---------------------------------------------

    /// <summary>Double-click (or Enter) on a row — creates or activates the detail
    /// tab (composite key taskType|id) and loads its detail.</summary>
    private async Task OpenTab(RequestDto request)
    {
        if (_api is null)
            return;

        var key = request.TaskType + "|" + request.Id;
        if (!_openTabs.TryGetValue(key, out var tab))
        {
            tab = new RequestDetailTab
            {
                TaskType = request.TaskType,
                Id = request.Id,
                Label = string.IsNullOrWhiteSpace(request.Subject) ? request.Id : request.Subject,
            };
            _openTabs[key] = tab;
        }

        _activeDetail[request.TaskType] = key;
        _selectedKeys[request.TaskType] = key;
        tab.NeedsRefresh = false;

        await EnsureSkillsAsync(request.TaskType);
        if (tab.Detail is null || tab.Missing || tab.NeedsRefresh)
            await LoadDetailAsync(tab);
        StateHasChanged();
    }

    /// <summary>The tab strip activated a detail tab (or the overview).</summary>
    private void SetActiveDetail(string? key)
    {
        var taskType = _activeTaskType;
        _activeDetail[taskType] = key;

        if (key is not null && _openTabs.TryGetValue(key, out var tab))
        {
            _selectedKeys[taskType] = key;
            if (tab.NeedsRefresh)
                _ = LoadDetailAsync(tab);
        }

        StateHasChanged();
    }

    /// <summary>Single-click on a row — selects it; an already-open tab also
    /// activates (the natural pairing with the double-click open).</summary>
    private void SelectRow(RequestDto request)
    {
        var key = request.TaskType + "|" + request.Id;
        _selectedKeys[request.TaskType] = key;

        if (_openTabs.ContainsKey(key) && _activeDetail.GetValueOrDefault(request.TaskType) != key)
            SetActiveDetail(key);
        else
            StateHasChanged();
    }

    /// <summary>Closing a detail tab removes it — the overview becomes the active
    /// tab of that type. In-flight fetches of the closed tab are discarded.</summary>
    private void CloseTab(string key)
    {
        if (!_openTabs.Remove(key, out var tab))
            return;

        ++tab.Generation;
        if (_activeDetail.GetValueOrDefault(tab.TaskType) == key)
            _activeDetail[tab.TaskType] = null;
        StateHasChanged();
    }

    /// <summary>Fetches (or re-fetches) one tab's detail — generation-guarded
    /// (the 10D-2b pattern): a close/refresh that superseded the fetch discards its
    /// stale response.</summary>
    private async Task LoadDetailAsync(RequestDetailTab tab)
    {
        if (_api is null)
            return;

        var generation = ++tab.Generation;
        tab.Loading = tab.Detail is null;
        tab.Missing = false;
        tab.Error = null;
        StateHasChanged();

        RequestDetailDto? detail;
        try
        {
            detail = await _api.GetRequestAsync(tab.TaskType, tab.Id, _disposeCts.Token);
        }
        catch (OperationCanceledException)
        {
            return; // circuit shutting down
        }
        catch (Exception)
        {
            detail = null;
        }

        if (generation != tab.Generation)
            return; // the tab moved on while fetching — never clobber the newer state

        tab.Loading = false;
        tab.NeedsRefresh = false;
        if (detail is null)
        {
            tab.Detail = null;
            tab.Missing = true;
        }
        else
        {
            tab.Detail = detail;
            tab.Label = string.IsNullOrWhiteSpace(detail.Subject) ? detail.Id : detail.Subject;
        }

        // The child workspace receives the SAME tab instance (Blazor reference
        // parameter-equality would skip its re-render) — the version counter forces
        // it to pick the fresh Detail up.
        tab.DetailVersion++;

        StateHasChanged();
    }

    /// <summary>A mutation succeeded inside the detail workspace — the NN counts,
    /// the discovery list, the active overview and this tab's detail all refresh.</summary>
    private async Task OnTabMutatedAsync(RequestDetailTab tab)
    {
        await ReloadAllAsync();
        if (tab.TaskType == _activeTaskType)
            await LoadOverviewAsync(tab.TaskType, true);
        await LoadDetailAsync(tab);
        StateHasChanged();
    }

    // -- applicable skill definitions (GET /api/skills?taskType=) ----------------------------

    private IReadOnlyList<SkillDefinitionDto> SkillsOf(string taskType) =>
        _skills.GetValueOrDefault(taskType) ?? [];

    private async Task EnsureSkillsAsync(string taskType)
    {
        if (_api is null || _skills.ContainsKey(taskType))
            return;

        try
        {
            _skills[taskType] = await _api.GetSkillsAsync(taskType, _disposeCts.Token);
        }
        catch (OperationCanceledException)
        {
            // circuit shutting down
        }
        catch (Exception)
        {
            // A failed skill fetch degrades honestly: the dropdown stays empty and
            // the add-action form hides itself (the refine path still works for the
            // action's existing skill).
            _skills[taskType] = [];
        }
    }

    // -- disposal ----------------------------------------------------------------------------------

    public async ValueTask DisposeAsync()
    {
        _disposeCts.Cancel();
        _disposeCts.Dispose();
        _api?.Dispose();
        await Task.CompletedTask;
    }
}