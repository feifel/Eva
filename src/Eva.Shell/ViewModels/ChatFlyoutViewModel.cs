using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Eva.Shell.ViewModels;

/// <summary>
/// Flyout window view model (§5.1) — pure display state for the streaming answer; the
/// stream itself is owned by WidgetViewModel, the window by FlyoutController. The only
/// local state is what is currently on screen.
/// </summary>
public sealed partial class ChatFlyoutViewModel : ObservableObject
{
    /// <summary>Wired by FlyoutController — keeps this VM free of Avalonia types.</summary>
    public Action? StopRequested { get; set; }

    public Action? CloseRequested { get; set; }

    public Action? OpenInChatRequested { get; set; }

    [ObservableProperty]
    private string _streamText = "";

    [ObservableProperty]
    private bool _isStreaming;

    [ObservableProperty]
    private string _statusText = "";

    [ObservableProperty]
    private string? _conversationId;

    /// <summary>"Open in Chat" deep-links the maximized view into this conversation.</summary>
    public bool CanOpenInChat => !string.IsNullOrEmpty(ConversationId);

    partial void OnConversationIdChanged(string? value) => OnPropertyChanged(nameof(CanOpenInChat));

    public string TitleText => Strings.Get("flyout.title");

    public string StopLabel => Strings.Get("flyout.stop");

    public string OpenInChatLabel => Strings.Get("flyout.openInChat");

    public string CloseTooltip => Strings.Get("flyout.close");

    public string OpenInChatTooltip => Strings.Get("flyout.openInChatTooltip");

    [RelayCommand]
    private void Stop() => StopRequested?.Invoke();

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();

    [RelayCommand]
    private void OpenInChat() => OpenInChatRequested?.Invoke();
}
