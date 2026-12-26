using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Eva.Shell.ViewModels;

namespace Eva.Shell.Views;

/// <summary>
/// Owner-child window for the widget's 📎, + and ⚙ popups. The controller owns
/// lifecycle and placement; this view owns only the shared window plumbing.
/// </summary>
public partial class WidgetPopupView : Window
{
    public WidgetPopupView()
    {
        InitializeComponent();

        AddHandler(InputElement.KeyDownEvent, OnKeyDown,
            RoutingStrategies.Bubble, handledEventsToo: true);

        MenuRing.PointerPressed += OnMenuRingPointerPressed;
        AddHandler(InputElement.PointerReleasedEvent, OnAnyPointerReleased,
            RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && CloseRequested is not null)
        {
            CloseRequested();
            e.Handled = true;
        }
    }

    private bool _pendingRingClose;

    public void SetKind(WidgetPopupKind kind)
    {
        AttachmentsPanel.IsVisible = kind == WidgetPopupKind.Attachments;
        AddPanel.IsVisible = kind == WidgetPopupKind.Add;
        SettingsPanel.IsVisible = kind == WidgetPopupKind.Settings;
    }

    private void OnMenuRingPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, MenuRing)
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        _pendingRingClose = true;
        e.Handled = true;
    }

    private void OnAnyPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_pendingRingClose)
            return;

        _pendingRingClose = false;
        CloseRequested?.Invoke();
        e.Handled = true;
    }

    public Action? CloseRequested { get; set; }
}
