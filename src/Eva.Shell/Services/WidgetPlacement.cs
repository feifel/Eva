using Avalonia;
using Avalonia.Controls;

namespace Eva.Shell.Services;

/// <summary>
/// Wave 10 item 5 (§5.1/§16): the widget opens at the BOTTOM-RIGHT corner of a screen's
/// WORK AREA — every startup and every tray restore, with no position persistence (the
/// user's literal request; recorded as a decision in §16). Pure presentation plumbing:
/// no business state, no platform-specific code (Avalonia's <c>WorkingArea</c> abstracts
/// the DE panel/Task Bar on X11/KDE and Windows alike).
///
/// UNIT CONTRACT (Wave-13 fix — the user's "not fully visible at startup" report):
/// <c>WorkingArea</c> is in PHYSICAL pixels while <c>Window.Width/Height</c> are DIPs.
/// Mixing them mis-places the window by the size of the DPI overshot — on the user's
/// 175 % display the 400×156 DIP window was subtracted as 400×156 px instead of 700×273
/// px, parking it ~300 px past the right screen edge (window rect R=4124 vs a 3840-wide
/// virtual screen — measured). Every DIP value is therefore converted with the screen's
/// <c>Scaling</c> before the arithmetic (same pattern as FlyoutController.PositionNextTo).
/// </summary>
internal static class WidgetPlacement
{
    /// <summary>Corner margin (px, DIP) between the widget and the work-area edges.</summary>
    private const int MarginDip = 16;

    /// <summary>The screen scaling factor the window sits on (fallback 1.0) — lets the
    /// manual resize loop convert DIP deltas into the physical pixels Position uses.</summary>
    public static double TryGetScaling(Window window)
    {
        var screens = window.Screens;
        if (screens is null)
            return 1.0;
        var screen = screens.ScreenFromWindow(window) ?? screens.Primary;
        return screen is not null && screen.Scaling > 0 ? screen.Scaling : 1.0;
    }

    /// <summary>Places the window at the bottom-right corner of the work area of the
    /// screen it currently sits on (fallback chain: that screen → primary → first).
    /// Size-aware: the window's DIP size is converted to physical pixels with the
    /// screen scaling before the offset math.</summary>
    public static void PlaceBottomRight(Window window)
    {
        // Avalonia 11.3: Screens is an INSTANCE service reachable from any TopLevel
        // (same pattern as FlyoutController.PositionNextTo) — not a static class.
        var screens = window.Screens;
        if (screens is null)
            return;

        // Wave 13: prefer the screen the window is ACTUALLY on (compact mode parks the
        // widget bottom-right of the monitor it lives on); before the first map that is
        // null and the primary screen wins — the startup behaviour is unchanged.
        var screen = screens.ScreenFromWindow(window)
                     ?? screens.Primary
                     ?? (screens.All.Count > 0 ? screens.All[0] : null);
        if (screen is null)
            return;

        var workArea = screen.WorkingArea;
        var scale = screen.Scaling > 0 ? screen.Scaling : 1.0;

        var widthPx = (int)Math.Ceiling(window.Width * scale);
        var heightPx = (int)Math.Ceiling(window.Height * scale);
        var marginPx = (int)Math.Ceiling(MarginDip * scale);

        var x = workArea.X + workArea.Width - widthPx - marginPx;
        var y = workArea.Y + workArea.Height - heightPx - marginPx;

        // Never place outside the work area (pathological screen metrics, or a window
        // larger than the screen — clamp to the top-left corner then).
        x = Math.Max(workArea.X, x);
        y = Math.Max(workArea.Y, y);

        window.Position = new PixelPoint(x, y);
    }

    /// <summary>Keeps the window fully inside the work area of the screen it sits on,
    /// preserving its top-left corner as far as possible — used when the widget grows
    /// (compact → full restore): the corner is pulled up/left until the FULL size fits
    /// (the user's "reposition so that the full widget is visible again").</summary>
    public static void ClampIntoWorkArea(Window window)
    {
        var screens = window.Screens;
        if (screens is null)
            return;

        var screen = screens.ScreenFromWindow(window)
                     ?? screens.Primary
                     ?? (screens.All.Count > 0 ? screens.All[0] : null);
        if (screen is null)
            return;

        var workArea = screen.WorkingArea;
        var scale = screen.Scaling > 0 ? screen.Scaling : 1.0;
        var widthPx = (int)Math.Ceiling(window.Width * scale);
        var heightPx = (int)Math.Ceiling(window.Height * scale);

        var position = window.Position;
        var maxX = workArea.X + Math.Max(0, workArea.Width - widthPx);
        var maxY = workArea.Y + Math.Max(0, workArea.Height - heightPx);

        window.Position = new PixelPoint(
            Math.Clamp(position.X, workArea.X, maxX),
            Math.Clamp(position.Y, workArea.Y, maxY));
    }
}
