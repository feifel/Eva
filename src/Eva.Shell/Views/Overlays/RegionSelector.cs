using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Eva.Shell.Services;
using Eva.Shell.ViewModels;

namespace Eva.Shell.Views.Overlays;

/// <summary>
/// §5.2/§6.2 region select: one transparent topmost window PER SCREEN (a single window
/// spanning monitors breaks with mixed DPI). Drag corners are tracked in physical pixels
/// via PointToScreen, so a drag may cross monitors and negative coordinates just work.
/// Eva's own windows are hidden while selecting; the overlays never capture anything.
/// </summary>
public sealed class RegionSelector : IRegionSelector
{
    /// <summary>QA seam: opaque backdrop, so a screenshot of the overlay shows no user content.</summary>
    private static readonly bool SyntheticBackdrop =
        Environment.GetEnvironmentVariable("EVA_SHELL_OVERLAY_BACKDROP") == "synthetic";

    public async Task<PixelRegion?> SelectAsync()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return null;

        var hidden = desktop.Windows.Where(w => w.IsVisible).ToList();
        var screens = hidden.FirstOrDefault()?.Screens.All ?? desktop.MainWindow?.Screens.All;
        if (screens is null || screens.Count == 0)
            return null;

        var session = new Session();
        try
        {
            foreach (var window in hidden)
                window.Hide();
            foreach (var screen in screens)
                Try(() => session.Open(screen.Bounds, screen.Scaling, screen.IsPrimary));
            session.CancelIfNothingShown();
            return await session.Result.Task;
        }
        finally
        {
            session.Close();
            foreach (var window in hidden)
                Try(window.Show);
        }
    }

    /// <summary>One window failing to show or close must not stop the cleanup of the others.</summary>
    private static void Try(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"region overlay: {ex.Message}");
        }
    }

    private sealed class Session
    {
        private readonly List<Overlay> _overlays = [];
        private PixelPoint? _start;

        public TaskCompletionSource<PixelRegion?> Result { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public PixelRegion? Selection { get; private set; }

        public void Open(PixelRect bounds, double scaling, bool primary)
        {
            var surface = new Surface(this, bounds.Position, scaling);
            var overlay = new Overlay(surface)
            {
                Title = "Eva region select",
                SystemDecorations = SystemDecorations.None,
                ShowInTaskbar = false,
                Topmost = true,
                CanResize = false,
                Background = Brushes.Transparent,
                TransparencyLevelHint = [WindowTransparencyLevel.Transparent],
                WindowStartupLocation = WindowStartupLocation.Manual,
                Position = bounds.Position,
                Width = bounds.Width / scaling,
                Height = bounds.Height / scaling,
                Cursor = new Cursor(StandardCursorType.Cross),
                Content = surface,
            };

            overlay.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                    Result.TrySetResult(null);
            };
            overlay.PointerPressed += (_, e) =>
            {
                var point = e.GetCurrentPoint(overlay);
                if (point.Properties.IsLeftButtonPressed)
                    _start = overlay.PointToScreen(point.Position);
            };
            overlay.PointerMoved += (_, e) => Drag(overlay, e);
            overlay.PointerReleased += (_, e) =>
            {
                // Right-click cancels on RELEASE: closing on press would orphan the button-up.
                if (e.InitialPressMouseButton == MouseButton.Right)
                    Result.TrySetResult(null);
                if (e.InitialPressMouseButton != MouseButton.Left || _start is null)
                    return;
                Drag(overlay, e);
                Result.TrySetResult(Selection ?? new PixelRegion(_start.Value.X, _start.Value.Y, 0, 0));
            };
            overlay.Closed += (_, _) => Result.TrySetResult(null);
            // Alt+Tab / Win key: cancel once focus has left ALL overlays. Delayed, because
            // focus moving between two overlays deactivates one before activating the other.
            overlay.Deactivated += (_, _) => DispatcherTimer.RunOnce(() =>
            {
                if (!_overlays.Any(o => o.IsActive))
                    Result.TrySetResult(null);
            }, TimeSpan.FromMilliseconds(150));
            overlay.Opened += (_, _) =>
            {
                overlay.WindowState = WindowState.FullScreen;
                if (OperatingSystem.IsWindows() && overlay.TryGetPlatformHandle()?.Handle is { } handle)
                {
                    WindowsCaptureAffinity.MarkAsEva(handle);
                    if (!SyntheticBackdrop)
                        WindowsCaptureAffinity.Exclude(handle);
                }

                if (primary)
                    Dispatcher.UIThread.Post(() => { overlay.Activate(); overlay.Focus(); });
            };

            _overlays.Add(overlay);
            overlay.Show();
        }

        public void CancelIfNothingShown()
        {
            if (!_overlays.Any(o => o.IsVisible))
                Result.TrySetResult(null);
        }

        private void Drag(Overlay overlay, PointerEventArgs e)
        {
            if (_start is not { } start)
                return;
            var end = overlay.PointToScreen(e.GetPosition(overlay));
            Selection = PixelRegion.FromCorners(start.X, start.Y, end.X, end.Y);
            foreach (var other in _overlays)
                other.Surface.InvalidateVisual();
        }

        public void Close()
        {
            foreach (var overlay in _overlays)
                Try(overlay.Close);
        }
    }

    private sealed class Overlay(Surface surface) : Window
    {
        public Surface Surface { get; } = surface;
    }

    private sealed class Surface(Session session, PixelPoint origin, double scaling) : Control
    {
        private static readonly IBrush Dim = new SolidColorBrush(Color.FromArgb(0x66, 0, 0, 0));
        private static readonly IBrush Clear = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)); // hit-testable
        private static readonly IBrush Backdrop = new SolidColorBrush(Color.Parse("#3A5068"));
        private static readonly IPen Border = new Pen(new SolidColorBrush(Color.Parse("#8B7CF6")), 2);

        public override void Render(DrawingContext context)
        {
            var all = new Rect(Bounds.Size);
            if (SyntheticBackdrop)
                context.FillRectangle(Backdrop, all);

            Rect hole = default;
            if (session.Selection is { } selection)
            {
                var (x, y, width, height) = selection.ToLocal(origin.X, origin.Y, scaling);
                hole = new Rect(x, y, width, height).Intersect(all);
            }

            if (hole.Width <= 0 || hole.Height <= 0)
            {
                context.FillRectangle(Dim, all);
            }
            else
            {
                context.FillRectangle(Clear, hole);
                context.FillRectangle(Dim, new Rect(0, 0, all.Width, hole.Top));
                context.FillRectangle(Dim, new Rect(0, hole.Bottom, all.Width, all.Height - hole.Bottom));
                context.FillRectangle(Dim, new Rect(0, hole.Top, hole.Left, hole.Height));
                context.FillRectangle(Dim, new Rect(hole.Right, hole.Top, all.Width - hole.Right, hole.Height));
                context.DrawRectangle(Border, hole);
            }

            var hint = new FormattedText(Strings.Get("overlay.region.hint"), CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, Typeface.Default, 15, Brushes.White);
            var at = new Point((all.Width - hint.Width) / 2, 32);
            context.FillRectangle(new SolidColorBrush(Color.Parse("#E61E2029")),
                new Rect(at, new Size(hint.Width, hint.Height)).Inflate(new Thickness(12, 7)), 6);
            context.DrawText(hint, at);
        }
    }
}
