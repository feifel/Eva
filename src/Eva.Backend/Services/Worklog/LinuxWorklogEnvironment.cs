using Eva.Backend.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Worklog;

/// <summary>
/// Session-type detection (§6.2: "Session type is detected at startup (XDG_SESSION_TYPE)").
/// Primary source: <c>XDG_SESSION_TYPE</c>; fallbacks for stripped environments:
/// <c>DISPLAY</c> set → x11, <c>WAYLAND_DISPLAY</c> set → wayland, else unknown.
/// The env getter is injectable for unit tests.
/// </summary>
public static class WorklogSessionType
{
    public const string X11 = "x11";
    public const string Wayland = "wayland";
    public const string Windows = "windows";
    public const string Unknown = "unknown";

    public static string Detect(Func<string, string?>? getEnvironmentVariable = null)
    {
        getEnvironmentVariable ??= Environment.GetEnvironmentVariable;

        if (OperatingSystem.IsWindows())
            return Windows;

        var session = getEnvironmentVariable("XDG_SESSION_TYPE");
        if (!string.IsNullOrWhiteSpace(session))
            return session.Trim().ToLowerInvariant();

        if (!string.IsNullOrWhiteSpace(getEnvironmentVariable("DISPLAY")))
            return X11;

        if (!string.IsNullOrWhiteSpace(getEnvironmentVariable("WAYLAND_DISPLAY")))
            return Wayland;

        return Unknown;
    }
}

/// <summary>
/// The real worklog environment on Linux (§6.2 / Phase-4 item 4): the session type is
/// resolved at startup and the automatic-capture capability is reported HONESTLY so the
/// degraded state is visible through GET /api/state (never silently drift).
///
/// CaptureAvailable logic (binding):
/// <list type="bullet">
///   <item><b>x11</b> — stage 0 (window titles/process via libX11) WORKS; stage-1
///     auto-capture is UNAVAILABLE by default: XGetImage is broken on this machine
///     class (Phase-0 spike finding, spike/REPORT.md) → reason
///     <see cref="X11Stage1OffReason"/>. <c>Worklog:Stage1Capture</c> (default false)
///     flips the flag where capture is known to work (a future fix, or the Windows WGC
///     port in Phase 8) — the seam then reports available while the snapshot call
///     stays an honest null (logged once).</item>
///   <item><b>wayland</b> — global window enumeration AND framebuffer access are
///     blocked by design (§6.2). Without the PipeWire ScreenCast portal:
///     <see cref="WaylandNoPortalReason"/>. With the portal present: still unavailable
///     in Phase 4 — the portal capture implementation is out of this phase's scope
///     (<see cref="WaylandPortalReason"/>).</item>
///   <item><b>unknown</b> — <see cref="UnknownSessionReason"/>.</item>
/// </list>
///
/// Stage 0 degradation is per-session: on wayland/unknown the platform factory registers
/// <see cref="DegradedForegroundWindowProvider"/> (always-false) instead of the X11
/// provider — window titles simply do not exist there by design.
/// </summary>
public sealed class LinuxWorklogEnvironment : IWorklogCaptureProbe
{
    public const string WaylandNoPortalReason =
        "Wayland session without PipeWire ScreenCast portal — stage 0/1 unavailable (§6.2)";

    public const string WaylandPortalReason =
        "Wayland session — PipeWire ScreenCast portal capture not implemented yet (Phase 4 scope); stage 0/1 unavailable";

    public const string X11Stage1OffReason =
        "X11 auto snapshot unverified/broken on this setup (XGetImage, spike/REPORT.md) — manual screenshot path only";

    public const string UnknownSessionReason =
        "Unknown session type — window enumeration and auto capture unavailable";

    private const string PortalServiceName = "org.freedesktop.portal.Desktop";

    private readonly string _sessionType;
    private readonly bool _stage1Capture;
    private readonly Func<bool> _portalProbe;
    private readonly ILogger _logger;

