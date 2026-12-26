using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Eva.Shell.Views;

/// <summary>
/// ▾ actions menu — a dedicated borderless Topmost WINDOW (Wave 11 Path B). See the
/// XAML header for WHY it is not an Avalonia Popup (override-redirect click delivery
/// on this X11/KWin stack) and for the close-path contract owned by
/// <c>ActionsMenuController</c>.
/// </summary>
public partial class ActionsMenuView : Window
{
    public ActionsMenuView()
    {
        InitializeComponent();

        // Escape closes — the menu-side half. The widget window's own KeyDown carries
        // the widget-side half (the menu normally holds focus while open, but the
        // widget keeps focus whenever the menu never activated).
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && CloseRequested is not null)
            {
                CloseRequested();
                e.Handled = true;
            }
        };

        // Wave 5 review N-1: the transparent ring around the card is hit-testable
        // (Background="Transparent") but used to be a dead zone — a press whose
        // SOURCE is the ring itself (i.e. anywhere OUTSIDE the card) now dismisses
        // the menu; presses on the card's own controls have a different source and
        // still execute their commands. The close itself happens on RELEASE, not
        // press — see OnMenuRingPointerPressed for the X11 stale-grab rationale.
        MenuRing.PointerPressed += OnMenuRingPointerPressed;

        // Window-level release capture: X gives the press an implicit pointer grab
        // on this toplevel window, so the matching ButtonRelease is delivered here
        // even when the pointer has moved off the ring (or off the window). Bubble +
        // handledEventsToo so a child that marks the release handled can't starve us.
        AddHandler(InputElement.PointerReleasedEvent, OnAnyPointerReleased,
            RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private bool _pendingRingClose;

    private void OnMenuRingPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, MenuRing))
            return; // the press landed on the card (or one of its controls)

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        // ARM the close; do NOT unmap yet.
        // HOUSE RULE (X11, proven the hard way this wave): never unmap a window
        // synchronously inside its own press handler. X delivers a press with an
        // implicit pointer grab on the pressed window; unmapping while that grab is
        // live leaves it stale, and the NEXT click anywhere gets swallowed —
        // delivered to the hidden window at out-of-bounds coords (reproduced:
        // ring-close → next widget click lost → the click after that works; a
        // Background-priority post does NOT help because the ButtonRelease lands
        // ~80 ms later and the posted close fires ~16 ms in). Closing on RELEASE
        // sidesteps it: X clears the grab before the release is dispatched, so the
        // unmap happens after the grab is already gone.
        _pendingRingClose = true;
        e.Handled = true;
    }

    private void OnAnyPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_pendingRingClose)
            return;

        // Decision (drag-off-ring): close on ANY release while armed, not only when
        // the release lands back on the ring. The gesture started on the ring, the
        // X grab guarantees this window sees the release wherever the pointer is,
        // and "press outside → release → dismiss" matches click-outside semantics;
        // requiring the release back on the ring would leave the menu open after a
        // drag-off, which reads as broken. A stale armed flag (e.g. Escape closed
        // the menu between press and release) only fires one idempotent extra
        // CloseRequested.
        _pendingRingClose = false;
        CloseRequested?.Invoke();
        e.Handled = true;
    }

    /// <summary>Wired by ActionsMenuController — requests the menu to close.</summary>
    public Action? CloseRequested { get; set; }
}
