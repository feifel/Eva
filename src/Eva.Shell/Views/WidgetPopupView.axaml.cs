using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Eva.Shell.ViewModels;

namespace Eva.Shell.Views;

/// <summary>
/// Owner-child window for the widget's 📎, + and ⚙ popups — and, since the
/// Wave-14 follow-up, the three former in-widget overlay cards (Prompts, cache
/// picker, worklog confirm), which follow the same dedicated-window pattern. The
/// controller owns lifecycle and placement; this view owns only the shared window
/// plumbing (one panel visible per window instance — SetKind picks it).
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
        PromptsPanel.IsVisible = kind == WidgetPopupKind.Prompts;
        CachePanel.IsVisible = kind == WidgetPopupKind.Cache;
        WorklogConfirmPanel.IsVisible = kind == WidgetPopupKind.WorklogConfirm;

        // Window title — never painted (SystemDecorations=None, ShowInTaskbar=False):
        // a stable handle for the QA probes and window dumps, same precedent as the
        // region selector's "Eva region select".
        Title = kind switch
        {
            WidgetPopupKind.Attachments => "Eva attachments",
            WidgetPopupKind.Add => "Eva add menu",
            WidgetPopupKind.Settings => "Eva settings",
            WidgetPopupKind.Prompts => "Eva prompts",
            WidgetPopupKind.Cache => "Eva cache",
            WidgetPopupKind.WorklogConfirm => "Eva worklog confirm",
            _ => string.Empty,
        };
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
