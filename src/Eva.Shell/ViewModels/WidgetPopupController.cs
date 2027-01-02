using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Eva.Shell.Views;

namespace Eva.Shell.ViewModels;

public enum WidgetPopupKind
{
    Attachments,
    Add,
    Settings,

    // Wave-14 follow-up (2027-01-02): the three former IN-WIDGET overlay cards
    // (Prompts / cache picker / worklog confirm) live here now. The 118-DIP
    // widget cannot host a ~202-DIP card (the old overlay's dim layer measured
    // a 0×0 arrange rect — dead), so they follow the Wave-11 dedicated-window
    // pattern: own owner-child window, closes via toggle-free paths (Escape /
    // ring press / outside-click / the action itself).
    Prompts,
    Cache,
    WorklogConfirm,
}

/// <summary>
/// Owns one of the widget's owner-child popup windows (📎, +, ⚙ and — since the
/// Wave-14 follow-up — Prompts, cache and worklog-confirm). Each window
/// uses <see cref="Window.Show(Window)"/> so KWin has a stable owner/child ordering
/// relationship instead of two independent Topmost windows.
/// </summary>
public sealed class WidgetPopupController
{
    private const int ScreenMarginPx = 8;
    private const int GapPx = 4;
    private const double MenuRingPaddingDip = 10;
    private const double EstimatedWidthDip = 238;
    private const double EstimatedHeightDip = 267;

    private readonly WidgetViewModel _viewModel;
    private readonly Window _anchor;

    /// <summary>The widget button that toggles this popup (📎 / + / ⚙). NULL for the
    /// Wave-14 kinds (Prompts / Cache / WorklogConfirm): they are opened from the
    /// +/▾ menu items and have NO in-widget trigger — there is nothing to cancel a
    /// deferred outside-click close against, so any press on the widget dismisses
    /// them (the Deactivated path owns the close).</summary>
    private readonly Control? _trigger;
    private readonly WidgetPopupKind _kind;
    private readonly string _openPropertyName;
    private readonly Func<bool> _isOpen;
    private readonly Action<bool> _setOpen;
    private WidgetPopupView? _popup;
    private bool _pendingDeactivatedClose;
    private bool _triggerPressed;

    public WidgetPopupController(
        WidgetViewModel viewModel,
        Window anchor,
        Control? trigger,
        WidgetPopupKind kind,
        string openPropertyName,
        Func<bool> isOpen,
        Action<bool> setOpen)
    {
        _viewModel = viewModel;
        _anchor = anchor;
        _trigger = trigger;
        _kind = kind;
        _openPropertyName = openPropertyName;
        _isOpen = isOpen;
        _setOpen = setOpen;

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        if (_trigger is not null)
        {
            _trigger.AddHandler(InputElement.PointerPressedEvent, OnTriggerPointerPressed,
                RoutingStrategies.Bubble, handledEventsToo: true);
            _anchor.AddHandler(InputElement.PointerReleasedEvent, OnAnyPointerReleased,
                RoutingStrategies.Bubble, handledEventsToo: true);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != _openPropertyName)
            return;

        if (_isOpen())
            ShowPopup();
        else
            HidePopup();
    }

    private void ShowPopup()
    {
        var popup = EnsurePopup();
        PositionPopup();
        popup.Show(_anchor);
        popup.Topmost = true;
        popup.Activate();
        Dispatcher.UIThread.Post(PositionPopup, DispatcherPriority.Background);
    }

    private void HidePopup()
    {
        if (_popup is { IsVisible: true })
            _popup.Hide();
    }

    private WidgetPopupView EnsurePopup()
    {
        if (_popup is not null)
            return _popup;

        _popup = new WidgetPopupView
        {
            DataContext = _viewModel,
        };
        _popup.SetKind(_kind);
        _popup.CloseRequested = () => _setOpen(false);
        _popup.Deactivated += OnPopupDeactivated;
        return _popup;
    }

