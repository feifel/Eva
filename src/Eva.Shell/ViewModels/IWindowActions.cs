namespace Eva.Shell.ViewModels;

/// <summary>Window plumbing the widget needs (minimize / restore).
/// Implemented by TrayController — keeps the ViewModel free of Avalonia types.
/// (The Phase-8 ExcludeFromCaptureAsync hook was removed — the region selector's
/// cross-platform hide-until-capture-done contract is the deliberate replacement.
/// HideToTray died with the old ✕: Wave 13 (2027-01-02) made ✕ minimize to the
/// taskbar instead, and the tray menu has no hide item — review m5 removed the
/// dead path rather than keep a caller-less interface member.)</summary>
public interface IWindowActions
{
    void Minimize();
    void ShowFromTray();
}
