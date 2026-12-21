using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Eva.Shell.Services;

namespace Eva.Shell.ViewModels;

/// <summary>
/// Template manager for the widget's editable dropdown (§5.3): add/edit/delete/reorder
/// via the backend REST API + live placeholder preview through
/// POST /api/templates/{id}/render. Rendering stays backend-side — the preview only
/// sends context values, never re-implements substitution.
///
/// Created lazily by WidgetViewModel; <see cref="Changed"/> lets the widget refresh its
/// state snapshot (combo + counters) without waiting for the next poll.
/// </summary>
public sealed partial class TemplateManagerViewModel : ObservableObject
{
    private const int PreviewDebounceMs = 350;

    private readonly ITemplateApiClient _api;
    private CancellationTokenSource? _previewCts;

    public TemplateManagerViewModel(ITemplateApiClient api, Action? onChanged = null)
    {
        _api = api;
        if (onChanged is not null)
            Changed += onChanged;
    }

    public ObservableCollection<TemplateRowViewModel> Items { get; } = [];

    /// <summary>Raised after every successful CRUD operation.</summary>
    public event Action? Changed;

    /// <summary>Raised by the popup ✕ — WidgetViewModel closes the popup.</summary>
    public event Action? CloseRequested;

    public string CloseTooltip => Strings.Get("template.close");

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();

    // -- editor state --------------------------------------------------------------------------

    [ObservableProperty]
    private bool _isEditorOpen;

    /// <summary>Null while composing a NEW template (preview needs a saved id).</summary>
    [ObservableProperty]
    private string? _editingId;

    [ObservableProperty]
    private string _draftName = "";

    [ObservableProperty]
    private string _draftBody = "";

    [ObservableProperty]
    private string _previewText = "";

    /// <summary>Hint line under the preview (known placeholders / "save first").</summary>
    [ObservableProperty]
    private string _previewHint = "";

    [ObservableProperty]
    private string _errorText = "";

    [ObservableProperty]
    private bool _isBusy;

    /// <summary>Row id whose delete is armed (two-step confirm) — null when none.</summary>
    [ObservableProperty]
    private string? _confirmDeleteId;

    public bool IsNew => EditingId is null;

    public string NameLabel => Strings.Get("template.name");

    public string BodyLabel => Strings.Get("template.body");

    public string PreviewLabel => Strings.Get("template.preview");

    public string SaveLabel => Strings.Get("template.save");

    public string CreateLabel => Strings.Get("template.create");

    public string CancelLabel => Strings.Get("template.cancel");

    public string NewLabel => Strings.Get("template.new");

    public string TitleText => Strings.Get("template.title");

    public string DeleteTooltip => Strings.Get("template.delete");

    public string UpTooltip => Strings.Get("template.up");

    public string DownTooltip => Strings.Get("template.down");

    public string DeleteConfirmTooltip => Strings.Get("template.deleteConfirm");

    partial void OnEditingIdChanged(string? value) => OnPropertyChanged(nameof(IsNew));

    // -- list --------------------------------------------------------------------------------

    public async Task LoadAsync()
    {
        try
        {
            var templates = await _api.GetAllAsync();

            Items.Clear();
            foreach (var t in templates)
            {
                var row = new TemplateRowViewModel
                {
                    Id = t.Id,
                    Name = t.Name,
                    Body = t.Body,
                    SortOrder = t.SortOrder,
                    Enabled = t.Enabled,
                    Excerpt = MakeExcerpt(t.Body),
                    MoveUp = row => MoveAsync(row, -1),
                    MoveDown = row => MoveAsync(row, +1),
                    Delete = DeleteAsync,
                    Edit = BeginEdit,
                };
                Items.Add(row);
            }

            // a deleted/renamed-away row must not keep the confirm state alive
            if (ConfirmDeleteId is not null && Items.All(i => i.Id != ConfirmDeleteId))
                ConfirmDeleteId = null;
        }
        catch (Exception)
        {
            // keep the last known list — the manager stays usable offline
        }
    }

    // -- editor commands -----------------------------------------------------------------------

    [RelayCommand]
    private void BeginNew()
    {
        DisarmDelete();
        EditingId = null;
        DraftName = "";
        DraftBody = "";
        PreviewText = "";
        PreviewHint = Strings.Get("template.previewNew");
        ErrorText = "";
        IsEditorOpen = true;
    }

    [RelayCommand]
    private void BeginEdit(TemplateRowViewModel? row)
    {
        if (row is null)
            return;

        DisarmDelete();
        EditingId = row.Id;
        DraftName = row.Name;
        DraftBody = row.Body;
        ErrorText = "";
        IsEditorOpen = true;

        _ = RefreshPreviewAsync(immediate: true);
    }

    [RelayCommand]
    private void CancelEdit()
    {
        IsEditorOpen = false;
        EditingId = null;
        _previewCts?.Cancel();
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsBusy)
            return;

