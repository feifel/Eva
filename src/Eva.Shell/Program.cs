using Avalonia;
using Eva.Shell.Services;
using Eva.Shell.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Eva.Shell;

/// <summary>
/// Entry point. DI: a plain Microsoft.Extensions.DependencyInjection container is
/// built here and handed to the Avalonia <see cref="App"/> via the Configure factory —
/// the shell stays a thin client (all state via REST, all commands via REST).
/// </summary>
public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        var config = ShellConfig.Resolve();

        var services = new ServiceCollection();
        services.AddSingleton(config);
        services.AddHttpClient<IStateApiClient, StateApiClient>(client =>
        {
            client.BaseAddress = config.BaseUrl;
            client.Timeout = TimeSpan.FromSeconds(4);
        });
        // Chat streaming: long-lived SSE turns (real providers can stream for minutes).
        services.AddHttpClient<IChatApiClient, ChatApiClient>(client =>
        {
            client.BaseAddress = config.BaseUrl;
            client.Timeout = TimeSpan.FromMinutes(10);
        });
        // Wave 4 (§5.2/§5.4): the RAM attachment list, ● record and ◎ bullseye.
        services.AddHttpClient<IAttachmentApiClient, AttachmentApiClient>(client =>
        {
            client.BaseAddress = config.BaseUrl;
            client.Timeout = TimeSpan.FromMinutes(2);
        });
        // ▾ actions + icon row: counts, refine, todo/worklog quick-add, read-aloud.
        // Refine runs a bounded LLM call; speak streams TTS playback — generous budgets.
        services.AddHttpClient<IWidgetActionsApiClient, WidgetActionsApiClient>(client =>
        {
            client.BaseAddress = config.BaseUrl;
            client.Timeout = TimeSpan.FromMinutes(5);
        });
        // Wave 10 (§5.2): 🎤 Talk (record → STT → transcript into the prompt) and
        // ▾ "Speech to text" (on-demand STT of an audio attachment). STT lazy-starts
        // the sidecar — the first call can take seconds — generous budget like actions.
        services.AddHttpClient<IVoiceApiClient, VoiceApiClient>(client =>
        {
            client.BaseAddress = config.BaseUrl;
            client.Timeout = TimeSpan.FromMinutes(5);
        });
        // Temporary M365 test-token dialog (inactive unless the backend reports the mode).
        services.AddHttpClient<IM365TokenApiClient, M365TokenApiClient>(client =>
        {
            client.BaseAddress = config.BaseUrl;
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddSingleton<TokenPromptViewModel>();
        services.AddSingleton<M365TokenEvents>();
        services.AddSingleton<IBrowserLauncher, BrowserLauncher>();
        services.AddSingleton<IClipboardService, ClipboardService>();
        // §5.2 Partial Screenshot: the region-select overlay (standalone Topmost windows,
        // one per screen — the VM hides/restores Eva's windows around the backend capture).
        services.AddSingleton<IRegionSelector, Views.Overlays.RegionSelector>();
        services.AddSingleton<TrayController>();
        // TrayController implements IWindowActions — expose the SAME singleton under
        // both identities so WidgetViewModel and App share one window controller.
        services.AddSingleton<IWindowActions>(sp => sp.GetRequiredService<TrayController>());
        // Response flyout (§5.1) — one controller owns the window; the widget and the
        // tray talk to it through the Avalonia-free IChatFlyout interface.
        services.AddSingleton<FlyoutController>();
        services.AddSingleton<IChatFlyout>(sp => sp.GetRequiredService<FlyoutController>());
        services.AddSingleton<WidgetViewModel>();
        services.AddSingleton<StatePollingService>();

        var provider = services.BuildServiceProvider();

        BuildAvaloniaApp(provider).StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp(IServiceProvider services) =>
        AppBuilder
            .Configure(() => new App(services))
            .UsePlatformDetect()
            .With(new X11PlatformOptions
            {
                // Linux/X11 only (ignored on Windows/macOS by UsePlatformDetect):
                // force CPU software rendering. On this NVIDIA/KWin dev-box the GLX
                // backend initialises but then segfaults inside libSkiaSharp when it
                // actually draws (the default [Glx, Software] fallback never kicks in
                // because Glx "succeeds" at init). Software rendering is plenty for the
                // compact §5.1 widget (400×118 default = min height, 380 min width —
                // 118 mirrors WidgetView.WidgetMinHeightDip, the single source of truth;
                // content-hugging height, prompt area = button-cluster height) and is the stable
                // path. Revisit with Glx-first + a
                // GlxRendererBlacklist entry once the GPU renderer string is known.
                RenderingMode = new[] { X11RenderingMode.Software },
            })
            .LogToTrace();
}
