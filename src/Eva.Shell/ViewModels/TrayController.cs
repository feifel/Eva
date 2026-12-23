using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Eva.Shell.Services;

namespace Eva.Shell.ViewModels;

/// <summary>
/// Tray + window lifecycle controller: owns the widget window reference, implements
/// IWindowActions for the widget, and exposes the tray-menu commands
/// (Show Widget / Open Maximized View / Quit). Tray Quit → real shutdown;
/// window close (✕) → hide to tray, process keeps running (spec §5.1).
/// </summary>
public sealed partial class TrayController : IWindowActions
{
    private readonly IBrowserLauncher _browser;
    private readonly ShellConfig _config;
    private readonly IChatFlyout _flyout;
    private Avalonia.Controls.Window? _window;

    public TrayController(IBrowserLauncher browser, ShellConfig config, IChatFlyout flyout)
    {
        _browser = browser;
        _config = config;
        _flyout = flyout;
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

    public void HideToTray() => Dispatcher.UIThread.Post(() =>
    {
        if (_window is { IsVisible: true })
            _window.Hide();

        // the response flyout belongs to the widget — hide it together
        _flyout.Hide();
    });

    public void ShowFromTray() => Dispatcher.UIThread.Post(() =>
    {
        if (_window is null)
            return;
        _window.Show();
        _window.WindowState = Avalonia.Controls.WindowState.Normal;
        _window.Activate();
    });

    public async Task<IDisposable> ExcludeFromCaptureAsync()
    {
        if (!OperatingSystem.IsWindows())
            return new CaptureExclusion([]);

        var handles = await Dispatcher.UIThread.InvokeAsync(WindowsCaptureAffinity.ExcludeProcessWindows);
        await Task.Delay(150); // let the compositor drop the windows from the next frame
        return new CaptureExclusion(handles);
    }

    private sealed class CaptureExclusion(IReadOnlyList<nint> handles) : IDisposable
    {
        public void Dispose()
        {
            if (OperatingSystem.IsWindows())
                WindowsCaptureAffinity.Restore(handles);
        }
    }

    // -- Tray menu commands (bound to NativeMenuItem.Command in App.axaml.cs) ------------

    [RelayCommand]
    private void ShowWidget() => ShowFromTray();

    [RelayCommand]
    private void OpenMaximizedView() => _browser.Open(_config.MaximizedViewUrl);

    /// <summary>Tray "Quit" — the only path to a real shutdown (ShutdownMode is
    /// OnExplicitShutdown, so hiding the window never ends the process).</summary>
    [RelayCommand]
    private void Quit() => Desktop?.Shutdown();
}
