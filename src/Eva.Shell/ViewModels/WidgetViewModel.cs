using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Eva.Shell.Services;

namespace Eva.Shell.ViewModels;

/// <summary>
/// Widget view model (§5.1) — THIN CLIENT: every rendered value arrives via the backend
/// REST/SSE API; no business logic lives here. Phase 2 brings the one-line prompt to
/// life: Send streams a chat turn (POST /api/chat/stream) into the response flyout,
/// 📋 Text attaches the clipboard, and the template dropdown is editable with
/// backend-rendered placeholder previews. Partial/Screen/Talk and the recording
/// toggles stay inert until their phases (8/8/3/4).
/// </summary>
public partial class WidgetViewModel : ObservableObject
{
    /// <summary>Counter id → glyph (presentation mapping; ids come from the API).</summary>
    private static readonly IReadOnlyDictionary<string, string> Glyphs = new Dictionary<string, string>
    {
        ["mail"] = "✉",
        ["teams"] = "💬",
        ["jira_new"] = "🎫",
        ["roadmap_ready"] = "🗺",
    };

    private readonly IWindowActions _window;
    private readonly IBrowserLauncher _browser;
    private readonly ShellConfig _config;
    private readonly IStateApiClient _state;
    private readonly IChatApiClient _chat;
    private readonly ITemplateApiClient _templates;
    private readonly IClipboardService _clipboard;
    private readonly IChatFlyout _flyout;

    /// <summary>True while the template collection is being rebuilt (B1): Clear()+re-Add
    /// fires OnSelectedTemplateChanged for the re-created option even though the user's
    /// selection is unchanged — without the guard that would overwrite PromptText.</summary>
    private bool _suppressPromptFill;

    /// <summary>Current turn's stream (Stop in the flyout cancels it).</summary>
    private CancellationTokenSource? _sendCts;

    /// <summary>Guards FillPromptFromTemplateAsync: only the newest template render may
    /// write the prompt (fast successive selections must not interleave).</summary>
    private int _templateFillSeq;

    /// <summary>Conversation continued across sends within this widget session; the
    /// Chat tab offers explicit "new conversation" (§5.5).</summary>
    private string? _currentConversationId;

    public ObservableCollection<CounterTileViewModel> Counters { get; } = [];
    public ObservableCollection<TemplateOption> Templates { get; } = [];

    [ObservableProperty]
    private TemplateOption? _selectedTemplate;

    [ObservableProperty]
    private string _promptText = "";

    [ObservableProperty]
    private bool _isConnected = true;

    [ObservableProperty]
    private bool _screenRecording;

    [ObservableProperty]
    private bool _audioRecording;

    [ObservableProperty]
    private string _statusText = "";

    [ObservableProperty]
    private string _versionText = "";

    [ObservableProperty]
    private bool _isSending;

    /// <summary>Clipboard text attached to the next prompt (§5.2 📋 Text) — null when none.</summary>
    [ObservableProperty]
    private string? _pendingClipboardText;

    /// <summary>Drives the template manager Popup (bound TwoWay in WidgetView.axaml).</summary>
    [ObservableProperty]
    private bool _templateManagerOpen;

    /// <summary>Lazy template manager (CRUD + preview) — created on first open.
    /// Observable so the popup's DataContext binding picks it up.</summary>
    [ObservableProperty]
    private TemplateManagerViewModel? _manager;

    // -- Localized labels (§10) ---------------------------------------------------------
    public string AppTitle => Strings.Get("app.title");
    public string PromptPlaceholder => Strings.Get("prompt.placeholder");
    public string TemplatePlaceholder => Strings.Get("template.placeholder");
    public string SendLabel => Strings.Get("button.send");
    public string AttachPartialLabel => Strings.Get("attach.partial");
    public string AttachScreenLabel => Strings.Get("attach.screen");
    public string AttachTextLabel => string.IsNullOrEmpty(PendingClipboardText)
        ? Strings.Get("attach.text")
        : Strings.Get("attach.text.attached");
    public string AttachTalkLabel => Strings.Get("attach.talk");
    public string ToggleRecLabel => Strings.Get("toggle.rec");
    public string ToggleAudioLabel => Strings.Get("toggle.audio");
    public string ToggleMaximizedLabel => Strings.Get("toggle.maximized");
    public string TooltipMinimize => Strings.Get("tooltip.minimize");
    public string TooltipClose => Strings.Get("tooltip.close");
    public string TooltipSend => Strings.Get("tooltip.send");
    public string TooltipInert => Strings.Get("tooltip.inert");
    public string TooltipTemplateManager => Strings.Get("tooltip.templateManager");

    public string TooltipAttachText => string.IsNullOrEmpty(PendingClipboardText)
        ? Strings.Get("attach.text.hint")
        : Strings.Get("attach.text.attachedTooltip") + "\n" + Snippet(PendingClipboardText);

    public bool HasClipboardAttachment => !string.IsNullOrEmpty(PendingClipboardText);

