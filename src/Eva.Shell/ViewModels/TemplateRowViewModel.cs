using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Eva.Shell.ViewModels;

/// <summary>
/// One row of the widget's template manager (§5.3). Row-local commands delegate to the
/// TemplateManagerViewModel (wired at creation) so the XAML DataTemplate needs no
/// cross-VM bindings. Delete is two-step: first click arms the row (red ✓), second
/// click deletes — Avalonia has no native confirm dialog.
/// </summary>
public sealed partial class TemplateRowViewModel : ObservableObject
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required string Body { get; init; }

    public required int SortOrder { get; init; }

    public required bool Enabled { get; init; }

    /// <summary>First line of the body, trimmed — shown under the name.</summary>
    public required string Excerpt { get; init; }

    /// <summary>True after the first 🗑 click (the button turns into a confirm state).</summary>
    [ObservableProperty]
    private bool _isConfirmingDelete;

    /// <summary>🗑 normally, ✓ once the delete is armed.</summary>
    public string DeleteGlyph => IsConfirmingDelete ? "✓" : "🗑";

    public string UpTooltip => Strings.Get("template.up");

    public string DownTooltip => Strings.Get("template.down");

    public string DeleteTooltip => IsConfirmingDelete
        ? Strings.Get("template.deleteConfirm")
        : Strings.Get("template.delete");

    partial void OnIsConfirmingDeleteChanged(bool value)
    {
        OnPropertyChanged(nameof(DeleteGlyph));
        OnPropertyChanged(nameof(DeleteTooltip));
    }

    // -- delegated to the manager (wired by TemplateManagerViewModel.LoadAsync) --------------

    public Func<TemplateRowViewModel, Task>? MoveUp { get; set; }

    public Func<TemplateRowViewModel, Task>? MoveDown { get; set; }

    public Func<TemplateRowViewModel, Task>? Delete { get; set; }

    public Action<TemplateRowViewModel>? Edit { get; set; }

    [RelayCommand]
    private Task Up() => MoveUp?.Invoke(this) ?? Task.CompletedTask;

    [RelayCommand]
    private Task Down() => MoveDown?.Invoke(this) ?? Task.CompletedTask;

    [RelayCommand]
    private Task Del() => Delete?.Invoke(this) ?? Task.CompletedTask;

    [RelayCommand]
    private void Pick() => Edit?.Invoke(this);
}
