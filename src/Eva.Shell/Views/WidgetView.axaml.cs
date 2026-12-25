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
/// Frameless always-on-top widget (§5.1 Wave-4 redesign). The code-behind contains ONLY
/// window plumbing (press-and-move dragging, the SE resize grip, state-class assignment);
/// all state/commands live in WidgetViewModel.
/// </summary>
public partial class WidgetView : Window
{
    private WidgetViewModel? _stateVm;

    public WidgetView()
    {
        InitializeComponent();

        // Drag anywhere on the widget chrome that is not an interactive control.
        AddHandler(PointerPressedEvent, OnPointerPressed, RoutingStrategies.Bubble);

        // §5.1 resizable: a frameless window has no WM resize border — the bottom-right
        // grip starts the OS resize drag (SouthEast corner). Handled=true keeps the
        // window's move-drag handler from stealing the same gesture.
        ResizeGrip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                return;
            e.Handled = true;
            BeginResizeDrag(WindowEdge.SouthEast, e);
        };
    }

    /// <summary>
    /// Deterministic state-class sync: the "recording" class on the ● button is assigned
    /// here, NOT via a dotted <c>Classes.x="{Binding}"</c> binding — those did not render
    /// in Avalonia 11.3.24 on elements that also carry a static <c>Classes</c> attribute
    /// (pixel-verified in earlier phases). Explicit assignment cannot silently no-op.
    /// </summary>
    public void BindStateClasses(WidgetViewModel viewModel)
    {
        _stateVm = viewModel;
        _stateVm.PropertyChanged += OnStateVmPropertyChanged;
        SyncStateClasses();
    }

    private void OnStateVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WidgetViewModel.IsRecording))
            SyncStateClasses();
    }

    private void SyncStateClasses()
    {
        if (_stateVm is null)
            return;

        SetStateClass(RecordButton, "recording", _stateVm.IsRecording);
    }

    private static void SetStateClass(Control control, string className, bool on)
    {
        if (on)
            control.Classes.Add(className);
        else
            control.Classes.Remove(className);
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