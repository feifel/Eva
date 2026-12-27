namespace Eva.Web.Components.Requests;

using Eva.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

// The ToDo-toolbar + saved-view-chip half of the Wave-12 RequestsPanel container
// (partial class — the markup + fragments live in RequestsPanel.razor, the data/
// SSE/tab logic in RequestsPanel.Logic.cs).
public sealed partial class RequestsPanel
{
    // -- saved-view chips (Wave 7b, kept by Wave 12) -------------------------------------

    /// <summary>Click a chip: arm it (filter the overview to the items whose View
    /// marker carries the key); click the ACTIVE chip again → deselect. The chip
    /// strip exists on exactly one task type, so the filter never leaks across
    /// task types — it stays armed when the user switches away and returns.</summary>
    private void ToggleViewFilter(string key)
    {
        if (IsViewFilterActive && string.Equals(_viewFilterKey, key, StringComparison.Ordinal))
        {
            _viewFilterKey = null;
            _viewFilterTaskType = null;
        }
        else
        {
            _viewFilterKey = key;
            _viewFilterTaskType = _activeTaskType;
        }

        StateHasChanged();
    }

    // -- ToDo toolbar: filters (client-side over the loaded page) ----------------------------

    /// <summary>The five §5.5 source values — the filter dropdown + badge labels.</summary>
    private static readonly string[] TodoSources = ["manual", "voice", "worklog", "screenshot", "template"];

    private static string TodoSourceLabel(string source) => source switch
    {
        "manual" => Strings.Get("todo.sourceManual"),
        "voice" => Strings.Get("todo.sourceVoice"),
        "worklog" => Strings.Get("todo.sourceWorklog"),
        "screenshot" => Strings.Get("todo.sourceScreenshot"),
        "template" => Strings.Get("todo.sourceTemplate"),
        _ => source, // unknown wire value — show it verbatim rather than blank
    };

    /// <summary>Distinct project values of the loaded ToDo page (dropdown source —
    /// the active filter stays selectable while it has no visible rows).</summary>
    private IEnumerable<string> TodoProjectOptions
    {
        get
        {
            var items = _overviewStates.GetValueOrDefault("ToDo")?.Data?.Items ?? [];
            return items.Select(r => r.TodoProject)
                  .Append(_todoProjectFilter)
                  .Where(p => !string.IsNullOrEmpty(p))
                  .Select(p => p!)
                  .Distinct(StringComparer.Ordinal)
                  .OrderBy(p => p, StringComparer.Ordinal);
        }
    }

    private void OnTodoSourceChanged(ChangeEventArgs e)
    {
        _todoSourceFilter = e.Value?.ToString() ?? "";
        StateHasChanged();
    }

    private void OnTodoProjectChanged(ChangeEventArgs e)
    {
        _todoProjectFilter = e.Value?.ToString() ?? "";
        StateHasChanged();
    }

    private void OnTodoSearchInput(ChangeEventArgs e)
    {
        _todoSearchQuery = e.Value?.ToString() ?? "";
        StateHasChanged();
    }

    // -- ToDo toolbar: quick-add (plan Phase 9 — creates a ToDo REQUEST via the
    //    existing /api/todos facade; the SSE echo re-pages the overview) ----------------------

    private async Task OnQuickAddKeyDown(KeyboardEventArgs e)
    {
        if (e.Key == "Enter")
            await QuickAddAsync();
    }

    /// <summary>
    /// Clears the quick-add control via JS interop after a successful add (sets the
    /// value PROPERTY directly, then re-focuses so the next todo can be typed
    /// immediately) — a deterministic clear that does not depend on the render diff
    /// reconciling a model reset on a dirty (user-typed) input.
    /// </summary>
    private async Task ClearQuickAddDomAsync()
    {
        try
        {
            await JS.InvokeVoidAsync("evaSetInputValue", _quickAddRef, "");
        }
        catch (Exception)
        {
            // JS interop not ready / circuit gone — the next render corrects the value
        }
    }

    private async Task QuickAddAsync()
    {
        var title = _quickAddTitle.Trim();
        if (title.Length == 0 || _quickAddPending || _api is null)
            return;

        _quickAddPending = true;
        _quickAddError = null;
        try
        {
            var (todo, error) = await _api.CreateTodoAsync(
                new TodoCreateDto(Title: title), _disposeCts.Token);

            if (error is not null)
            {
                _quickAddError = error;
            }
            else if (todo is not null)
            {
                _quickAddTitle = "";
                await ClearQuickAddDomAsync();
                // Re-page the ToDo overview — the new request matches the server-side
                // filter when it is pending (the default view) and renders honestly
                // either way (the request-updated echo re-pages too).
                await LoadOverviewAsync("ToDo", true);
            }
        }
        catch (OperationCanceledException)
        {
            // circuit shutting down
        }
        catch (Exception)
        {
            _quickAddError = Strings.Get("todo.opFailed");
        }
        finally
        {
            _quickAddPending = false;
            StateHasChanged();
        }
    }

    // -- ToDo toolbar: §5.4 system-audio opt-in ------------------------------------------------

    private async Task SetSystemAudioAsync(bool include)
    {
        var saved = _api is not null && await _api.SetSystemAudioAsync(include, _disposeCts.Token);
        _systemAudioSaveFailed = !saved;
        if (saved)
            _systemAudioOn = include;
        StateHasChanged();
    }
}