using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using Eva.Shell.Services;
using Eva.Shell.ViewModels;
using Eva.Shell.Views;
using Microsoft.Extensions.DependencyInjection;

namespace Eva.Shell;

public partial class App : Application
{
    private readonly IServiceProvider _services;

    /// <summary>Tray icon variants (§5.4 indicator): base + the red-dot "Audio→TODO
    /// listening" state. Loaded once at startup; the swap rides TrayIcon.Icon — the same
    /// property path StatusNotifierItem updates on KDE/GNOME and the native tray on
    /// Windows.</summary>
    private WindowIcon? _trayBaseIcon;
    private WindowIcon? _trayListeningIcon;

    public App(IServiceProvider services) => _services = services;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Close (✕) hides the window into the tray — only the tray's Quit ends
            // the process (ShutdownMode.OnExplicitShutdown).
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            var config = _services.GetRequiredService<ShellConfig>();
            Strings.Load(config.Language);

            var tray = _services.GetRequiredService<TrayController>();

            // -- Tray (programmatic; see App.axaml comment for why) ----------------------
            var trayIcon = CreateTrayIcon(tray);

            // -- Widget -------------------------------------------------------------------
            var viewModel = _services.GetRequiredService<WidgetViewModel>();

            // -- §5.4 tray indicator: while Audio→TODO captures, the tray icon swaps to
            // the red-dot variant + localized tooltip. The first state poll may have
            // landed before this wiring — adopt the current value right away.
            if (trayIcon is not null)
            {
                viewModel.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(WidgetViewModel.AudioTodoCapturing))
                    {
                        Dispatcher.UIThread.Post(() =>
                            UpdateTrayListeningIndicator(trayIcon, viewModel.AudioTodoCapturing));
                    }
                };
                UpdateTrayListeningIndicator(trayIcon, viewModel.AudioTodoCapturing);
            }
            var window = new WidgetView { DataContext = viewModel };
            // State classes (recording / transcribed cues) are assigned explicitly —
            // see WidgetView.BindStateClasses for why the dotted class binding is not
            // used on Avalonia 11.3.24.
            window.BindStateClasses(viewModel);
            tray.AttachWindow(window);
            desktop.MainWindow = window;
            window.Show();

            // -- Response flyout (§5.1) — anchored next to the widget ----------------------
            _services.GetRequiredService<FlyoutController>().AttachWindow(window);

            ShowTokenDialogWhenAsked(_services.GetRequiredService<TokenPromptViewModel>());

            // -- State polling (GET /api/state, ~5 s; offline-safe) ----------------------
            _services.GetRequiredService<StatePollingService>().Start();
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>At most one token dialog, following the view model (temporary M365 test mode).</summary>
    private static void ShowTokenDialogWhenAsked(TokenPromptViewModel prompt)
    {
        TokenDialog? dialog = null;
        prompt.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(TokenPromptViewModel.IsOpen))
                return;
            if (prompt.IsOpen && dialog is null)
            {
                dialog = new TokenDialog(prompt);
                dialog.Show();
            }
            else if (!prompt.IsOpen && dialog is not null)
            {
                dialog.CloseFromViewModel();
                dialog = null;
            }
        };
    }

    /// <summary>
    /// Builds the Avalonia TrayIcon (Windows: native tray, Linux: StatusNotifierItem —
    /// KDE honors it) with the Phase 1 menu: Show Widget / Open Maximized View / Quit.
    /// Any failure (no tray host on this DE) is logged, never fatal. Returns the icon
    /// (or null when the tray is unavailable) so the §5.4 Audio→TODO indicator can swap
    /// its Icon/ToolTipText later.
    /// </summary>
    private TrayIcon? CreateTrayIcon(TrayController tray)
    {
        try
        {
            // Static AssetLoader helper (Avalonia.Platform) — avoids the AvaloniaLocator
            // name-resolution pitfall when 'using Avalonia.Platform' is in scope.
            _trayBaseIcon = LoadTrayIcon("Assets/eva-tray.png");
            _trayListeningIcon = LoadTrayIcon("Assets/eva-tray-rec.png") ?? _trayBaseIcon;

            var trayIcon = new TrayIcon
            {
                Icon = _trayBaseIcon,
                ToolTipText = Strings.Get("tray.tooltip"),
                // Click on the icon itself (Windows + some Linux DEs) restores the widget.
                Command = tray.ShowWidgetCommand,
                Menu = new NativeMenu(),
            };

            trayIcon.Menu.Items.Add(new NativeMenuItem(Strings.Get("tray.showWidget"))
            {
                Command = tray.ShowWidgetCommand,
            });
            trayIcon.Menu.Items.Add(new NativeMenuItem(Strings.Get("tray.openMaximized"))
            {
                Command = tray.OpenMaximizedViewCommand,
            });
            trayIcon.Menu.Items.Add(new NativeMenuItemSeparator());
            trayIcon.Menu.Items.Add(new NativeMenuItem(Strings.Get("tray.quit"))
            {
                Command = tray.QuitCommand,
            });

            TrayIcon.SetIcons(this, new TrayIcons { trayIcon });
            return trayIcon;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Eva.Shell] tray icon unavailable: {ex.Message}");
            return null;
        }
    }

    private static WindowIcon? LoadTrayIcon(string assetPath)
    {
        try
        {
            var stream = Avalonia.Platform.AssetLoader.Open(
                new Uri($"avares://Eva.Shell/{assetPath}"));
            return new WindowIcon(stream);
        }
        catch (Exception assetEx)
        {
            System.Diagnostics.Debug.WriteLine($"[Eva.Shell] tray icon asset missing: {assetEx.Message}");
            return null;
        }
    }

    /// <summary>§5.4: swaps the tray icon/tooltip between idle and the red-dot
    /// "Audio→TODO listening" state (called on the UI thread).</summary>
    private void UpdateTrayListeningIndicator(TrayIcon trayIcon, bool listening)
    {
        try
        {
            trayIcon.Icon = listening ? _trayListeningIcon : _trayBaseIcon;
            trayIcon.ToolTipText = Strings.Get(
                listening ? "tray.tooltip.listening" : "tray.tooltip");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Eva.Shell] tray indicator update failed: {ex.Message}");
        }
    }
}
