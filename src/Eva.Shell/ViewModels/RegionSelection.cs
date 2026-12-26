namespace Eva.Shell.ViewModels;

/// <summary>A selected rectangle in PHYSICAL virtual-desktop pixels (origin may be negative).</summary>
public sealed record PixelRegion(int X, int Y, int Width, int Height)
{
    /// <summary>Smaller selections are treated as an accidental click.</summary>
    public const int MinSide = 8;

    public bool IsTooSmall => Width < MinSide || Height < MinSide;

    /// <summary>Normalizes two drag corners (any direction).</summary>
    public static PixelRegion FromCorners(int x1, int y1, int x2, int y2) =>
        new(Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1), Math.Abs(y2 - y1));

    /// <summary>This region in the DIP coordinates of an overlay covering one screen
    /// (physical origin + that screen's scaling). May extend beyond the overlay.</summary>
    public (double X, double Y, double Width, double Height) ToLocal(int originX, int originY, double scaling) =>
        ((X - originX) / scaling, (Y - originY) / scaling, Width / scaling, Height / scaling);
}

/// <summary>
/// A COMPLETED region selection plus the action that puts Eva's own windows back.
/// <para>
/// The contract (the difference to the Phase-8 Windows-era selector): when
/// <see cref="IRegionSelector.SelectAsync"/> returns non-null, the overlay windows are
/// already closed but EVERY other Eva window is still HIDDEN. The caller must run
/// <see cref="Restore"/> — in a <c>finally</c> — only AFTER the backend capture call has
/// returned (success, error or otherwise). Reason: on X11 the root grab cannot exclude
/// windows (unlike Windows' WDA_EXCLUDEFROMCAPTURE display affinity), so a re-shown
/// widget could land inside the captured region. <see cref="Restore"/> is idempotent.
/// </para>
/// </summary>
public sealed record RegionSelection(PixelRegion Region, Action Restore);

/// <summary>The §5.2 region-select overlay.</summary>
public interface IRegionSelector
{
    /// <summary>
    /// Runs one selection session. Returns null when cancelled (Esc / right-click /
    /// window close) — the overlay is gone AND every hidden Eva window is restored
    /// before the null comes back, so no capture may follow. On success the overlay is
    /// gone but the windows stay hidden: the caller owns <see cref="RegionSelection.Restore"/>.
    /// </summary>
    Task<RegionSelection?> SelectAsync();
}
