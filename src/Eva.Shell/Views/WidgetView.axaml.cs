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
/// every edge, drag-anywhere with a movement threshold, the four transparent corner-resize grips, the ▾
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
    /// covered. The four TRANSPARENT corner grips own the corners (manual loop — see
    /// StartCornerResize), so this zone effectively covers the cardinal edges.
    /// </summary>
    private const double ResizeZonePx = 6.0;

    /// <summary>SINGLE SOURCE OF TRUTH for the widget's minimum height in DIP
    /// (review NIT #5, 2027-01-02): the default height equals it too (the content
    /// hugs the minimum). Referenced by the code-behind sites (_preCompactHeight,
    /// the MinHeight restore in ApplyCompactLayout). The XAML literals on the
    /// &lt;Window&gt; element (Height/MinHeight) MIRROR this const — x:Static from
    /// AXAML into a code-behind const works but couples the XAML load to this type
    /// for two literals, so the mirror sites carry a cross-reference comment
    /// instead (WidgetView.axaml lines 7-8, Program.cs startup comment). Change
    /// the height HERE and at those three mirror sites together.</summary>
    public const double WidgetMinHeightDip = 118;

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
        // IsTextInputSource and each corner grip keeps its dedicated handler (the grip
        // subtrees are skipped below so the edge/drag path never double-fires).
        AddHandler(PointerPressedEvent, OnPointerPressed, RoutingStrategies.Bubble, true);
        AddHandler(PointerMovedEvent, OnPointerMoved, RoutingStrategies.Bubble, true);
        AddHandler(PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Bubble, true);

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

        // FOUR transparent resize corners (Wave 13 top-left; user request 2027-01-02:
        // all four corners get the same icon-less treatment — the visible SE dot cluster
        // is gone). Every corner runs the manual loop (StartCornerResize): Handled=true
        // keeps the edge/drag handlers from double-firing the same gesture.
        foreach (var (grip, edge) in new (Border, WindowEdge)[]
                 {
                     (TopLeftGrip, WindowEdge.NorthWest),
                     (TopRightGrip, WindowEdge.NorthEast),
                     (BottomLeftGrip, WindowEdge.SouthWest),
                     (BottomRightGrip, WindowEdge.SouthEast),
                 })
        {
            grip.PointerPressed += (_, e) =>
            {
                if (!IsOwnWindowPointerEvent(e))
                    return;
                if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                    return;
                // Compact gates resizing (same contract as CanResize=false): do NOT
                // consume the press — Handled stays false so the event bubbles to the
                // root drag-anywhere handler and a corner drag MOVES the window
                // (review NIT #3: the old Handled=true here + StartCornerResize's
                // IsCompact bail-out left the four 8×8 corners dead for resize AND
                // move while compact).
                if (_stateVm is { IsCompact: true })
                    return;
                e.Handled = true;
                StartCornerResize(edge, e);
            };
        }
        PointerMoved += OnCornerDragMoved;
        PointerReleased += EndCornerDrag;
        // review m2: a lost capture (Alt+Tab, UAC, foreign process) must END the drag
        // — otherwise every hover PointerMoved keeps resizing from the stale origin.
        PointerCaptureLost += (_, _) => _cornerDragging = false;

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
    /// exactly as the user left it (default 400×118 when never resized — the prompt-area
    /// height matches the button clusters, user request 2027-01-02).</summary>
    private double _preCompactWidth = 400;
    private double _preCompactHeight = WidgetMinHeightDip;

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
            MinHeight = WidgetMinHeightDip; // == the XAML MinHeight mirror (NIT #5)
            if (_compactApplied) // review N2: only restore the captured size when compact ran
            {
                Width = _preCompactWidth;
                Height = _preCompactHeight;
                _compactApplied = false;
            }
            WidgetPlacement.ClampIntoWorkArea(this);
        }
    }

    // -- Wave 13 / 2027-01-02 — corner resize (manual drag loop, ALL FOUR corners) --
    //
    // BeginResizeDrag(NorthWest) is a no-op on this frameless Windows window for the
    // NorthWest edge (pixel-proven 2027-01-02: the grip handler fires, the loop starts,
    // the rect never changes — while BeginMoveDrag on the same window works). The user
    // request of 2027-01-02 extended the icon-less corner treatment to ALL FOUR corners
    // (the visible SE dot cluster is gone), so every corner gets this explicit,
    // platform-independent loop: capture the pointer, then drive Width/Height/Position
    // from the cursor delta with the min-size clamp and a work-area clamp.

    private bool _cornerDragging;
    private WindowEdge _cornerEdge;
    private PixelPoint _cornerPressScreen;
    private double _cornerStartWidth;
    private double _cornerStartHeight;
    private PixelPoint _cornerStartPos;
    private double _cornerScale; // captured at press — a mid-drag monitor change must not
                                 // mix old-scale press origin with new-scale deltas (review m2)

    private void StartCornerResize(WindowEdge corner, PointerPressedEventArgs e)
    {
        if (_stateVm is { IsCompact: true })
            return; // compact mode gates resizing (same contract as CanResize=false)

        _cornerDragging = true;
        _cornerEdge = corner;
        var dip = e.GetCurrentPoint(this).Position;
        _cornerScale = WidgetPlacement.TryGetScaling(this);
        _cornerPressScreen = new PixelPoint(
            Position.X + (int)Math.Round(dip.X * _cornerScale),
            Position.Y + (int)Math.Round(dip.Y * _cornerScale));
        _cornerStartWidth = Width;
        _cornerStartHeight = Height;
        _cornerStartPos = Position;
        e.Pointer.Capture(this);
    }

    private void OnCornerDragMoved(object? sender, PointerEventArgs e)
    {
        if (!_cornerDragging)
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
            Position.X + (int)Math.Round(curDip.X * _cornerScale),
            Position.Y + (int)Math.Round(curDip.Y * _cornerScale));
        var dxDip = (curScreen.X - _cornerPressScreen.X) / _cornerScale;
        var dyDip = (curScreen.Y - _cornerPressScreen.Y) / _cornerScale;

        // Per-corner math: the DRAGGED corner follows the cursor (its edges move with
        // dx/dy), the OPPOSITE edges stay pinned. Dragging a corner OUT grows the window,
        // IN shrinks it — clamped to MinWidth/MinHeight (never inverts). posDX/posDY are
        // the movement of the window's top-left corner, in DIPs (0 for pinned edges).
        double posDX = 0, posDY = 0;
        switch (_cornerEdge)
        {
            case WindowEdge.NorthWest:
                Width = Math.Max(MinWidth, _cornerStartWidth - dxDip);
                Height = Math.Max(MinHeight, _cornerStartHeight - dyDip);
                posDX = _cornerStartWidth - Width;
                posDY = _cornerStartHeight - Height;
                break;
            case WindowEdge.NorthEast:
                Width = Math.Max(MinWidth, _cornerStartWidth + dxDip);
                Height = Math.Max(MinHeight, _cornerStartHeight - dyDip);
                posDY = _cornerStartHeight - Height;
                break;
            case WindowEdge.SouthWest:
                Width = Math.Max(MinWidth, _cornerStartWidth - dxDip);
                Height = Math.Max(MinHeight, _cornerStartHeight + dyDip);
                posDX = _cornerStartWidth - Width;
                break;
            default: // SouthEast — x,y pinned, size follows the cursor
                Width = Math.Max(MinWidth, _cornerStartWidth + dxDip);
                Height = Math.Max(MinHeight, _cornerStartHeight + dyDip);
                break;
        }

        var position = new PixelPoint(
            _cornerStartPos.X + (int)Math.Round(posDX * _cornerScale),
            _cornerStartPos.Y + (int)Math.Round(posDY * _cornerScale));

        // Work-area clamp: keep the window fully inside the work area of the screen it
        // lives on — a corner dragged past the screen edge stops at the edge instead of
        // parking the window half off-screen (same contract as WidgetPlacement).
        var screen = Screens?.ScreenFromWindow(this) ?? Screens?.Primary;
        if (screen is not null)
        {
            var workArea = screen.WorkingArea;
            var scale = screen.Scaling > 0 ? screen.Scaling : 1.0;
            var widthPx = (int)Math.Ceiling(Width * scale);
            var heightPx = (int)Math.Ceiling(Height * scale);
            position = new PixelPoint(
                Math.Clamp(position.X, workArea.X, workArea.X + Math.Max(0, workArea.Width - widthPx)),
                Math.Clamp(position.Y, workArea.Y, workArea.Y + Math.Max(0, workArea.Height - heightPx)));
        }

        Position = position;
    }

    private void EndCornerDrag(object? sender, PointerReleasedEventArgs e)
    {
        if (!_cornerDragging)
            return;
        _cornerDragging = false;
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

        // The dedicated grip handlers own their corners — but ONLY when they actually
        // consume the press (Handled=true). In compact mode a grip deliberately leaves
        // the press unhandled so this handler turns it into a move-drag (review NIT #3);
        // buttons also mark presses handled, so the consumed check must stay combined
        // with the subtree check.
        if (e.Handled && e.Source is Visual src &&
            (IsWithinVisual(src, TopLeftGrip) || IsWithinVisual(src, TopRightGrip)
             || IsWithinVisual(src, BottomLeftGrip) || IsWithinVisual(src, BottomRightGrip)))
            return;

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        var position = e.GetCurrentPoint(this).Position;

        // Edges AND corners resize (~6 px zones inside the existing margins, so no
        // control is ever covered). Corners take precedence over edges. Compact gates
        // ALL resizing (the CanResize=false contract): in compact a corner/edge press
        // falls through to the drag-anywhere latch below.
        if (ResizeEdgeAt(position) is { } edge && !(_stateVm is { IsCompact: true }))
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

    /// <summary>True when the press came from (inside) a TextBox — the prompt keeps
    /// caret/selection semantics (Wave 10 item 6; the worklog ticket field moved into
    /// the WidgetPopupView window in the Wave-14 follow-up). Buttons are NO LONGER
    /// excluded: pressing an icon/button and dragging past the threshold moves the
    /// window (Wave 10 changed the Wave-4 behaviour on purpose).</summary>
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
    /// (visual-tree ancestor walk — generic over the corner grips' subtrees).</summary>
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