    partial void OnPendingClipboardTextChanged(string? value)
    {
        OnPropertyChanged(nameof(HasClipboardAttachment));
        OnPropertyChanged(nameof(AttachTextLabel));
        OnPropertyChanged(nameof(TooltipAttachText));
    }

    public WidgetViewModel(
        IWindowActions window,
        IBrowserLauncher browser,
        ShellConfig config,
        IStateApiClient state,
        IChatApiClient chat,
        ITemplateApiClient templates,
        IClipboardService clipboard,
        IChatFlyout flyout)
    {
        _window = window;
        _browser = browser;
        _config = config;
        _state = state;
        _chat = chat;
        _templates = templates;
        _clipboard = clipboard;
        _flyout = flyout;

        _flyout.StopRequested += () => _sendCts?.Cancel();
    }

    /// <summary>Selecting a template fills the one-line prompt with its body rendered by
    /// the BACKEND (placeholders resolved from the current context — §5.1). Send then
    /// submits the edited text as a plain prompt (no templateId → no double render).</summary>
    partial void OnSelectedTemplateChanged(TemplateOption? value)
    {
        OnPropertyChanged(nameof(HasTemplate));
        if (_suppressPromptFill)
            return;
        if (value is not null)
            _ = FillPromptFromTemplateAsync(value);
    }

    /// <summary>Drives the combo placeholder overlay (A2) — true once a template is picked.</summary>
    public bool HasTemplate => SelectedTemplate is not null;

    private async Task FillPromptFromTemplateAsync(TemplateOption template)
    {
        var seq = ++_templateFillSeq;
        try
        {
            var rendered = await _templates.RenderAsync(template.Id, new TemplateRenderRequestDto(
                Text: PendingClipboardText,
                Prompt: PromptText));

            if (seq != _templateFillSeq)
                return; // superseded by a newer selection

            PromptText = rendered?.Body ?? template.Body;
        }
        catch (Exception)
        {
            // Backend unreachable — fall back to the raw body (placeholders verbatim).
            if (seq == _templateFillSeq)
                PromptText = template.Body;
        }
    }

    /// <summary>Applies a GET /api/state snapshot (called on the UI thread).</summary>
    public void Apply(StateSnapshotDto snapshot)
    {
        // Counters — create tiles on first sight, then update in place.
        foreach (var counter in snapshot.Counters)
        {
            var tile = Counters.FirstOrDefault(c => c.Id == counter.Id);
            if (tile is null)
            {
                tile = new CounterTileViewModel
                {
                    Id = counter.Id,
                    Glyph = Glyphs.GetValueOrDefault(counter.Id, "•"),
                };
                Counters.Add(tile);
            }

            tile.Label = counter.Label;
            tile.Value = counter.Value?.ToString() ?? "–";
            tile.IsStale = counter.Stale;
        }

        // Templates — rebuild only when the set actually changed (avoids combobox
        // flicker/selection resets on every 5 s poll); keep the selection by id.
        var incoming = snapshot.Templates
            .Select(t => new TemplateOption(t.Id, t.Name, t.Body))
            .ToList();
        if (!incoming.SequenceEqual(Templates))
        {
            var selectedId = SelectedTemplate?.Id;
            _suppressPromptFill = true;
            try
            {
                Templates.Clear();
                foreach (var t in incoming)
                    Templates.Add(t);

                SelectedTemplate = selectedId is null
                    ? null
                    : Templates.FirstOrDefault(t => t.Id == selectedId);
            }
            finally
            {
                _suppressPromptFill = false;
            }
        }

        ScreenRecording = snapshot.Recording.ScreenRecording;
        AudioRecording = snapshot.Recording.AudioRecording;

        IsConnected = true;
        StatusText = "";
        VersionText = snapshot.Version;
    }

    /// <summary>Backend unreachable — keep last known state, show the subtle hint.</summary>
    public void MarkOffline()
    {
        IsConnected = false;
        StatusText = Strings.Get("status.offline");
    }

    // -- Window controls -----------------------------------------------------------------

    [RelayCommand]
    private void Minimize() => _window.Minimize();

    [RelayCommand]
    private void CloseToTray() => _window.HideToTray();

    /// <summary>⛶ Maximized — opens the Blazor UI in the default browser (same API
    /// surface as the widget consumes).</summary>
    [RelayCommand]
    private void OpenMaximized() => _browser.Open(_config.MaximizedViewUrl);

    // -- Chat (§5.1 one-line prompt + Send, §5.5 tab 3) ------------------------------------

