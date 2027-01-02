namespace Eva.Shell.ViewModels;

/// <summary>
/// Response flyout (§5.1: "response streams into the Chat tab — or a flyout if the
/// maximized view is closed"). The widget cannot observe the browser, so the flyout is
/// ALWAYS the widget-local response view; the Chat tab additionally picks the turn up
/// through the shared API (conversation-updated events). Implemented by FlyoutController
/// (owns the Avalonia window) — the interface stays Avalonia-free like IWindowActions.
/// All methods are called on the UI thread.
/// </summary>
public interface IChatFlyout
{
    /// <summary>User pressed Stop in the flyout — cancel the in-flight stream.</summary>
    event Action? StopRequested;

    /// <summary>Show/reset the flyout for a new turn (called before streaming starts).</summary>
    void StartTurn();

    /// <summary>Record the conversation id (chat-conversation frame) — enables Open-in-Chat.</summary>
    void SetConversation(string conversationId);

    /// <summary>Append one assistant token (chat-token frame).</summary>
    void AppendToken(string text);

    /// <summary>Turn completed (chat-done frame) — answer persisted by the backend.</summary>
    void Complete();

    /// <summary>Turn failed or was stopped — show the diagnostic.</summary>
    void Fail(string message);

    /// <summary>Hide the flyout (✕ minimize, popup close).</summary>
    void Hide();
}
