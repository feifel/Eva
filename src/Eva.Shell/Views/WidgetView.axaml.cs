using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Eva.Shell.ViewModels;

namespace Eva.Shell.Views;

/// <summary>
/// Frameless always-on-top widget (§5.1 Wave-4 redesign, Wave-10 window behaviour,
/// Wave-11 ▾-menu window). The code-behind contains ONLY window plumbing — resize on
/// every edge, drag-anywhere with a movement threshold, the SE resize grip, the ▾
/// actions menu window's Escape-to-close and the state-class assignment; all state/commands
/// live in WidgetViewModel.
/// </summary>
public partial class WidgetView : Window
{
    /// <summary>
    /// Drag threshold (Wave 10 item 6): the pointer must move this far before the press
    /// becomes a window move — below it an ordinary click fires (the harness's XTEST
    /// clicks are the regression net). 6 px ≈ one trackpad flick.
    /// </summary>
    private const double DragThresholdPx = 6.0;

    /// <summary>
    /// Resize hit-zone depth (Wave 10 item 1): ~6 px zones INSIDE the existing root
    /// margins (8,6,8,6) — the top/bottom zones touch the content grid exactly at its
    /// boundary and the left/right zones stay 2 px clear of it, so NO control is ever
    /// covered. The bottom-right grip stays the visible affordance.
    /// </summary>
    private const double ResizeZonePx = 6.0;

    private WidgetViewModel? _stateVm;

    // Drag-anywhere state (Wave 10 item 6): the press point (null = no pending drag),
    // the cached press event (BeginMoveDrag takes PointerPressedEventArgs — the X11
    // backend only reads its Pointer to RELEASE the capture and moves with the CURRENT
    // cursor position, so reusing the press event is safe) and the started flag.
    private Point? _dragOrigin;
    private PointerPressedEventArgs? _dragOriginPressed;
    private bool _dragStarted;

    // Latch for the left-button state (Wave-10 fix round, review MUST-1): captured from
    // the PRESS event and cleared ONLY on release. OnPointerMoved consults this latch,
    // NOT a live per-motion button query — synthetic XTEST injection (empty button mask)
    // and transient state lag on real hardware both made a live query clear the pending
    // drag mid-gesture, silently killing the move (the reviewer could never move the
    // window live). The latch keeps the gesture alive for its whole duration.
    private bool _dragButtonLatched;

    public WidgetView()
    {
        InitializeComponent();

        // Wave 10 items 1+6 — resize on every edge AND drag-anywhere with a threshold.
        // Both gestures start from the SAME press handler (OnPointerPressed); the move
        // itself starts in OnPointerMoved once the threshold is crossed. The release
        // handler only resets the drag state.
        // handledEventsToo=true is LOAD-BEARING (Wave-10 fix round, MUST-1): Avalonia's
        // Button marks PointerPressed/Released as Handled, so a plain BUBBLE handler
        // never sees a press on ANY button (▾/●/🎤/icons — the natural drag targets);
        // the drag-anywhere gesture silently did not exist for them. With handledEvents
        // -Too the root handler sees every press; text input is still excluded via
        // IsTextInputSource and the ResizeGrip keeps its dedicated handler (the grip
        // subtree is skipped below so BeginResizeDrag never double-fires).
        AddHandler(PointerPressedEvent, OnPointerPressed, RoutingStrategies.Bubble, true);
        AddHandler(PointerMovedEvent, OnPointerMoved, RoutingStrategies.Bubble, true);
        AddHandler(PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Bubble, true);

        // §5.1 resizable: the bottom-right grip stays the visible affordance — it keeps
        // its dedicated SouthEast resize (Handled=true keeps the edge/drag handlers from
        // stealing the same gesture).
        ResizeGrip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                return;
            e.Handled = true;
            BeginResizeDrag(WindowEdge.SouthEast, e);
        };

        // Unified send semantics (matches the Blazor chat composer, ChatPanel.razor):
        // Enter SENDS the prompt, Shift+Enter inserts a line break. Tunnel (preview)
        // registration: the TextBox's own Enter plumbing marks the bubbling KeyDown
        // handled/absorbed before a bubble handler on the control sees it (verified
        // empirically — bubble KeyDown fired for every character but never for Enter).
        PromptBox.AddHandler(KeyDownEvent, OnPromptKeyDown, RoutingStrategies.Tunnel);

