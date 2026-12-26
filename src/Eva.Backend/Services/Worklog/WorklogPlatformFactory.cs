using Eva.Backend.Abstractions;
using Eva.Backend.Services.Capture.Windows;
using Eva.Backend.Services.Vision;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Worklog;

/// <summary>
/// The three worklog platform seams as one resolved unit (Program.cs registers the
/// members individually; tests assert the whole). <see cref="Description"/> is a
/// one-line human summary for the startup log ("what did this box get?").
/// </summary>
public sealed record WorklogPlatform(
    IForegroundWindowProvider Foreground,
    IIdleDetector Idle,
    IWorklogCaptureProbe Environment,
    string Description);

/// <summary>
/// Selects the worklog platform implementations from the OS session (binding:
/// Phases 0–6 are Linux — the Windows natives stay Phase 8 behind the same
/// §7 interfaces, §14 platform discipline):
///
/// <list type="bullet">
///   <item><b>Linux/X11</b> — real stage 0 (<see cref="X11ForegroundWindowProvider"/>),
///     real idle gate (<see cref="LinuxIdleDetector"/> over the ScreenSaver D-Bus
///     service), honest environment (<see cref="LinuxWorklogEnvironment"/>).</item>
///   <item><b>Linux/Wayland</b> — stage 0 is unavailable BY DESIGN (§6.2): a
///     <see cref="DegradedForegroundWindowProvider"/> plus the same idle gate and an
///     environment that reports the portal situation visibly.</item>
///   <item><b>Linux/unknown</b> — same degraded shape as Wayland (no window system to
///     query).</item>
///   <item><b>Windows</b> — user32 foreground window, GetLastInputInfo/session-lock idle,
///     WGC foreground-window snapshot. The opt-in <c>worklog:e2e</c> seam (QA harness
///     only) supplies a synthetic window and takes no screenshots.</item>
/// </list>
///
/// Everything stays model-free by default (§13): no platform seam spawns a model, and
/// the idle/capture degradations only ever SUPPRESS work — they never invent it.
/// The session type is injectable for tests; the default resolves it at startup.
/// </summary>
public static class WorklogPlatformFactory
{
    public static WorklogPlatform Create(
        IConfiguration configuration,
        ILogger? logger = null,
        string? sessionType = null,
        IScreenCaptureProvider? screen = null)
    {
        var log = logger ?? NullLogger.Instance;
        var options = WorklogOptions.Bind(configuration);
        var session = sessionType ?? WorklogSessionType.Detect();

        if (OperatingSystem.IsWindows())
        {
            if (string.Equals(configuration["worklog:e2e:enabled"], "true", StringComparison.OrdinalIgnoreCase))
            {
                log.LogWarning("worklog:e2e is ON — stage 0 reports a SYNTHETIC window (test seam, not for real use)");
                return new WorklogPlatform(
                    new FakeForegroundWindowProvider
                    {
                        Context = (configuration["worklog:e2e:windowTitle"], configuration["worklog:e2e:processName"]),
                    },
                    new FakeIdleDetector(),
                    new FakeWorklogCaptureProbe
                    {
                        SessionType = WorklogSessionType.Windows,
                        Reason = "worklog:e2e test seam — no screenshots are taken",
                    },
                    "windows-e2e");
            }

            var vision = VisionOptions.Bind(configuration);
            var reason =
                !WgcCapture.IsSupported ? WindowsWorklogCaptureProbe.UnsupportedReason
                : options.Stage1CaptureConfigured && !options.Stage1Capture ? WindowsWorklogCaptureProbe.Stage1OffReason
                : !(vision.UseLocalVisionOnly || vision.BackgroundEnabled) ? WindowsWorklogCaptureProbe.VisionOffReason
                : null;
            log.LogInformation(
                "Worklog platform: Windows stage 0 (user32), idle via GetLastInputInfo/session lock (threshold {Idle}s), stage 1: {Stage1}",
                options.IdleAfterSeconds, reason ?? "WGC foreground-window snapshot");
            return new WorklogPlatform(
                new WindowsForegroundWindowProvider(),
                WindowsIdleDetector.Create(options.IdleAfterSeconds),
                new WindowsWorklogCaptureProbe(
                    screen ?? new WindowsScreenCaptureProvider(log), reason, vision.MaxLongEdge, log),
                "windows");
        }

        var environment = new LinuxWorklogEnvironment(session, options.Stage1Capture, logger: log);

        var idle = new LinuxIdleDetector(new DbusScreenSaverActivitySource(), options.IdleAfterSeconds, log);

        if (session == WorklogSessionType.X11)
        {
            var foreground = new X11ForegroundWindowProvider(log);
            log.LogInformation(
                "Worklog platform: X11 stage 0 (window titles via libX11), idle via ScreenSaver D-Bus (threshold {Idle}s), stage-1 auto capture {Stage1}",
                options.IdleAfterSeconds,
                options.Stage1Capture ? "enabled (Worklog:Stage1Capture)" : "off (Worklog:Stage1Capture=false — " + LinuxWorklogEnvironment.X11Stage1OffReason + ")");
            return new WorklogPlatform(foreground, idle, environment, "linux-x11");
        }

        // Wayland (and unknown): stage 0 is unavailable by design / unqueryable —
        // degrade visibly instead of faking window contexts (§6.2, §13 honesty).
        var degraded = new DegradedForegroundWindowProvider(session, log);
        log.LogInformation(
            "Worklog platform: {Session} session — stage 0 degraded (§6.2), idle via ScreenSaver D-Bus (threshold {Idle}s), environment: {Reason}",
            session, options.IdleAfterSeconds, environment.Reason);
        return new WorklogPlatform(degraded, idle, environment, $"linux-{session}");
    }
}
