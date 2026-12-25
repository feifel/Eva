using Eva.Backend.Abstractions;

namespace Eva.Backend.Services.Worklog;

/// <summary>
/// In-memory stage-0 context (§13 MockProvider discipline): the default registration
/// so the pipeline runs model-free. Tests and demos set <see cref="Context"/> directly;
/// the platform unit swaps in the real X11/user32 provider later. The default context
/// is deterministic and clearly fake — with no matching <c>Worklog:Rules</c> configured
/// it produces no entries (honest degradation, not invented data).
/// </summary>
public sealed class FakeForegroundWindowProvider : IForegroundWindowProvider
{
    public (string? Title, string? Process)? Context { get; set; } = ("Eva (fake foreground)", "eva-fake");

    public bool TryGetForeground(out string? windowTitle, out string? processName)
    {
        if (Context is { } context)
        {
            windowTitle = context.Title;
            processName = context.Process;
            return true;
        }

        windowTitle = null;
        processName = null;
        return false;
    }
}

/// <summary>
/// Idle gate fake (§13): reports "not idle" by default so ticks are never suppressed in
/// tests/demos; tests flip <see cref="IsIdle"/> to exercise the gating. The platform
/// unit implements the real detector later.
///
/// Wave 3a: <see cref="IdleMilliseconds"/> backs the raw §6.1 inactivity reading —
/// null (default) = unavailable, so the inactivity sampler degrades honestly in every
/// test that does not opt in; tests that exercise inactivity set it explicitly.
/// </summary>
public sealed class FakeIdleDetector : IIdleDetector
{
    public bool IsIdle { get; set; }

    /// <summary>Raw idle milliseconds for the §6.1 inactivity sampler (null = unavailable).</summary>
    public long? IdleMilliseconds { get; set; }

    public long? TryGetIdleMilliseconds() => IdleMilliseconds;
}

/// <summary>
/// Default worklog environment/capture probe (§13 + §6.2): on the Linux dev box the
/// automatic capture path is UNAVAILABLE (X11 XGetImage is broken here — spike/REPORT.md;
/// Wayland blocks global capture by design), so stage 1 auto-classification is skipped
/// and the degraded state is surfaced through GET /api/state. <see cref="SessionType"/>
/// reads XDG_SESSION_TYPE at construction (informational for the UI); the platform unit
/// replaces this with the real probe (WGC / PipeWire portal / XFixes) in a later unit.
/// </summary>
public sealed class FakeWorklogCaptureProbe : IWorklogCaptureProbe
{
    public const string DefaultReason =
        "X11 XGetImage unavailable — stage 1 auto capture skipped";

    public bool CaptureAvailable { get; set; }
    public string? Reason { get; init; } = DefaultReason;
    public string SessionType { get; init; } = ResolveSessionType();

    /// <summary>Optional synthetic snapshot for stage-1 tests (never persisted, §6.1).</summary>
    public Func<CancellationToken, Task<ImageInput?>>? SnapshotFactory { get; set; }

    public Task<ImageInput?> TryCaptureSnapshotAsync(CancellationToken ct = default) =>
        SnapshotFactory is null
            ? Task.FromResult<ImageInput?>(null)
            : SnapshotFactory(ct);

    private static string ResolveSessionType()
    {
        if (OperatingSystem.IsWindows())
            return "windows";

        var session = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE");
        return string.IsNullOrWhiteSpace(session) ? "unknown" : session.Trim().ToLowerInvariant();
    }
}
