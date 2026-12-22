namespace Eva.Backend.Abstractions;

/// <summary>
/// URL opener for the <c>url.open</c> action handler (§6.8). Linux spawns the
/// desktop default browser (<c>xdg-open</c>) via an ARGUMENT-ARRAY process launch —
/// never a shell string, never <c>UseShellExecute</c> interpolation (§9). Scheme
/// restriction (http/https only) is enforced by the handler BEFORE the opener is
/// reached; the opener re-checks as defense in depth. Windows (Phase 7/8) swaps in
/// its own implementation behind this interface.
/// </summary>
public interface IUrlOpener
{
    /// <summary>
    /// Opens <paramref name="url"/> in the desktop default handler. Returns a failed
    /// <see cref="ActionOutcome"/> (never throws) for non-http(s) schemes, missing
    /// tools or launch failures.
    /// </summary>
    Task<ActionOutcome> OpenAsync(string url, CancellationToken ct = default);
}
