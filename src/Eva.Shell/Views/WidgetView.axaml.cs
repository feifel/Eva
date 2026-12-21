using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Eva.Shell.Views;

/// <summary>
/// Frameless always-on-top widget (§5.1). The code-behind contains ONLY window
/// plumbing (press-and-move dragging); all state/commands live in WidgetViewModel.
/// </summary>
public partial class WidgetView : Window
{
    public WidgetView()
    {
        InitializeComponent();

        // §5.3 manager popup anchors to the ⋯ button (named elements — avoids # bindings).
        TemplateManagerPopup.PlacementTarget = TemplateManageButton;

        // Drag anywhere on the widget chrome that is not an interactive control.
        AddHandler(PointerPressedEvent, OnPointerPressed, RoutingStrategies.Bubble);
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        // Buttons/ComboBox/TextBox consume their own interactions — never steal them
        // for a move-drag (e.g. clicking ✕ must not drag the window).
        if (IsInteractiveSource(e))
            return;

        BeginMoveDrag(e);
    }

    private static bool IsInteractiveSource(PointerPressedEventArgs e)
    {
        for (var visual = e.Source as Visual; visual is not null; visual = visual.GetVisualParent() as Visual)
        {
            if (visual is Button or ToggleButton or ComboBox or TextBox)
                return true;
        }

        return false;
    }
}