    private void OnTriggerPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _pendingDeactivatedClose = false;
        _triggerPressed = true;
    }

    private void OnAnyPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _triggerPressed = false;
    }

    private void OnPopupDeactivated(object? sender, EventArgs e)
    {
        if (!_isOpen() || _triggerPressed)
            return;

        _pendingDeactivatedClose = true;
        Dispatcher.UIThread.Post(CloseIfStillPending, DispatcherPriority.Background);
    }

    private void CloseIfStillPending()
    {
        if (!_pendingDeactivatedClose)
            return;

        _pendingDeactivatedClose = false;
        if (_isOpen())
            _setOpen(false);
    }

    private void PositionPopup()
    {
        if (_popup is null)
            return;

        try
        {
            var screens = TopLevel.GetTopLevel(_anchor)?.Screens;
            var screen = screens is not null ? screens.ScreenFromWindow(_anchor) : null;
            var scaling = screen?.Scaling ?? 0;
            var scale = scaling > 0 ? scaling : 1.0;

            // Pre-layout estimate (the first pass runs before SizeToContent has laid
            // the window out; the posted re-position after Show corrects it). The
            // Wave-14 cards are taller/wider than the 238×267 📎/+ menu estimate.
            var (estimateWidthDip, estimateHeightDip) = _kind switch
            {
                WidgetPopupKind.Prompts => (300.0, 260.0),
                WidgetPopupKind.Cache => (350.0, 240.0),
                WidgetPopupKind.WorklogConfirm => (350.0, 150.0),
                _ => (EstimatedWidthDip, EstimatedHeightDip),
            };

            // DIP -> px: Bounds is device-independent; every other term here is in
            // physical px (Wave-14 follow-up probe: the unscaled re-position put the
            // panel ~1/1.78 too low at 175 % — the same defect class the Wave-11
            // estimate path avoided by scaling).
            var popupWidth = _popup.IsVisible && _popup.Bounds.Width > 0
                ? (int)(_popup.Bounds.Width * scale)
                : (int)(estimateWidthDip * scale);
            var popupHeight = _popup.IsVisible && _popup.Bounds.Height > 0
                ? (int)(_popup.Bounds.Height * scale)
                : (int)(estimateHeightDip * scale);
            var ringPx = (int)(MenuRingPaddingDip * scale);

            int x, y;
            if (_kind is WidgetPopupKind.Prompts or WidgetPopupKind.Cache
                or WidgetPopupKind.WorklogConfirm)
            {
                // No in-widget trigger — anchor to the WIDGET window: horizontally
                // centered above it (the widget parks at the work area's bottom, so
                // "above" is the roomy case, same flip logic as the ▾ menu), flipped
                // below when the work area has no room overhead. The clamp below is
                // idempotent for this branch (after the flip y sits under the anchor).
                var anchorWidth = (int)(_anchor.Bounds.Width * scale);
                var anchorHeight = (int)(_anchor.Bounds.Height * scale);
                x = _anchor.Position.X + anchorWidth / 2 - popupWidth / 2;
                y = _anchor.Position.Y - popupHeight - GapPx;
                if (screen is not null && y < screen.WorkingArea.Y)
                    y = _anchor.Position.Y + anchorHeight + GapPx;
            }
            else
            {
                var trigger = _trigger!.Bounds;
                var originMatrix = _trigger.TransformToVisual(_anchor);
                var origin = originMatrix is null
                    ? new Avalonia.Point(0, 0)
                    : originMatrix.Value.Transform(default);

                var triggerLeft = _anchor.Position.X + (int)(origin.X * scale);
                var triggerRight = triggerLeft + (int)(trigger.Width * scale);
                var triggerTop = _anchor.Position.Y + (int)(origin.Y * scale);

                x = _kind == WidgetPopupKind.Settings
                    ? triggerLeft - popupWidth - GapPx + ringPx
                    : triggerRight + GapPx - ringPx;
                y = triggerTop - popupHeight - GapPx;
            }

            // Clamp floors (Wave 5 review G, same pattern as ActionsMenuController):
            // monitors left/above the primary have NEGATIVE work-area origins —
            // floor at the work area, never at 0.
            var floorX = 0;
            var floorY = 0;

            if (screen is not null)
            {
                var work = screen.WorkingArea;
                floorX = work.X;
                floorY = work.Y;

                if (y < work.Y)
                    y = _anchor.Position.Y + (int)(_anchor.Bounds.Height * scale) + GapPx;

                x = Math.Clamp(x, work.X + ScreenMarginPx,
                    Math.Max(work.X + ScreenMarginPx,
                        work.X + work.Width - popupWidth - ScreenMarginPx));
                y = Math.Clamp(y, work.Y + ScreenMarginPx,
                    Math.Max(work.Y + ScreenMarginPx,
                        work.Y + work.Height - popupHeight - ScreenMarginPx));
            }

            _popup.Position = new PixelPoint(Math.Max(x, floorX), Math.Max(y, floorY));
        }
        catch (Exception)
        {
            // Best effort: the popup remains usable at its default position.
        }
    }
}