    private bool? _portalPresent; // lazy-cached: one D-Bus probe per process
    private bool _stage1NullLogged;

    public LinuxWorklogEnvironment(
        string sessionType,
        bool stage1Capture,
        Func<bool>? portalProbe = null,
        ILogger? logger = null)
    {
        _sessionType = sessionType;
        _stage1Capture = stage1Capture;
        _portalProbe = portalProbe ?? DefaultPortalProbe;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <inheritdoc/>
    public string SessionType => _sessionType;

    /// <inheritdoc/>
    public bool CaptureAvailable =>
        _sessionType == WorklogSessionType.X11 && _stage1Capture;

    /// <inheritdoc/>
    public string? Reason
    {
        get
        {
            if (CaptureAvailable)
                return null;

            return _sessionType switch
            {
                WorklogSessionType.X11 => X11Stage1OffReason,
                WorklogSessionType.Wayland => PortalPresent ? WaylandPortalReason : WaylandNoPortalReason,
                _ => UnknownSessionReason,
            };
        }
    }

    /// <summary>True when the session bus exposes the xdg-desktop-portal service.</summary>
    private bool PortalPresent => _portalPresent ??= _portalProbe();

    /// <inheritdoc/>
    public Task<ImageInput?> TryCaptureSnapshotAsync(CancellationToken ct = default)
    {
        // The stage-1 snapshot seam is intentionally unimplemented on this platform
        // unit: XGetImage is broken on this machine class (spike/REPORT.md) and the
        // Wayland pixel path is the PipeWire portal (Phase 4 scope: detection + honest
        // degradation only). When Worklog:Stage1Capture is enabled — an assertion by
        // the operator that capture works here — the pipeline may attempt a snapshot
        // and honestly receives null (logged once, never per tick).
        if (CaptureAvailable && !_stage1NullLogged)
        {
            _stage1NullLogged = true;
            _logger.LogWarning(
                "Worklog:Stage1Capture is enabled but the X11 snapshot path is unimplemented (XGetImage broken on this machine class — spike/REPORT.md); stage-1 ticks will capture nothing");
        }

        return Task.FromResult<ImageInput?>(null);
    }

    /// <summary>Default portal probe: does the session bus know org.freedesktop.portal.Desktop?</summary>
    private static bool DefaultPortalProbe()
    {
        var (exitCode, stdout) = DbusSubprocess.Run(
            "qdbus",
            ["org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus.ListNames"],
            TimeSpan.FromSeconds(2));
        return exitCode == 0 && stdout.Contains(PortalServiceName, StringComparison.Ordinal);
    }
}

/// <summary>
/// Stage-0 context that is UNAVAILABLE by design (§6.2): Wayland blocks global window
/// enumeration (and unknown sessions have no window system to query). Always reports
/// no context — the pipeline stage 0 then no-ops and the environment's
/// <see cref="IWorklogEnvironment.Reason"/> makes the degradation visible.
/// </summary>
public sealed class DegradedForegroundWindowProvider : IForegroundWindowProvider
{
    private readonly string _sessionType;
    private readonly ILogger _logger;
    private bool _logged;

    public DegradedForegroundWindowProvider(string sessionType, ILogger? logger = null)
    {
        _sessionType = sessionType;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <inheritdoc/>
    public bool TryGetForeground(out string? windowTitle, out string? processName)
    {
        windowTitle = null;
        processName = null;

        if (!_logged)
        {
            _logged = true;
            _logger.LogInformation(
                "Stage-0 window enumeration unavailable on '{SessionType}' ({Reason}) — worklog stage 0 degrades per §6.2",
                _sessionType,
                _sessionType == WorklogSessionType.Wayland
                    ? "Wayland blocks global window enumeration by design"
                    : _sessionType == WorklogSessionType.Windows
                        ? "the Windows provider lands in Phase 8"
                        : "no window system to query");
        }

        return false;
    }
}
