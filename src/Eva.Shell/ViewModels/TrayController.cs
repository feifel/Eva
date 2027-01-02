using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Eva.Shell.Services;

namespace Eva.Shell.ViewModels;

/// <summary>
/// Tray + window lifecycle controller: owns the widget window reference, implements
/// IWindowActions for the widget, and exposes the tray-menu commands
/// (Show Widget / Open Maximized View / Quit). Tray Quit → real shutdown;
/// window close (✕) → minimize to the taskbar (Wave 13, Teams-style — the user's
/// 2027-01-02 request; hide-to-tray was REMOVED with the old ✕).
/// </summary>
public sealed partial class TrayController : IWindowActions
{
    private readonly IBrowserLauncher _browser;
    private readonly ShellConfig _config;
    private Avalonia.Controls.Window? _window;

    public TrayController(IBrowserLauncher browser, ShellConfig config)
    {
        _browser = browser;
        _config = config;
    }

    /// <summary>Wired by App once the main window exists.</summary>
    public void AttachWindow(Avalonia.Controls.Window window)
    {
        _window = window;
        // Lets the backend recognise the foreground window as Eva's own.
        window.Opened += (_, _) =>
        {
            if (OperatingSystem.IsWindows() && window.TryGetPlatformHandle()?.Handle is { } handle)
                WindowsCaptureAffinity.MarkAsEva(handle);
        };
    }

    private static IClassicDesktopStyleApplicationLifetime? Desktop =>
        Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;

    // -- IWindowActions ------------------------------------------------------------------

    public void Minimize() => Dispatcher.UIThread.Post(() =>
    {
        if (_window is { IsVisible: true })
            _window.WindowState = Avalonia.Controls.WindowState.Minimized;
    });

    public void ShowFromTray() => Dispatcher.UIThread.Post(() =>
    {
        if (_window is null)
            return;
        _window.Show();
        _window.WindowState = Avalonia.Controls.WindowState.Normal;
        _window.Activate();
    });

    // -- Tray menu commands (bound to NativeMenuItem.Command in App.axaml.cs) ------------

    [RelayCommand]
    private void ShowWidget() => ShowFromTray();

    /// <summary>Tray "Open Maximized View" — the SAME sticky path as the 🗖 button
    /// (review m4): re-activate the remembered app window instead of spawning a
    /// fresh tab/window per click (the user's 2027-01-02 complaint).</summary>
    [RelayCommand]
    private void OpenMaximizedView() => _browser.OpenSticky(_config.MaximizedViewUrl);

    /// <summary>Tray "Quit" — the only path to a real shutdown (ShutdownMode is
    /// OnExplicitShutdown, so hiding the window never ends the process).</summary>
    [RelayCommand]
    private void Quit() => Desktop?.Shutdown();
}