    /// <summary>
    /// Sends the prompt as a chat turn: POST /api/chat/stream, frames land in the
    /// response flyout. The turn continues <see cref="_currentConversationId"/> when set
    /// (the widget is a chat window; the Chat tab owns explicit "new conversation").
    /// No templateId is sent — template selection pre-fills the input with the
    /// backend-rendered body (WYSIWYG), and re-rendering server-side would double it.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task SendAsync()
    {
        var text = PromptText?.Trim();
        if (string.IsNullOrEmpty(text) || IsSending)
            return;

        IsSending = true;
        _flyout.StartTurn();
        _sendCts = new CancellationTokenSource();

        var request = new ChatStreamRequestDto(
            Text: text,
            ConversationId: _currentConversationId,
            Attachments: HasClipboardAttachment
                ? [new ChatAttachmentRequestDto("text", PendingClipboardText)]
                : null);

        var completed = false;
        var terminal = false; // chat-done | chat-error seen — the flyout reached a terminal state
        try
        {
            // SendAsync starts on the UI thread; Avalonia's synchronization context
            // keeps every continuation (and thus the flyout updates) on the UI thread.
            await foreach (var frame in _chat.StreamChatAsync(request, _sendCts.Token))
            {
                switch (frame.Type)
                {
                    case "chat-conversation":
                        var conversationId = frame.GetString("conversationId");
                        if (!string.IsNullOrEmpty(conversationId))
                        {
                            _currentConversationId = conversationId;
                            _flyout.SetConversation(conversationId);
                        }

                        break;

                    case "chat-token":
                        _flyout.AppendToken(frame.GetString("text") ?? "");
                        break;

                    case "chat-done":
                        _flyout.Complete();
                        completed = true;
                        terminal = true;
                        break;

                    case "chat-error":
                        _flyout.Fail(frame.GetString("error") ?? Strings.Get("chat.errorGeneric"));
                        terminal = true;
                        break;
                }
            }

            // Stream ended WITHOUT a terminal frame (backend 500 mid-turn, restart,
            // connection reset that closes cleanly): fail the flyout instead of
            // leaving it stuck in "thinking" — ChatPanel recovers via its finally,
            // the widget must apply the same contract.
            if (!terminal)
                _flyout.Fail(Strings.Get("chat.errorGeneric"));
        }
        catch (OperationCanceledException)
        {
            // Stop in the flyout — the incomplete turn is not persisted (§ ChatService).
            _flyout.Fail(Strings.Get("flyout.stopped"));
        }
        catch (Exception ex)
        {
            _flyout.Fail(ex.Message);
        }
        finally
        {
            IsSending = false;
            _sendCts?.Dispose();
            _sendCts = null;

            if (completed)
            {
                // what you sent is what the backend got — clear the input for the next turn
                PromptText = "";
                PendingClipboardText = null;
            }
        }
    }

    // -- Attachments (§5.2) -------------------------------------------------------------------

    /// <summary>📋 Text — toggle: attach the clipboard text to the next prompt, or
    /// detach it. Screen/Partial stay inert until Phase 8, Talk until Phase 3.</summary>
    [RelayCommand]
    private async Task AttachTextAsync()
    {
        if (HasClipboardAttachment)
        {
            PendingClipboardText = null;
            return;
        }

        var text = await _clipboard.GetTextAsync();
        if (string.IsNullOrEmpty(text))
        {
            StatusText = Strings.Get("attach.text.empty"); // transient hint (cleared by the next poll)
            return;
        }

        PendingClipboardText = text.Trim();
    }

    [RelayCommand]
    private void AttachPartial() { /* Phase 8: region-select overlay + backend crop */ }

    [RelayCommand]
    private void AttachScreen() { /* Phase 8: backend screen capture */ }

    [RelayCommand]
    private void AttachTalk() { /* Phase 3: STT via voice sidecar */ }

    /// <summary>Phase 3+/8: recording toggles need backend endpoints (see report — API needs).</summary>
    [RelayCommand]
    private void ToggleScreenRecording() { /* inert */ }

    [RelayCommand]
    private void ToggleAudioRecording() { /* inert */ }

    // -- Template manager (§5.3 editable dropdown) ---------------------------------------------

    [RelayCommand]
    private async Task ToggleTemplateManagerAsync()
    {
        if (TemplateManagerOpen)
        {
            TemplateManagerOpen = false;
            return;
        }

        if (Manager is null)
        {
            var manager = new TemplateManagerViewModel(_templates, OnTemplatesChanged);
            manager.CloseRequested += () => TemplateManagerOpen = false;
            Manager = manager;
        }

        await Manager.LoadAsync();
        TemplateManagerOpen = true;
    }

    /// <summary>CRUD in the manager changed something — refresh the snapshot immediately
    /// (combo + counters stay in sync without waiting for the next 5 s poll).</summary>
    private void OnTemplatesChanged()
    {
        _ = RefreshStateAsync();
    }

    private async Task RefreshStateAsync()
    {
        try
        {
            var snapshot = await _state.GetStateAsync();
            await Dispatcher.UIThread.InvokeAsync(() => Apply(snapshot));
        }
        catch (Exception)
        {
            // offline — the polling service already flags it
        }
    }

    private static string Snippet(string text, int max = 80)
    {
        var trimmed = text.Replace('\n', ' ').Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..(max - 1)] + "…";
    }
}
