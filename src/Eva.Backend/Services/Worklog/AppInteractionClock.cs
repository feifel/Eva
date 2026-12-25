namespace Eva.Backend.Services.Worklog;

/// <summary>
/// The §6.1 app-interaction clock (Wave 3a, CR 2026-12-25): tracks when the user last
/// interacted with EVA itself (chat send, request transition, todo/wiki edit, capture,
/// worklog manual add, settings change …). Producers: <see cref="WorklogInteractionLogger"/>
/// (every logged interaction — caller side, so the timestamp is the moment of the
/// action, not of the queued vault write) and manual worklog adds. Deliberately NOT
/// the stage-0 activity tick (lead-approved resolution, Wave 3a review): §6.1 defines
/// idle-capture as "active at OS level but not interacted with THE APP" — working in
/// another app IS the app-idle state the capture exists for; a tick touch would defeat
/// both the spec and the E2E timing. The consumer is <see cref="WorklogIdleCaptureService"/>:
/// the "active at OS level but idle in the app for 10 minutes" rule (§6.1).
///
/// Starts at the SERVICE CONSTRUCTION TIME (the app-startup moment, lead decision
/// Wave 3a) — NOT <see cref="DateTimeOffset.MinValue"/>. An `idle-capture` entry must
/// represent genuine no-interaction duration, not "since the epoch": starting at the
/// epoch would fire an entry on the very first scan tick after every startup (an entry
/// flood, not time tracking). The E2E seam still fires after <c>E2eAfterSeconds</c>
/// (5 s) from startup, so harness behavior is preserved.
/// </summary>
public sealed class AppInteractionClock
{
    private readonly Func<DateTimeOffset> _now;
    private readonly object _gate = new();
    private DateTimeOffset _lastInteractionUtc;

    /// <param name="now">The clock used for <see cref="Touch"/> and the initial
    /// (startup) timestamp (tests inject a controllable one; production defaults to
    /// UTC now). The clock starts at the construction-time reading of this clock.</param>
    public AppInteractionClock(Func<DateTimeOffset>? now = null)
    {
        _now = now ?? (() => DateTimeOffset.UtcNow);
        lock (_gate)
            _lastInteractionUtc = _now(); // startup moment — genuine no-interaction baseline
    }

    /// <summary>The last interaction timestamp (the startup moment before any interaction).</summary>
    public DateTimeOffset LastInteractionUtc
    {
        get { lock (_gate) return _lastInteractionUtc; }
    }

    /// <summary>Records an interaction NOW (caller side — cheap, lock only).</summary>
    public void Touch()
    {
        lock (_gate)
            _lastInteractionUtc = _now();
    }

    /// <summary>Records an interaction AT <paramref name="at"/> — the idle-capture
    /// service resets the clock to ITS clock after a capture so a fake test clock and
    /// the clock stay consistent.</summary>
    public void ResetTo(DateTimeOffset at)
    {
        lock (_gate)
            _lastInteractionUtc = at;
    }

    /// <summary>The elapsed time since the last interaction (since the startup moment
    /// before the first interaction).</summary>
    public TimeSpan SinceLastInteraction(DateTimeOffset now)
    {
        lock (_gate)
            return now - _lastInteractionUtc;
    }
}
