using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Eva.Shell.Views;

/// <summary>
/// Response flyout window (§5.1). Code-behind contains ONLY window plumbing
/// (press-and-move dragging) — state/commands live in ChatFlyoutViewModel, lifecycle
/// in FlyoutController. Same drag contract as WidgetView: interactive controls
/// (buttons, text boxes) never start a move-drag.
/// </summary>
public partial class FlyoutView : Window
{
    public FlyoutView()
    {
        InitializeComponent();

        AddHandler(PointerPressedEvent, OnPointerPressed, RoutingStrategies.Bubble);
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        if (IsInteractiveSource(e))
            return;

        BeginMoveDrag(e);
    }

    private static bool IsInteractiveSource(PointerPressedEventArgs e)
    {
        for (var visual = e.Source as Visual; visual is not null; visual = visual.GetVisualParent() as Visual)
        {
            if (visual is Button or ToggleButton or TextBox or ComboBox)
                return true;
        }

        return false;
    }
}
