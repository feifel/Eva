using CommunityToolkit.Mvvm.Input;

namespace Eva.Shell.ViewModels;

/// <summary>
/// One row of the §5.3 fixed prompt list (+ menu → Prompts): the localized prompt text
/// plus its insert command (wired by the widget VM so the DataTemplate binds the row,
/// never the window DataContext — compiled bindings resolve the row's own type).
/// </summary>
public sealed class PromptItemViewModel
{
    public required string Text { get; init; }

    public required RelayCommand InsertCommand { get; init; }
}