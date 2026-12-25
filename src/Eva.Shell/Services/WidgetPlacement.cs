using Avalonia;
using Avalonia.Controls;

namespace Eva.Shell.Services;

/// <summary>
/// Wave 10 item 5 (§5.1/§16): the widget opens at the BOTTOM-RIGHT corner of the primary
/// screen's WORK AREA — every startup and every tray restore, with no position persistence
/// (the user's literal request; recorded as a decision in §16). Pure presentation plumbing:
/// no business state, no platform-specific code (Avalonia's <c>IScreen.WorkingArea</c>
/// abstracts the DE panel/Task Bar on X11/KDE and Windows alike).
/// </summary>
internal static class WidgetPlacement
{
    /// <summary>Corner margin (px) between the widget and the work-area edges.</summary>
    private const int MarginPx = 16;

    public static void PlaceBottomRight(Window window)
    {
        // Avalonia 11.3: Screens is an INSTANCE service reachable from any TopLevel
        // (same pattern as FlyoutController.PositionNextTo) — not a static class.
        var screens = window.Screens;
        if (screens is null)
            return;

        var screen = screens.Primary ?? (screens.All.Count > 0 ? screens.All[0] : null);
        if (screen is null)
            return;

        var workArea = screen.WorkingArea;
        var x = workArea.X + workArea.Width - (int)window.Width - MarginPx;
        var y = workArea.Y + workArea.Height - (int)window.Height - MarginPx;

        // Never place outside the work area (pathological screen metrics).
        x = Math.Max(workArea.X, x);
        y = Math.Max(workArea.Y, y);

        window.Position = new PixelPoint(x, y);
    }
}