        // Wave 11 Path B — Escape closes the ▾ actions menu window (ActionsMenuView,
        // owned by ActionsMenuController). The menu normally holds focus while open (it
        // activates on show), but if focus sits here instead, Escape must still close
        // it. The menu window handles its own KeyDown too — either way: Escape closes.
        KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Escape
                && DataContext is WidgetViewModel vm && vm.IsActionsOpen)
            {
                vm.IsActionsOpen = false;
                e.Handled = true;
            }
        };
    }

    /// <summary>
    /// Enter sends the prompt (▷ quick chat), Shift+Enter inserts a line break —
    /// the same contract as the Blazor chat composer. The command gate
    /// (AllowConcurrentExecutions = false + IsBusy check) covers a send already
    /// in flight; a bare Enter is marked handled so no newline lands in the box.
    /// </summary>
    private void OnPromptKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            return;

        e.Handled = true;
        if (DataContext is WidgetViewModel vm)
        {
            vm.QuickSendCommand.Execute(null);
        }
    }

    /// <summary>
    /// Deterministic state-class sync: the "recording" class on the ● and 🎤 buttons is
    /// assigned here, NOT via a dotted <c>Classes.x="{Binding}"</c> binding — those did
    /// not render in Avalonia 11.3.24 on elements that also carry a static
    /// <c>Classes</c> attribute (pixel-verified in earlier phases). Explicit assignment
    /// cannot silently no-op.
    /// </summary>
    public void BindStateClasses(WidgetViewModel viewModel)
    {
        _stateVm = viewModel;
        _stateVm.PropertyChanged += OnStateVmPropertyChanged;
        SyncStateClasses();
    }

    private void OnStateVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WidgetViewModel.IsRecording)
            or nameof(WidgetViewModel.IsVoiceRecording))
        {
            SyncStateClasses();
        }
    }

    private void SyncStateClasses()
    {
        if (_stateVm is null)
            return;

        SetStateClass(RecordButton, "recording", _stateVm.IsRecording);
        SetStateClass(MicButton, "recording", _stateVm.IsVoiceRecording);
        // Wave-10 fix round (optional polish): while a ● capture owns the shared mic the
        // 🎤 chip dims so the collision is visible BEFORE the click (the honest conflict
        // hint still answers a click).
        SetStateClass(MicButton, "mic-muted",
            _stateVm.IsRecording && !_stateVm.IsVoiceRecording);
    }

    private static void SetStateClass(Control control, string className, bool on)
    {
        if (on)
            control.Classes.Add(className);
        else
            control.Classes.Remove(className);
    }

    // -- Wave 10 item 1 — resize on every edge/corner -------------------------------------

    /// <summary>Wave-11 root-cause defense: only react to pointer events whose visual
    /// root is THIS widget window. Events originating in another window (the ▾ menu
    /// window, a flyout) were observed reaching these handlers on this X11/KWin stack —
    /// acting on them made the widget's edge-resize/drag fire for foreign presses
    /// (BeginResizeDrag/BeginMoveDrag → Pointer.Capture(null) on the SHARED primary
    /// mouse device), which silently killed the foreign window's button clicks.</summary>
    private bool IsOwnWindowPointerEvent(PointerEventArgs e)
        => ReferenceEquals((e.Source as Visual)?.GetVisualRoot(), this);

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsOwnWindowPointerEvent(e))
            return;
        _dragStarted = false;
        _dragOrigin = null;
        _dragOriginPressed = null;
        _dragButtonLatched = false;

        // The dedicated grip handler owns its corner (it sets Handled=true and calls
        // BeginResizeDrag); this handledEventsToo pass must not double-fire the same
        // gesture — skip anything inside the grip subtree.
        if (e.Source is Visual src && IsWithinVisual(src, ResizeGrip))
            return;

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        var position = e.GetCurrentPoint(this).Position;

        // Edges AND corners resize (~6 px zones inside the existing margins, so no
        // control is ever covered). Corners take precedence over edges.
        if (ResizeEdgeAt(position) is { } edge)
        {
            e.Handled = true;
            BeginResizeDrag(edge, e);
            return;
        }

        // Wave 10 item 6 — drag anywhere EXCEPT text input: the prompt keeps caret/
        // selection semantics and is never drag-hijacked. Everything else (icons,
        // buttons, empty areas) becomes a move drag once the threshold is crossed;
        // ordinary clicks (no movement) still fire — the Button's Click is killed by
        // the pointer-capture release BeginMoveDrag performs on X11 (see OnPointerMoved).
        if (IsTextInputSource(e))
            return;

        _dragOrigin = position;
        _dragOriginPressed = e;
        _dragButtonLatched = true; // latch the press-time button state (MUST-1)
    }

    private WindowEdge? ResizeEdgeAt(Point p)
    {
        var west = p.X < ResizeZonePx;
        var east = p.X > Bounds.Width - ResizeZonePx;
        var north = p.Y < ResizeZonePx;
        var south = p.Y > Bounds.Height - ResizeZonePx;

        if (north && west) return WindowEdge.NorthWest;
        if (north && east) return WindowEdge.NorthEast;
        if (south && west) return WindowEdge.SouthWest;
        if (south && east) return WindowEdge.SouthEast;
        if (west) return WindowEdge.West;
        if (east) return WindowEdge.East;
        if (north) return WindowEdge.North;
        if (south) return WindowEdge.South;
        return null;
    }

    // -- Wave 10 item 6 — drag anywhere past a small threshold ------------------------------

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!IsOwnWindowPointerEvent(e))
            return;
        // MUST-1: consult the PRESS-time latch, never a live per-motion button query —
        // synthetic input (empty mask) and hardware state lag made a live query drop the
        // pending drag mid-gesture. The latch is cleared only by OnPointerReleased.
        if (_dragOrigin is null || _dragStarted || !_dragButtonLatched)
            return;

        var position = e.GetCurrentPoint(this).Position;
        var dx = position.X - _dragOrigin.Value.X;
        var dy = position.Y - _dragOrigin.Value.Y;
        if (dx * dx + dy * dy < DragThresholdPx * DragThresholdPx)
            return;

        // Threshold crossed — start the OS move drag with the CACHED press event: the
        // X11 backend sends _NET_WM_MOVERESIZE at the CURRENT cursor position and
        // releases the pointer capture (Button.OnPointerCaptureLost clears IsPressed)
        // → the button's Click can no longer fire on release. _dragStarted blocks
        // re-entry for the rest of the gesture (Windows' modal DragMove loop included).
        _dragStarted = true;
        _dragOrigin = null;
        if (_dragOriginPressed is { } press)
            BeginMoveDrag(press);
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!IsOwnWindowPointerEvent(e))
            return;
        _dragOrigin = null;
        _dragOriginPressed = null;
        _dragStarted = false;
        _dragButtonLatched = false;
    }

    /// <summary>True when the press came from (inside) a TextBox — the prompt and the
    /// worklog ticket field keep caret/selection semantics (Wave 10 item 6). Buttons are
    /// NO LONGER excluded: pressing an icon/button and dragging past the threshold moves
    /// the window (Wave 10 changed the Wave-4 behaviour on purpose).</summary>
    private static bool IsTextInputSource(PointerPressedEventArgs e)
    {
        for (var visual = e.Source as Visual; visual is not null; visual = visual.GetVisualParent() as Visual)
        {
            if (visual is TextBox)
                return true;
        }

        return false;
    }

    /// <summary>True when <paramref name="source"/> IS or is INSIDE <paramref name="ancestor"/>
    /// (visual-tree ancestor walk — the ResizeGrip's dot-cluster children count).</summary>
    private static bool IsWithinVisual(Visual source, Visual ancestor)
    {
        for (var visual = source; visual is not null; visual = visual.GetVisualParent() as Visual)
        {
            if (ReferenceEquals(visual, ancestor))
                return true;
        }

        return false;
    }
}
