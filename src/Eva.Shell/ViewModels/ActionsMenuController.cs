using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Eva.Shell.Views;

namespace Eva.Shell.ViewModels;

/// <summary>
/// Owns the ▾ actions menu window (Wave 11 Path B; Wave 5 fix round): creates it
/// lazily, positions it right-aligned below the ▾ button — flipped ABOVE the widget
/// when the work area has no room below, clamped into the screen (physical-pixel
/// arithmetic, same approach as FlyoutController.PositionNextTo) — and shows/hides
/// it from <see cref="WidgetViewModel.IsActionsOpen"/>.
///
/// WHY a dedicated window instead of an Avalonia Popup: on this X11/KWin stack the
/// Popup's override-redirect surface never receives the pointer RELEASE of a click
/// (verified with per-event logging — the press is processed, the release never
/// arrives; a synthetic capture-loss+release lands ~3 ms after the press and
/// Avalonia 11.3's Button.OnPointerCaptureLost clears IsPressed, so OnClick never
/// fires). Normal top-level windows receive clicks correctly, and a window can be
/// LARGER than the widget (§5.2: the menu may exceed the 400×118 widget).
///
/// Close paths: ▾ toggle, action click (CloseAllPopups), Escape (menu + widget
/// KeyDown), ✕ minimize (CloseAllPopups), outside-click via the window's Deactivated, and a press
/// on the menu's transparent ring (Wave 5 review N-1 — the ring is no longer a dead
/// zone; the ring close fires on RELEASE, not press — see ActionsMenuView for the
/// stale-X-grab rationale).
///
/// Outside-click close is DEFERRED, never immediate (Wave 5 review M-1):
/// Deactivated fires at pointer-PRESS time while the ▾ button's Click fires at
/// RELEASE — no time window can tell "press ▾ to toggle closed" from "press
/// elsewhere to dismiss" at arbitrary hold durations (the old 300 ms guard swallowed
/// the toggle whenever ▾ was held ≥ 300 ms: Deactivated at press set the timestamp,
/// the guard expired before the release-click). Instead the close is posted to the
/// UI-thread BACKGROUND queue and cancelled by the trigger's PointerPressed handler
/// — input events are dispatched before background work, so the cancel always runs
/// before the posted close, at ANY hold duration. Additionally, a held ▾ press sets
/// _triggerPressed, which makes OnMenuDeactivated skip arming altogether: without
/// that guard the posted close could land BETWEEN press and release, hide the menu,
/// and the release-Click would then toggle it straight back open (the ▾ toggle-close
/// intermittently "did nothing"). Known trade-off (accepted): press-▾-then-drag-away
/// (no Click) leaves the menu open — the next ▾ press closes it (a drag is a window
/// move, not a dismiss).
/// </summary>
public sealed class ActionsMenuController
{
    private const int ScreenMarginPx = 8;

    /// <summary>Transparent ring around the card — MUST match ActionsMenuView's
    /// MenuRing Border Padding="10" (shadow headroom). The window is larger than the
    /// card by this on every side; PositionMenu compensates so the CARD (not the
    /// window) aligns to the button (Wave 5 review D).</summary>
    private const double MenuRingPaddingDip = 10;

    /// <summary>Gap below the ▾ button in the below-case / above the widget in the
    /// flipped above-case (physical px).</summary>
    private const int GapPx = 4;

    /// <summary>Fallback size before the first SizeToContent layout pass (matches
    /// ActionsMenuView's natural size: ring 10×2 + card 218 ≈ 238×267 at scale 1).</summary>
    private const double EstimatedWidthDip = 238;
    private const double EstimatedHeightDip = 267;

    private readonly WidgetViewModel _viewModel;
    private readonly Window _anchor;
    private readonly Control _trigger;
    private ActionsMenuView? _menu;
    private bool _pendingDeactivatedClose;

    /// <summary>Set while the ▾ trigger is held: the menu's focus loss (Deactivated)
    /// was caused by THIS press, so the release-Click owns the toggle and no
    /// Deactivated-close may be posted (see OnMenuDeactivated). Cleared on release.</summary>
    private bool _triggerPressed;

