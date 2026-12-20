namespace Eva.Shell.ViewModels;

/// <summary>Window plumbing the widget needs (minimize / hide-to-tray / restore).
/// Implemented by TrayController — keeps the ViewModel free of Avalonia types.</summary>
public interface IWindowActions
{
    void Minimize();
    void HideToTray();
    void ShowFromTray();
}
