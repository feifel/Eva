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
/// Frameless always-on-top widget (§5.1). The code-behind contains ONLY window
/// plumbing (press-and-move dragging, state-class assignment); all state/commands
/// live in WidgetViewModel.
/// </summary>
public partial class WidgetView : Window
{
    private WidgetViewModel? _stateVm;

    public WidgetView()
    {
        InitializeComponent();

        // §5.3 manager popup anchors to the ⋯ button (named elements — avoids # bindings).
        TemplateManagerPopup.PlacementTarget = TemplateManageButton;

        // Drag anywhere on the widget chrome that is not an interactive control.
        AddHandler(PointerPressedEvent, OnPointerPressed, RoutingStrategies.Bubble);
    }

    /// <summary>
    /// Deterministic state-class sync (ui-review fixes 2–4): the "recording" class on
    /// the Talk chip + voice hint and the "transcribed" class on the prompt are
    /// assigned here, NOT via dotted <c>Classes.x="{Binding}"</c> bindings — those did
    /// not render in Avalonia 11.3.24 on elements that also carry a static
    /// <c>Classes</c> attribute (pixel-verified: the recording chip in
    /// qa/out/phase3-final/widget-recording-screenshot.png shows the live ● + elapsed
    /// but no border/fill). Explicit assignment cannot silently no-op.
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
            or nameof(WidgetViewModel.PromptHasTranscript)
            or nameof(WidgetViewModel.AudioTodoCapturing)
            or nameof(WidgetViewModel.AudioTodoEnabled))
            SyncStateClasses();
    }

    private void SyncStateClasses()
    {
        if (_stateVm is null)
            return;

        SetStateClass(TalkButton, "recording", _stateVm.IsRecording);
        SetStateClass(VoiceHintBlock, "recording", _stateVm.IsRecording);
        SetStateClass(PromptBox, "transcribed", _stateVm.PromptHasTranscript);

        // §5.4 Audio→TODO chip: red ● live treatment while capturing; the violet
        // "armed" border while enabled but the loop is not running (never both —
        // red means live and nothing else).
        SetStateClass(AudioTodoButton, "recording", _stateVm.AudioTodoCapturing);
        SetStateClass(AudioTodoButton, "audio-on",
            _stateVm.AudioTodoEnabled && !_stateVm.AudioTodoCapturing);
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
