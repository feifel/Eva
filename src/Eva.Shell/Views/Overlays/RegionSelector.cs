using System.Diagnostics;
using System.Globalization;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Eva.Shell.ViewModels;

namespace Eva.Shell.Views.Overlays;

/// <summary>
/// §5.2/§6.2 region select: one transparent topmost window PER SCREEN (a single window
/// spanning monitors breaks with mixed DPI). Drag corners are tracked in physical pixels
/// via PointToScreen, so a drag may cross monitors and negative coordinates just work.
/// <para>
/// Hide/restore contract (X11-safe, the difference to the Phase-8 Windows-era selector):
/// every visible Eva window is hidden while selecting. On CANCEL (Esc / right-click /
/// close) the overlays close, the windows are restored and <c>null</c> comes back — the
/// caller never captures. On SELECTION the overlays close FIRST, but the windows stay
/// hidden: the caller runs <see cref="RegionSelection.Restore"/> only after the backend
/// capture call has returned, because the X11 root grab cannot exclude windows (unlike
/// Windows' WDA_EXCLUDEFROMCAPTURE display affinity) — a re-shown widget could otherwise
/// land inside the captured region.
/// </para>
/// </summary>
public sealed class RegionSelector : IRegionSelector
{
    /// <summary>QA seam: opaque backdrop, so a screenshot of the overlay shows no user content.</summary>
    private static readonly bool SyntheticBackdrop =
        Environment.GetEnvironmentVariable("EVA_SHELL_OVERLAY_BACKDROP") == "synthetic";

    /// <summary>
    /// X11 settle time before the selection is handed to the caller. <c>Window.Close()</c>
    /// only QUEUES the unmap (WM_DELETE_WINDOW → the compositor processes it asynchronously);
    /// a localhost POST + root XGetImage grab can beat it — the hint pill and the dim then
    /// leaked into the user's capture (2026-12-26 user report). 250 ms ≈ 15 compositor
    /// frames, imperceptible after a drag release, and covers the latecomer hides below too.
    /// </summary>
    private const int UnmapSettleMs = 250;

    public async Task<RegionSelection?> SelectAsync()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return null;

        var hidden = desktop.Windows.Where(w => w.IsVisible).ToList();
        var screens = hidden.FirstOrDefault()?.Screens.All ?? desktop.MainWindow?.Screens.All;
        if (screens is null || screens.Count == 0)
            return null;

        var session = new Session();
        var restore = new WindowRestorer(hidden);
        try
        {
            foreach (var window in hidden)
                window.Hide();
            foreach (var screen in screens)
                Try(() => session.Open(screen.Bounds, screen.Scaling, screen.IsPrimary));
            session.CancelIfNothingShown();
            var selection = await session.Result.Task;

            // The overlay windows are gone BEFORE the caller captures anything.
            session.Close();

            if (selection is null)
            {
                restore.Run(); // cancelled — windows are back immediately, no capture follows
                return null;
            }

            // Selected: the windows STAY hidden — the caller restores them after the
            // backend capture is done (see the class doc for why).
            // Review M1: windows that appeared AFTER the snapshot (SSE-driven popups,
            // the token dialog, …) would still be visible and could land in the X11
            // root grab. The overlays are closed by now, so anything visible that is
            // not in the snapshot is a latecomer: hide it too and hand it to the
            // restorer, so the caller's Restore() puts EVERYTHING back. Residual
            // (accepted): a window shown DURING the capture POST itself (a few ms)
            // is not caught.
            foreach (var latecomer in desktop.Windows.Where(w => w.IsVisible && !hidden.Contains(w)))
            {
                Try(latecomer.Hide);
                restore.Add(latecomer);
            }

            // Let the compositor actually remove the overlays (and the latecomer hides)
            // BEFORE the caller fires the capture POST — see UnmapSettleMs.
            await Task.Delay(UnmapSettleMs);

            return new RegionSelection(selection, restore.Run);
        }
        catch
        {
            session.Close();
            restore.Run();
            throw;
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

    /// <summary>Puts the hidden windows back — exactly once, whoever calls first
    /// (the cancel path and a caller's finally must never double-Show). Latecomers
    /// hidden after the snapshot (review M1) are appended before Run ever fires.</summary>
    private sealed class WindowRestorer(List<Window> windows)
    {
        private int _done;

        public void Add(Window window) => windows.Add(window);

        public void Run()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0)
                return;
            foreach (var window in windows)
                Try(window.Show);
        }
    }

    private sealed class Session
    {
        private readonly List<Overlay> _overlays = [];
        private PixelPoint? _start;
        private bool _primaryMapped;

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
            // focus moving between two overlays deactivates one before activating the other;
            // 300 ms because a slow WM (KDE focus-stealing prevention) can stretch the
            // overlay-to-overlay handoff (review N2). Short-circuit once the session is
            // already resolved — a trailing deactivation must never touch it.
            overlay.Deactivated += (_, _) => DispatcherTimer.RunOnce(() =>
            {
                if (Result.Task.IsCompleted)
                    return;
                if (!_overlays.Any(o => o.IsActive))
                    Result.TrySetResult(null);
            }, TimeSpan.FromMilliseconds(300));
            overlay.Opened += (_, _) =>
            {
                overlay.WindowState = WindowState.FullScreen;
                if (primary)
                {
                    _primaryMapped = true;
                    Dispatcher.UIThread.Post(() => { overlay.Activate(); overlay.Focus(); });
                }
                // No WDA_EXCLUDEFROMCAPTURE marking here (the Phase-8 selector did it on
                // Windows): the overlays close BEFORE the capture call, and the hide/restore
                // contract keeps every OTHER Eva window out of the grab on every platform.
            };

            _overlays.Add(overlay);
            overlay.Show();

            // Review N1: CancelIfNothingShown can't detect a WM that silently fails to map
            // a window (no exception, no visibility) — the TCS would stay pending forever
            // and the windows would stay hidden. Watchdog: if the primary overlay has not
            // raised Opened within 10 s, cancel the session so the caller's finally
            // restores the windows. Harmless when the session already resolved (a
            // TrySetResult on a completed TCS is a no-op) or while the user is still
            // selecting (the flag is set by Opened, whenever that happened).
            if (primary)
                DispatcherTimer.RunOnce(() =>
                {
                    if (!_primaryMapped)
                        Result.TrySetResult(null);
                }, TimeSpan.FromSeconds(10));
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

            var hint = new FormattedText(Strings.Get("overlay.partial.hint"), CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, Typeface.Default, 15, Brushes.White);
            var at = new Point((all.Width - hint.Width) / 2, 32);
            context.FillRectangle(new SolidColorBrush(Color.Parse("#E61E2029")),
                new Rect(at, new Size(hint.Width, hint.Height)).Inflate(new Thickness(12, 7)), 6);
            context.DrawText(hint, at);
        }
    }
}