namespace Eva.Shell.ViewModels;

/// <summary>Window plumbing the widget needs (minimize / hide-to-tray / restore).
/// Implemented by TrayController — keeps the ViewModel free of Avalonia types.</summary>
public interface IWindowActions
{
    void Minimize();
    void HideToTray();
    void ShowFromTray();

    /// <summary>Hides Eva's own windows from screen capture until the result is disposed (§5.2).</summary>
    Task<IDisposable> ExcludeFromCaptureAsync() => Task.FromResult<IDisposable>(NoExclusion.Instance);

    private sealed class NoExclusion : IDisposable
    {
        public static readonly NoExclusion Instance = new();

        public void Dispose() { }
    }
}
