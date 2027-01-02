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

    /// <summary>Tray icon (base variant). Loaded once at startup; the menu rides
    /// TrayIcon.Menu — the same StatusNotifierItem updates on KDE/GNOME and the native
    /// tray on Windows. (§5.4: while ● record or ◎ bullseye is live the tray swaps to
    /// the red-dot variant — the OS also shows mic-in-use.)</summary>
    private WindowIcon? _trayBaseIcon;
    private WindowIcon? _trayRecIcon;
    private TrayIcon? _trayIcon;

    public App(IServiceProvider services) => _services = services;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // ✕ minimizes the widget to the taskbar (Wave 13, Teams-style — the user's
            // 2027-01-02 request). Hide-to-tray is gone with the old ✕ (review m5:
            // removed as dead code); the tray menu is Show / Open Maximized / Quit,
            // and only Quit ends the process (ShutdownMode.OnExplicitShutdown).
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            var config = _services.GetRequiredService<ShellConfig>();
            Strings.Load(config.Language);

            var tray = _services.GetRequiredService<TrayController>();

            // -- Tray (programmatic; see App.axaml comment for why) ----------------------
            var trayIcon = CreateTrayIcon(tray);
            _trayIcon = trayIcon;

            // -- Widget -------------------------------------------------------------------
            var viewModel = _services.GetRequiredService<WidgetViewModel>();

            // §5.4 recording indicator: tray swaps to the red-dot variant while ● record
            // or ◎ bullseye is live (both come from the backend — the shell never guesses).
            _trayRecIcon = LoadTrayIcon("Assets/eva-tray-rec.png");
            viewModel.PropertyChanged += (_, e) =>
            {
                if ((e.PropertyName is nameof(WidgetViewModel.IsRecording)
                      or nameof(WidgetViewModel.BullseyeActive)) && _trayIcon is not null)
                {
                    _trayIcon.Icon = viewModel.IsRecording || viewModel.BullseyeActive
                        ? _trayRecIcon ?? _trayBaseIcon
                        : _trayBaseIcon;
                }
            };

            var window = new WidgetView { DataContext = viewModel };
            // State classes (recording / transcribed cues) are assigned explicitly —
            // see WidgetView.BindStateClasses for why the dotted class binding is not
            // used on Avalonia 11.3.24.
            window.BindStateClasses(viewModel);
            tray.AttachWindow(window);
            desktop.MainWindow = window;

            // §16 Wave 10: bottom-right of the primary work area at every startup — no
            // position persistence. The WM can settle a fresh frameless window elsewhere
            // on first map (KWin observed parking it off-screen), so the placement is
            // re-asserted once after the window is up; every later Show() (tray restore)
            // re-places through the same Opened hook.
            WidgetPlacement.PlaceBottomRight(window);
            var placementReasserted = false;
            window.Opened += (_, _) =>
            {
                WidgetPlacement.PlaceBottomRight(window);
                if (placementReasserted)
                    return;
                placementReasserted = true;
                Dispatcher.UIThread.Post(async () =>
                {
                    await Task.Delay(300);
                    if (window.IsVisible)
                        WidgetPlacement.PlaceBottomRight(window);
                }, DispatcherPriority.Background);
            };

            window.Show();

            // -- Response flyout (§5.1) — anchored next to the widget ----------------------
            _services.GetRequiredService<FlyoutController>().AttachWindow(window);

            // -- ▾ actions menu (Wave 11 Path B): a dedicated borderless Topmost window
            // that can grow LARGER than the widget; shown/hidden from IsActionsOpen,
            // positioned from the ▾ button, closed on toggle / action click / Escape /
            // ✕ minimize / outside-click. Created lazily on first open.
            _ = new ActionsMenuController(viewModel, window, window.ActionsButton);

            // -- 📎 / + / ⚙ owner-child popups ------------------------------------------
            _ = new WidgetPopupController(viewModel, window, window.AttachmentsButton,
                WidgetPopupKind.Attachments, nameof(WidgetViewModel.IsAttachmentsOpen),
                () => viewModel.IsAttachmentsOpen, value => viewModel.IsAttachmentsOpen = value);
            _ = new WidgetPopupController(viewModel, window, window.AddButton,
                WidgetPopupKind.Add, nameof(WidgetViewModel.IsAddMenuOpen),
                () => viewModel.IsAddMenuOpen, value => viewModel.IsAddMenuOpen = value);
            _ = new WidgetPopupController(viewModel, window, window.SettingsButton,
                WidgetPopupKind.Settings, nameof(WidgetViewModel.IsSettingsOpen),
                () => viewModel.IsSettingsOpen, value => viewModel.IsSettingsOpen = value);

            // -- Wave-14 follow-up: the three former in-widget overlay cards ----------
            // Prompts / cache / worklog-confirm — dedicated owner-child windows (the
            // 118-DIP widget cannot host them; the dim layer's arrange rect measured
            // 0x0). No in-widget trigger button: they are opened from the +/▾ menu
            // items and close via Escape / ring press / outside-click / the action.
            _ = new WidgetPopupController(viewModel, window, null,
                WidgetPopupKind.Prompts, nameof(WidgetViewModel.IsPromptsOpen),
                () => viewModel.IsPromptsOpen, value => viewModel.IsPromptsOpen = value);
            _ = new WidgetPopupController(viewModel, window, null,
                WidgetPopupKind.Cache, nameof(WidgetViewModel.IsCacheOpen),
                () => viewModel.IsCacheOpen, value => viewModel.IsCacheOpen = value);
            _ = new WidgetPopupController(viewModel, window, null,
                WidgetPopupKind.WorklogConfirm, nameof(WidgetViewModel.IsWorklogConfirmOpen),
                () => viewModel.IsWorklogConfirmOpen, value => viewModel.IsWorklogConfirmOpen = value);

            ShowTokenDialogWhenAsked(_services.GetRequiredService<TokenPromptViewModel>());

            // -- State polling (GET /api/state, ~5 s; offline-safe) ----------------------
            var statePolling = _services.GetRequiredService<StatePollingService>();
            statePolling.Start();
            desktop.ShutdownRequested += (_, _) => statePolling.Dispose();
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
    /// Any failure (no tray host on this DE) is logged, never fatal.
    /// </summary>
    private TrayIcon? CreateTrayIcon(TrayController tray)
    {
        try
        {
            // Static AssetLoader helper (Avalonia.Platform) — avoids the AvaloniaLocator
            // name-resolution pitfall when 'using Avalonia.Platform' is in scope.
            _trayBaseIcon = LoadTrayIcon("Assets/eva-tray.png");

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
}
