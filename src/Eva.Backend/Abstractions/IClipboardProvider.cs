namespace Eva.Backend.Abstractions;

/// <summary>
/// Clipboard sink for the <c>text.copy</c> action handler (§6.8). The backend is
/// headless, so the production implementation shells out to the desktop clipboard
/// tool (Wayland <c>wl-copy</c> → X11 <c>xclip</c> fallback on Linux); tests inject a
/// fake and Windows (Phase 7/8) swaps in its own implementation — the handler only
/// ever sees this interface.
/// </summary>
public interface IClipboardProvider
{
    /// <summary>
    /// Puts <paramref name="text"/> on the system clipboard. Returns a failed
    /// <see cref="ActionOutcome"/> (never throws) when no tool is available, the
    /// tool fails or the copy times out — the registry/log the outcome back onto
    /// the todo either way.
    /// </summary>
    Task<ActionOutcome> CopyAsync(string text, CancellationToken ct = default);
}
