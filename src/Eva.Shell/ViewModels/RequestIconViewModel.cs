using CommunityToolkit.Mvvm.ComponentModel;

namespace Eva.Shell.ViewModels;

/// <summary>
/// One request-type icon of the widget's first row (§5.1/§5.6): a glyph per request task
/// type with a green-dot overlay while that type has pipeline backlog (GET
/// /api/requests/counts). Click → the maximized Requests tab filtered to the type.
/// The icon set is DATA-DRIVEN (keys come from the counts endpoint); the glyph/label map
/// is presentation-only — unknown keys get the generic glyph and the key as label.
/// </summary>
public sealed partial class RequestIconViewModel : ObservableObject
{
    public required string TaskType { get; init; }

    /// <summary>Display glyph mapped from the task type (presentation only).</summary>
    public required string Glyph { get; init; }

    /// <summary>Green dot while the 01-Requests backlog is ≥ 1 (§5.6 — the dot IS the signal).</summary>
    [ObservableProperty]
    private bool _hasBacklog;

    public System.Windows.Input.ICommand? OpenCommand { get; init; }
}