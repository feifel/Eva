using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Eva.Shell.Services;
using Eva.Shell.Views;

namespace Eva.Shell.ViewModels;

/// <summary>
/// Owns the response flyout window (§5.1): creates it lazily, positions it next to the
/// widget (physical-pixel arithmetic + screen working-area clamp — per-monitor DPI safe,
/// no DIP/physical mixing), and routes its buttons (Stop / Open in Chat / ✕).
/// Implements <see cref="IChatFlyout"/>; TrayController hides it together with the widget.
/// </summary>
public sealed class FlyoutController : IChatFlyout
{
    /// <summary>Must match FlyoutView.axaml Width/Height — used for off-screen clamping.</summary>
    private const double FlyoutWidthDip = 380;
    private const double FlyoutHeightDip = 280;

    private const int GapPx = 12;

    private readonly IBrowserLauncher _browser;
    private readonly ShellConfig _config;
    private readonly ChatFlyoutViewModel _viewModel;
    private FlyoutView? _flyout;
    private Window? _anchor;

    public event Action? StopRequested;

    public FlyoutController(IBrowserLauncher browser, ShellConfig config)
    {
        _browser = browser;
        _config = config;
        _viewModel = new ChatFlyoutViewModel
        {
            StopRequested = () => StopRequested?.Invoke(),
            CloseRequested = Hide,
            OpenInChatRequested = OpenInChat,
        };
    }

    /// <summary>Wired by App once the widget window exists (positioning anchor).</summary>
    public void AttachWindow(Window anchor) => _anchor = anchor;

    public ChatFlyoutViewModel ViewModel => _viewModel;

    // -- IChatFlyout (all called on the UI thread) ------------------------------------------

    public void StartTurn()
    {
        _viewModel.StreamText = "";
        _viewModel.IsStreaming = true;
        _viewModel.StatusText = Strings.Get("flyout.thinking");
        _viewModel.ConversationId = null;

        var window = EnsureWindow();
        PositionNextTo();
        window.Show();
    }

    public void SetConversation(string conversationId) => _viewModel.ConversationId = conversationId;

    public void AppendToken(string text) => _viewModel.StreamText += text;

    public void Complete()
    {
        _viewModel.IsStreaming = false;
        _viewModel.StatusText = "";
    }

    public void Fail(string message)
    {
        _viewModel.IsStreaming = false;
        _viewModel.StatusText = message;
    }

    public void Hide() => Dispatcher.UIThread.Post(() =>
    {
        if (_flyout is { IsVisible: true })
            _flyout.Hide();
    });

    // -- internals ---------------------------------------------------------------------------

    private FlyoutView EnsureWindow()
    {
        if (_flyout is not null)
            return _flyout;

        _flyout = new FlyoutView { DataContext = _viewModel };
        return _flyout;
    }

    /// <summary>
    /// Places the flyout to the right of the widget (flipping to the left when there is
    /// no room), clamped into the anchor screen's working area. Everything stays in
    /// physical pixels: anchor.Position is a PixelPoint, Screen.WorkingArea is a PixelRect,
    /// and the flyout's DIP size is converted with the screen's scaling factor.
    /// </summary>
    private void PositionNextTo()
    {
        if (_flyout is null || _anchor is null)
            return;

        try
        {
            var screens = TopLevel.GetTopLevel(_anchor)?.Screens;
            var screen = screens is not null ? screens.ScreenFromWindow(_anchor) : null;
            var scaling = screen?.Scaling ?? 0;
            var scale = scaling > 0 ? scaling : 1.0;

            var flyoutWidthPx = (int)(FlyoutWidthDip * scale);
            var flyoutHeightPx = (int)(FlyoutHeightDip * scale);
            var anchorWidthPx = (int)(_anchor.Bounds.Width * scale);

            var position = _anchor.Position;
            var x = position.X + anchorWidthPx + GapPx;
            var y = position.Y;

            if (screen is not null)
            {
                var work = screen.WorkingArea;

                // no room on the right → flip to the left of the widget
                if (x + flyoutWidthPx > work.X + work.Width)
                    x = position.X - flyoutWidthPx - GapPx;

                // still off-screen (narrow display) → clamp
                x = Math.Clamp(x, work.X + 8, Math.Max(work.X + 8, work.X + work.Width - flyoutWidthPx - 8));
                y = Math.Clamp(y, work.Y + 8, Math.Max(work.Y + 8, work.Y + work.Height - flyoutHeightPx - 8));
            }

            _flyout.Position = new PixelPoint(Math.Max(x, 0), Math.Max(y, 0));
        }
        catch (Exception)
        {
            // Positioning is best-effort — the flyout is draggable and the widget
            // stays usable even if the placement fails.
        }
    }

    /// <summary>⛶ deep link into the maximized view at the current conversation (§5.5).</summary>
    private void OpenInChat()
    {
        var id = _viewModel.ConversationId;
        var url = string.IsNullOrEmpty(id)
            ? _config.MaximizedViewUrl
            : _config.MaximizedViewUrl + "?chat=" + Uri.EscapeDataString(id);

        _browser.Open(url);
    }
}
