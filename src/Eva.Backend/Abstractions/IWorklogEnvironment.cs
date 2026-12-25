namespace Eva.Backend.Abstractions;

/// <summary>One reading of the foreground window. <see cref="Handle"/> is opaque (0 where the
/// platform has none); <see cref="IsOwn"/> marks Eva's own windows.</summary>
public sealed record ForegroundWindow(nint Handle, string? Title, string? ProcessName, bool IsOwn = false);

/// <summary>
/// Stage-0 window context WITHOUT a snapshot: the foreground window's title and process
/// name (§6.1). The rule engine evaluates these strings; they ARE persisted (window
/// titles/processes are the privacy-friendlier primary source, §9). Platform
/// implementations (X11 P/Invoke, user32.dll) arrive with the platform unit — a
/// settable in-memory fake is registered by default so everything runs model-free (§13).
/// </summary>
public interface IForegroundWindowProvider
{
    /// <summary>
    /// Gets the current foreground window context. Returns false when no context is
    /// available (locked screen, degraded Wayland session, fake without a context) —
    /// the pipeline then falls through to stage 1 or skips the tick.
    /// </summary>
    bool TryGetForeground(out string? windowTitle, out string? processName);

    /// <summary>The same context as one value, including the handle for a bound snapshot.</summary>
    ForegroundWindow? Read() =>
        TryGetForeground(out var title, out var process) ? new ForegroundWindow(0, title, process) : null;
}

/// <summary>
/// Idle detection gate (§6.1: a tick runs only while the user is NOT idle). The toggle
/// remains the authoritative recording signal (§5.4) — this seam only gates ticks.
/// The platform unit implements the real detector (GetLastInputInfo / XScreenSaver);
/// the default fake reports "not idle" so the pipeline is testable without input hooks.
///
/// Wave 3a (CR 2026-12-25): <see cref="TryGetIdleMilliseconds"/> exposes the RAW idle
/// reading so the §6.1 inactivity sampler can apply its OWN (lower) threshold
/// (<c>Worklog:InactivityThresholdSeconds</c>, default 120 s) instead of the tick
/// gate's threshold — the default implementation reports "unavailable" so a detector
/// that only knows the boolean degrades honestly (no inactivity entries, no fakes).
/// </summary>
public interface IIdleDetector
{
    /// <summary>True while no user input was detected for the idle threshold.</summary>
    bool IsIdle { get; }

    /// <summary>
    /// Milliseconds since the last user activity, or <c>null</c> when the source is
    /// unavailable (no idle source, probe failed, session locked on platforms where
    /// that is not measurable). Consumers must treat null as "unknown" — never as
    /// idle, never as active (§6.1 honesty: degradations suppress work, they never
    /// invent it).
    /// </summary>
    long? TryGetIdleMilliseconds() => null;
}

/// <summary>
/// Degraded-state visibility for the worklog pipeline (§6.2 / Phase-4 item 4): whether
/// automatic capture works on this machine and why not. Surfaced through GET /api/state
/// so the UI can show the degraded state visibly; the pipeline reads
/// <see cref="CaptureAvailable"/> to decide whether stage 1 may run.
/// </summary>
public interface IWorklogEnvironment
{
    /// <summary>True when an automatic screen capture is possible right now.</summary>
    bool CaptureAvailable { get; }

    /// <summary>Human-readable reason when <see cref="CaptureAvailable"/> is false.</summary>
    string? Reason { get; }

    /// <summary>Session type: "x11", "wayland", "windows" or "unknown" (XDG_SESSION_TYPE).</summary>
    string SessionType { get; }
}

/// <summary>
/// Capture-capability probe for worklog stage 1 (§6.1): extends <see cref="IWorklogEnvironment"/>
/// with the actual RAM-only snapshot used for VLM classification. Snapshot bytes exist in
/// RAM for the current classification only and are NEVER persisted (§6.1/§9 privacy).
/// The default fake reports unavailable on the Linux dev box (XGetImage is broken there —
/// spike/REPORT.md); the platform unit swaps in the real probe (WGC / PipeWire portal /
/// XFixes) in a later unit.
/// </summary>
public interface IWorklogCaptureProbe : IWorklogEnvironment
{
    /// <summary>
    /// Captures one snapshot for stage-1 classification. Returns null when the capture
    /// failed transiently (the tick then records nothing — the loop must survive).
    /// </summary>
    Task<ImageInput?> TryCaptureSnapshotAsync(CancellationToken ct = default);

    /// <summary>Snapshot bound to the window read in stage 0.</summary>
    Task<ImageInput?> TryCaptureSnapshotAsync(ForegroundWindow? window, CancellationToken ct = default) =>
        TryCaptureSnapshotAsync(ct);
}
