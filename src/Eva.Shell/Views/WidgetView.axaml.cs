using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Eva.Shell.Services;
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

        // Wave 13 — ✥ move handle (user request): press-and-drag relocates the whole
        // window from one dedicated spot (BeginMoveDrag; a plain click is a no-op —
        // the threshold-free OS move loop simply never moves without pointer motion).
        MoveButton.PointerPressed += (_, e) =>
        {
            if (!IsOwnWindowPointerEvent(e))
                return;
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                return;
            e.Handled = true;
            BeginMoveDrag(e);
        };

        // Wave 13 — top-left resize corner (user request): transparent NorthWest grip
        // (no icon — the SizeAll cursor is the affordance), mirroring the bottom-right
        // ResizeGrip. Handled=true keeps the edge/drag handlers from double-firing.
        TopLeftGrip.PointerPressed += (_, e) =>
        {
            if (!IsOwnWindowPointerEvent(e))
                return;
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                return;
            e.Handled = true;
            StartNorthWestResize(e);
        };
        PointerMoved += OnNorthWestDragMoved;
        PointerReleased += EndNorthWestDrag;
        // review m2: a lost capture (Alt+Tab, UAC, foreign process) must END the NW drag
        // — otherwise every hover PointerMoved keeps resizing from the stale origin.
        PointerCaptureLost += (_, _) => _nwDragging = false;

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
        else if (e.PropertyName == nameof(WidgetViewModel.IsCompact))
        {
            // DEFER (Wave-13 diag evidence): the IsVisible bindings on rows 1-2 only
            // activate when the window SHOWS — later than this subscription — so a
            // synchronous ApplyCompactLayout here would measure the STILL-VISIBLE rows
            // (measured 142.29 DIP = full height; the compact window never shrank).
            // Posting to the dispatcher runs after the click's dispatch completes, i.e.
            // after every binding has applied its visibility change.
            var compact = _stateVm?.IsCompact ?? false;
            Dispatcher.UIThread.Post(() => ApplyCompactLayout(compact));
        }
    }

    // -- Wave 13 — compact mode (🗕/🗗) --------------------------------------------------

    /// <summary>Pre-compact size, remembered so the restore brings the FULL widget back
    /// exactly as the user left it (default 400×156 when never resized).</summary>
    private double _preCompactWidth = 400;
    private double _preCompactHeight = 156;

    /// <summary>True once the compact branch actually applied (review N2): the restore
    /// may only re-assign the captured size when compact mode really ran — a stale
    /// double-toggle (caught by the m1 guard) must not clobber a user-resized window
    /// with the defaults.</summary>
    private bool _compactApplied;

    /// <summary>Retry budget for the compact layout: the row-visibility bindings only
    /// activate once the window shows, so on the very first toggle the posted callback
    /// can still see the rows visible (measured 142.28 DIP = full height). Re-posting
    /// until the rows actually hid is self-healing whatever causes the delay.</summary>
    private int _compactRetryCount;

    /// <summary>Compact layout: shrink the window to the measured icon-row height, park
    /// it bottom-right and gate resizing; on restore put the full size back and pull the
    /// corner up/left until the FULL widget fits the work area ("reposition so that the
    /// full widget is visible again" — the user's request). Driven by IsCompact.</summary>
    private void ApplyCompactLayout(bool compact)
    {
        // Stale-callback guard (review m1): the posted callbacks capture the state at
        // change time; a rapid re-toggle makes them stale (a retry would then apply the
        // COMPACT size while the live state is full — and poison _preCompact*). The
        // live state always wins.
        if ((_stateVm?.IsCompact ?? false) != compact)
        {
            _compactRetryCount = 0;
            return;
        }

        if (compact && Row1Grid.IsVisible && _compactRetryCount < 20)
        {
            // Rows not hidden yet — the visibility bindings have not applied (see
            // OnStateVmPropertyChanged). Re-check shortly instead of measuring stale.
            _compactRetryCount++;
            var next = compact;
            Dispatcher.UIThread.Post(() => ApplyCompactLayout(next));
            return;
        }

        _compactRetryCount = 0;
        if (compact)
        {
            _preCompactWidth = Width;
            _preCompactHeight = Height;
            CanResize = false;
            MinHeight = 0;
            UpdateLayout(); // rows 1-2 hide via the IsCompact bindings
            // Height = the AUTO icon row's measured height + root margin (6+6) + border
            // (1+1). NOT MainGrid's height: row 1 is a STAR row and keeps filling the
            // window's remainder even with its child hidden (measured 142.28 DIP = the
            // full height — pixel-proven 2027-01-02), so the star row must not feed the
            // compact size. The Auto row hugs its content in every layout state.
            Height = Math.Ceiling(IconRowGrid.Bounds.Height) + 14;
            WidgetPlacement.PlaceBottomRight(this);
            _compactApplied = true;
        }
        else
        {
            // review M1: compact gated CanResize OFF — the restore branch MUST put it
            // back, or every BeginResizeDrag (bottom-right grip + edge zones) silently
            // no-ops for the rest of the process (Avalonia gates the resize drag on
            // IsResizable). Pixel-proven failure mode, 2027-01-02.
            CanResize = true;
            MinHeight = 156;
            if (_compactApplied) // review N2: only restore the captured size when compact ran
            {
                Width = _preCompactWidth;
                Height = _preCompactHeight;
                _compactApplied = false;
            }
            WidgetPlacement.ClampIntoWorkArea(this);
        }
    }

    // -- Wave 13 — top-left resize corner (manual drag loop) ------------------------
    //
    // BeginResizeDrag(NorthWest) is a no-op on this frameless Windows window for the
    // NorthWest edge (pixel-proven 2027-01-02: the grip handler fires, the loop starts,
    // the rect never changes — while BeginMoveDrag on the same window works). The
    // bottom-right grip keeps using BeginResizeDrag(SouthEast); the top-left corner gets
    // an explicit, platform-independent loop: capture the pointer, then drive
    // Width/Height/Position from the cursor delta with the min-size clamp.

    private bool _nwDragging;
    private PixelPoint _nwPressScreen;
    private double _nwStartWidth;
    private double _nwStartHeight;
    private PixelPoint _nwStartLeft;
    private double _nwScale; // captured at press — a mid-drag monitor change must not
                             // mix old-scale press origin with new-scale deltas (review m2)

    private void StartNorthWestResize(PointerPressedEventArgs e)
    {
        if (_stateVm is { IsCompact: true })
            return; // compact mode gates resizing (same contract as CanResize=false)

        _nwDragging = true;
        var dip = e.GetCurrentPoint(this).Position;
        _nwScale = WidgetPlacement.TryGetScaling(this);
        _nwPressScreen = new PixelPoint(
            Position.X + (int)Math.Round(dip.X * _nwScale),
            Position.Y + (int)Math.Round(dip.Y * _nwScale));
        _nwStartWidth = Width;
        _nwStartHeight = Height;
        _nwStartLeft = Position;
        e.Pointer.Capture(this);
    }

    private void OnNorthWestDragMoved(object? sender, PointerEventArgs e)
    {
        if (!_nwDragging)
            return;
        if (!IsOwnWindowPointerEvent(e))
            return;

        // The cursor is read in WINDOW-RELATIVE coordinates, which drift while the window
        // moves under it — feeding that delta back made the window run away (measured
        // +208 DIP on a 45 DIP drag). Reconstruct the cursor's SCREEN position instead
        // (window position + relative position, both in physical px) and derive the total
        // delta from the FIXED press origin — no feedback path.
        var curDip = e.GetCurrentPoint(this).Position;
        var curScreen = new PixelPoint(
            Position.X + (int)Math.Round(curDip.X * _nwScale),
            Position.Y + (int)Math.Round(curDip.Y * _nwScale));
        var dxDip = (curScreen.X - _nwPressScreen.X) / _nwScale;
        var dyDip = (curScreen.Y - _nwPressScreen.Y) / _nwScale;

        // Dragging the NW corner OUT (left/up) grows the window; IN (right/down) shrinks
        // it — the right/bottom edges stay pinned while left/top follow the cursor.
        var newWidth = Math.Max(MinWidth, _nwStartWidth - dxDip);
        var newHeight = Math.Max(MinHeight, _nwStartHeight - dyDip);

        Width = newWidth;
        Height = newHeight;
        Position = new PixelPoint(
            _nwStartLeft.X + (int)Math.Round((_nwStartWidth - newWidth) * _nwScale),
            _nwStartLeft.Y + (int)Math.Round((_nwStartHeight - newHeight) * _nwScale));
    }

    private void EndNorthWestDrag(object? sender, PointerReleasedEventArgs e)
    {
        if (!_nwDragging)
            return;
        _nwDragging = false;
        e.Pointer.Capture(null);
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

        // The dedicated grip handlers own their corners (they set Handled=true and call
        // BeginResizeDrag/BeginMoveDrag); this handledEventsToo pass must not double-fire
        // the same gesture — skip anything inside a grip subtree.
        if (e.Source is Visual src && (IsWithinVisual(src, ResizeGrip) || IsWithinVisual(src, TopLeftGrip)))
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
