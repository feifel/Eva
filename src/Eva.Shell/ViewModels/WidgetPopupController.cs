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
}

/// <summary>
/// Owns one of the widget's owner-child popup windows (📎, +, ⚙). Each window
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
    private readonly Control _trigger;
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
        Control trigger,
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
        _trigger.AddHandler(InputElement.PointerPressedEvent, OnTriggerPointerPressed,
            RoutingStrategies.Bubble, handledEventsToo: true);
        _anchor.AddHandler(InputElement.PointerReleasedEvent, OnAnyPointerReleased,
            RoutingStrategies.Bubble, handledEventsToo: true);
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

            var trigger = _trigger.Bounds;
            var originMatrix = _trigger.TransformToVisual(_anchor);
            var origin = originMatrix is null
                ? new Avalonia.Point(0, 0)
                : originMatrix.Value.Transform(default);

            var triggerLeft = _anchor.Position.X + (int)(origin.X * scale);
            var triggerRight = triggerLeft + (int)(trigger.Width * scale);
            var triggerTop = _anchor.Position.Y + (int)(origin.Y * scale);

            var popupWidth = _popup.IsVisible && _popup.Bounds.Width > 0
                ? (int)_popup.Bounds.Width
                : (int)(EstimatedWidthDip * scale);
            var popupHeight = _popup.IsVisible && _popup.Bounds.Height > 0
                ? (int)_popup.Bounds.Height
                : (int)(EstimatedHeightDip * scale);
            var ringPx = (int)(MenuRingPaddingDip * scale);

            var x = _kind == WidgetPopupKind.Settings
                ? triggerLeft - popupWidth - GapPx + ringPx
                : triggerRight + GapPx - ringPx;
            var y = triggerTop - popupHeight - GapPx;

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
