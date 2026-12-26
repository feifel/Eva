namespace Eva.Shell.ViewModels;

/// <summary>Window plumbing the widget needs (minimize / hide-to-tray / restore).
/// Implemented by TrayController — keeps the ViewModel free of Avalonia types.
/// (The Phase-8 ExcludeFromCaptureAsync hook was removed — the region selector's
/// cross-platform hide-until-capture-done contract is the deliberate replacement.)</summary>
public interface IWindowActions
{
    void Minimize();
    void HideToTray();
    void ShowFromTray();
}