    public ActionsMenuController(WidgetViewModel viewModel, Window anchor, Control trigger)
    {
        _viewModel = viewModel;
        _anchor = anchor;
        _trigger = trigger;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;

        // Wave 5 review M-1: cancel a pending Deactivated-close whenever the ▾
        // trigger is PRESSED. Bubble + handledEventsToo: Button marks the press
        // Handled, and the press usually lands on the button's glyph (TextBlock)
        // and bubbles up — this handler must see it either way. Input events are
        // dispatched before background work, so this always runs before the posted
        // close (see OnMenuDeactivated).
        _trigger.AddHandler(InputElement.PointerPressedEvent, OnTriggerPointerPressed,
            RoutingStrategies.Bubble, handledEventsToo: true);

        // Flag lifetime: ANY release on the widget window clears it. X's implicit
        // pointer grab on the press routes the matching ButtonRelease back to this
        // window however far the pointer travelled (even over the menu window), so
        // one anchor-level registration covers every press-▾-then-release path —
        // including press-▾-drag-away, which must NOT stick the flag and suppress a
        // LATER genuine outside-click close.
        _anchor.AddHandler(InputElement.PointerReleasedEvent, OnAnyPointerReleased,
            RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(WidgetViewModel.IsActionsOpen))
            return;

        if (_viewModel.IsActionsOpen)
            ShowMenu();
        else
            HideMenu();
    }

    private void ShowMenu()
    {
        var menu = EnsureMenu();
        PositionMenu();
        // Show the menu as a child of the widget. Two independent Topmost windows
        // give KWin no stable ordering relationship; the owner relationship keeps
        // the dropdown above its widget even when the widget is moved/reopened.
        menu.Show(_anchor);

        // Wave 5 review A — re-assert stacking on EVERY open: a re-shown menu window
        // can come out BEHIND the (also Topmost) widget on KWin, hiding the title +
        // first actions. Topmost re-assert + Activate re-stacks it in front (the
        // widget and the menu share the keep-above layer; KWin orders it by the most
        // recent activation). Verified live: root-window stacking order + screenshots.
        menu.Topmost = true;
        menu.Activate();

        // SizeToContent: the real size is only known after the first layout pass —
        // re-assert the position once it is (fixes the pre-show estimate when the
        // localized labels make the card wider/taller).
        Dispatcher.UIThread.Post(PositionMenu, DispatcherPriority.Background);
    }

    private void HideMenu()
    {
        if (_menu is { IsVisible: true })
            _menu.Hide();
    }

    private ActionsMenuView EnsureMenu()
    {
        if (_menu is not null)
            return _menu;

        _menu = new ActionsMenuView { DataContext = _viewModel };
        _menu.CloseRequested = () => _viewModel.IsActionsOpen = false;
        _menu.Deactivated += OnMenuDeactivated;
        return _menu;
    }