        if (string.IsNullOrWhiteSpace(DraftName) || string.IsNullOrWhiteSpace(DraftBody))
        {
            ErrorText = Strings.Get("template.error");
            return;
        }

        IsBusy = true;
        ErrorText = "";
        try
        {
            var dto = new TemplateUpsertDto(Name: DraftName.Trim(), Body: DraftBody);
            var saved = EditingId is null
                ? await _api.CreateAsync(dto)
                : await _api.UpdateAsync(EditingId, dto);

            if (saved is null)
            {
                ErrorText = Strings.Get("template.error");
                return;
            }

            await LoadAsync();

            // stay in the editor on the SAVED template — the preview needs its id
            EditingId = saved.Id;
            DraftName = saved.Name;
            DraftBody = saved.Body;
            await RefreshPreviewAsync(immediate: true);

            Changed?.Invoke();
        }
        catch (Exception)
        {
            ErrorText = Strings.Get("template.error");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Two-step delete: first click arms the row, second click deletes it.</summary>
    [RelayCommand]
    private async Task DeleteAsync(TemplateRowViewModel? row)
    {
        if (row is null || IsBusy)
            return;

        if (ConfirmDeleteId != row.Id)
        {
            DisarmDelete();
            row.IsConfirmingDelete = true;
            ConfirmDeleteId = row.Id;
            return;
        }

        IsBusy = true;
        try
        {
            var deleted = await _api.DeleteAsync(row.Id);
            ErrorText = deleted ? "" : Strings.Get("template.error");

            DisarmDelete();
            if (deleted)
            {
                if (EditingId == row.Id)
                    CancelEdit();
                await LoadAsync();
                Changed?.Invoke();
            }
        }
        catch (Exception)
        {
            ErrorText = Strings.Get("template.error");
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Reorder (§5.3): swap SortOrder with the neighbour (both PUT).</summary>
    private async Task MoveAsync(TemplateRowViewModel row, int delta)
    {
        if (IsBusy)
            return;

        var index = Items.IndexOf(row);
        var targetIndex = index + delta;
        if (index < 0 || targetIndex < 0 || targetIndex >= Items.Count)
            return;

        var target = Items[targetIndex];

        IsBusy = true;
        ErrorText = "";
        try
        {
            // PUT keeps unspecified fields (ContextRequirements/Target/Enabled) as-is.
            var first = await _api.UpdateAsync(row.Id, new TemplateUpsertDto(
                Name: row.Name, Body: row.Body, SortOrder: target.SortOrder));
            var second = await _api.UpdateAsync(target.Id, new TemplateUpsertDto(
                Name: target.Name, Body: target.Body, SortOrder: row.SortOrder));

            if (first is null || second is null)
            {
                ErrorText = Strings.Get("template.error");
            }
            else
            {
                await LoadAsync();
                Changed?.Invoke();
            }
        }
        catch (Exception)
        {
            ErrorText = Strings.Get("template.error");
        }
        finally
        {
            IsBusy = false;
        }
    }

    // -- live placeholder preview (backend-rendered — §5.3 decision) ----------------------------

    partial void OnDraftBodyChanged(string value) => _ = RefreshPreviewAsync(immediate: false);

    private async Task RefreshPreviewAsync(bool immediate)
    {
        var id = EditingId;
        if (id is null)
        {
            PreviewText = "";
            return;
        }

        // Supersede any in-flight preview render: cancel it, then release its CTS
        // (the superseded call swallows OperationCanceledException — behaviour is
        // identical, only the undisposed-CTS leak goes away).
        var superseded = _previewCts;
        _previewCts = null;
        superseded?.Cancel();
        superseded?.Dispose();

        var cts = _previewCts = new CancellationTokenSource();

        try
        {
            if (!immediate)
                await Task.Delay(PreviewDebounceMs, cts.Token);

            // Empty context: known placeholders render empty, unknown ones stay verbatim —
            // an honest authoring preview without inventing context values.
            var result = await _api.RenderAsync(id, new TemplateRenderRequestDto(), cts.Token);
            if (cts.IsCancellationRequested || result is null || EditingId != id)
                return;

            PreviewText = result.Body;
            PreviewHint = result.KnownPlaceholders.Count > 0
                ? string.Format(
                    Strings.Get("template.previewKnown"),
                    string.Join(", ", result.KnownPlaceholders.Select(p => "{" + p + "}")))
                : "";
        }
        catch (OperationCanceledException)
        {
            // superseded by a newer keystroke
        }
        catch (Exception)
        {
            // keep the previous preview
        }
    }

    // -- helpers ----------------------------------------------------------------------------------

    private void DisarmDelete()
    {
        ConfirmDeleteId = null;
        foreach (var item in Items)
            item.IsConfirmingDelete = false;
    }

    private static string MakeExcerpt(string body)
    {
        var firstLine = body.Split('\n')[0].Trim();
        return firstLine.Length <= 60 ? firstLine : firstLine[..57] + "…";
    }
}
