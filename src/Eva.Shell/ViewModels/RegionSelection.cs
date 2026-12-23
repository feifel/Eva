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

/// <summary>The §5.2 region-select overlay.</summary>
public interface IRegionSelector
{
    /// <summary>Returns null when cancelled (Esc / right-click). The overlay is gone on return.</summary>
    Task<PixelRegion?> SelectAsync();
}