    /// <summary>The ▾ trigger was pressed → any pending Deactivated-close is void:
    /// the release-Click will toggle the menu cleanly (M-1).</summary>
    private void OnTriggerPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _pendingDeactivatedClose = false;
        _triggerPressed = true;
    }

    /// <summary>Any pointer release (widget window; X's implicit grab routes the
    /// release here even when the pointer travelled over the menu window): the
    /// ▾ press/release sequence is over.</summary>
    private void OnAnyPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _triggerPressed = false;
    }

    /// <summary>Outside-click close, DEFERRED (M-1): post the close to the background
    /// queue instead of closing immediately. The trigger's PointerPressed handler
    /// cancels it (any ▾ press at ANY hold duration beats the posted close, because
    /// input outranks background work on the dispatcher). Skipped while the menu is
    /// already closing (action click / ✕ minimize / ring press set IsActionsOpen
    /// false before the window hides) so a Deactivated-during-hide never posts a
    /// stray close. ALSO skipped while the ▾ trigger is held: that focus loss is the
    /// press's own doing and the release-Click owns the toggle (Wave 5 race fix —
    /// without this the posted close lands between press and release, hides the
    /// menu, and the release-Click then toggles it straight back open).</summary>
    private void OnMenuDeactivated(object? sender, EventArgs e)
    {
        if (!_viewModel.IsActionsOpen)
            return;

        if (_triggerPressed)
            return;

        _pendingDeactivatedClose = true;
        Dispatcher.UIThread.Post(CloseIfStillPending, DispatcherPriority.Background);
    }

    /// <summary>Runs the deferred close — only if nothing cancelled it meanwhile.
    /// (A ▾ press cancels it in OnTriggerPointerPressed and OnMenuDeactivated never
    /// arms it while the trigger is held, so no posted close can race the
    /// release-Click toggle.)</summary>
    private void CloseIfStillPending()
    {
        if (!_pendingDeactivatedClose)
            return;

        _pendingDeactivatedClose = false;
        if (_viewModel.IsActionsOpen)
            _viewModel.IsActionsOpen = false;
    }

    /// <summary>
    /// Positions the menu right-aligned with the ▾ button — the CARD's right edge on
    /// the button's right edge (the window carries a 10 px transparent ring the card
    /// alignment must survive) — below the button, flipped ABOVE the widget when the
    /// work area has no room below, clamped into the screen. Everything stays in
    /// physical pixels (anchor.Position is a PixelPoint, WorkingArea a PixelRect, the
    /// trigger's DIP bounds scaled by the anchor screen's scaling).
    /// </summary>
    private void PositionMenu()
    {
        if (_menu is null)
            return;

        try
        {
            var screens = TopLevel.GetTopLevel(_anchor)?.Screens;
            var screen = screens is not null ? screens.ScreenFromWindow(_anchor) : null;
            var scaling = screen?.Scaling ?? 0;
            var scale = scaling > 0 ? scaling : 1.0;

            var trigger = _trigger.Bounds;
            // Bounds is the button's LOCAL size; lift its origin into widget-window
            // space so the menu aligns under the button no matter how the widget's
            // internal layout nests it (the first version used the raw bounds and
            // landed ~330 px left of the trigger).
            var originMatrix = _trigger.TransformToVisual(_anchor);
            var origin = originMatrix is null
                ? new Avalonia.Point(0, 0)
                : originMatrix.Value.Transform(default);

            var anchorRight = _anchor.Position.X + (int)((origin.X + trigger.Width) * scale);
            var anchorBottom = _anchor.Position.Y + (int)((origin.Y + trigger.Height) * scale);

            // Actual size once the window has laid out; the estimate before.
            // DIP -> px (Wave-14 follow-up: same defect class as WidgetPopupController —
            // Bounds is device-independent, the anchor math is physical px; the unscaled
            // re-position mis-placed the menu by ~1/1.78 of its size at 175 %).
            var menuWidth = _menu.IsVisible && _menu.Bounds.Width > 0
                ? (int)(_menu.Bounds.Width * scale)
                : (int)(EstimatedWidthDip * scale);
            var menuHeight = _menu.IsVisible && _menu.Bounds.Height > 0
                ? (int)(_menu.Bounds.Height * scale)
                : (int)(EstimatedHeightDip * scale);

            // Wave 5 review D: align the CARD's right edge — not the window's — with
            // the button's right edge. The window carries a MenuRingPaddingDip
            // transparent ring inside its right edge (shadow headroom); without the
            // correction the card sat ~10 px left of ▾ and the below-case gap read
            // as ~14 px instead of 4.
            var ringPx = (int)(MenuRingPaddingDip * scale);

            var x = anchorRight - menuWidth + ringPx;
            var y = anchorBottom + GapPx; // small gap under the button

            // Clamp floors (Wave 5 review G): monitors left/above the primary have
            // NEGATIVE work-area origins — floor at the work area, never at 0.
            var floorX = 0;
            var floorY = 0;

            if (screen is not null)
            {
                var work = screen.WorkingArea;
                floorX = work.X;
                floorY = work.Y;

                // No room below → flip above (the widget sits at the work area's
                // bottom edge, so this is the common case). Wave 5 review C: anchor
                // to the WIDGET window's top, not the ▾ button's — the ring's 10 px
                // then hang over the widget's top edge (transparent shadow headroom)
                // instead of cutting through the icon row; the card clears the whole
                // widget.
                if (y + menuHeight > work.Y + work.Height)
                    y = _anchor.Position.Y - menuHeight - GapPx;

                x = Math.Clamp(x, work.X + ScreenMarginPx,
                    Math.Max(work.X + ScreenMarginPx, work.X + work.Width - menuWidth - ScreenMarginPx));
                y = Math.Clamp(y, work.Y + ScreenMarginPx,
                    Math.Max(work.Y + ScreenMarginPx, work.Y + work.Height - menuHeight - ScreenMarginPx));
            }

            _menu.Position = new PixelPoint(Math.Max(x, floorX), Math.Max(y, floorY));
        }
        catch (Exception)
        {
            // Best-effort (same as FlyoutController): the menu still opens at its
            // default position; nothing here may throw into the property-changed path.
        }
    }
}