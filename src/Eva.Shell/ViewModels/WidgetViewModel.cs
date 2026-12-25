using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Eva.Shell.Services;

namespace Eva.Shell.ViewModels;

/// <summary>
/// Widget view model (§5.1) — THIN CLIENT: every rendered value arrives via the backend
/// REST/SSE API; no business logic lives here. Phase 2 brought the one-line prompt to
/// life (Send streams POST /api/chat/stream into the response flyout, 📋 Text attaches
/// the clipboard). Phase 3 Unit D activates 🎤 Talk (§5.2: POST /api/voice/record/start →
/// second click /api/voice/record/stop → transcript lands EDITABLE in the prompt; state
/// polled from GET /api/voice/state). Wave 2b (CR 2026-12-25) retired the template
/// dropdown/manager (§5.3) and the ⏺ Rec / 🎙 Audio→TODO toggles — their routes are gone
/// and the replacement capture controls are a Wave-4 redesign concern. The widget stays
/// logic-free: it only triggers the API and displays backend results.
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

    /// <summary>
    /// Counter id → request task type for tiles whose value is a pipeline backlog count
    /// (§5.6 / §16 row "Counter tiles = pipeline backlog", Phase 10E-c/d): those tiles
    /// deep-link to the Requests tab filtered to the task type (<c>?taskType=…</c>), every
    /// other tile keeps the TODO deep link (<c>?project=…</c>). Presentation-only mapping —
    /// the API shape is unchanged, so a future pipeline tile must be added HERE (the widget
    /// stays logic-free; a data-driven variant would need a backend field it doesn't have).
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> PipelineTaskTypes = new Dictionary<string, string>
    {
        ["mail"] = "Mails",
        ["teams"] = "Teams",
    };

    private readonly IWindowActions _window;
    private readonly IBrowserLauncher _browser;
    private readonly ShellConfig _config;
    private readonly IStateApiClient _state;
    private readonly IChatApiClient _chat;
    private readonly IClipboardService _clipboard;
    private readonly IChatFlyout _flyout;
    private readonly IVoiceApiClient _voice;

    /// <summary>
    /// Voice state polling interval while the Talk recording is live (§5.2: the backend
    /// watchdog enforces the 120 s cap — the widget must SEE it end, so it mirrors
    /// GET /api/voice/state instead of trusting a local stopwatch).
    /// </summary>
    private const double VoicePollIntervalSeconds = 1.5;

    /// <summary>Cancellation of the recording-state poll (null when not recording).</summary>
    private CancellationTokenSource? _voicePollCts;

    /// <summary>Current turn's stream (Stop in the flyout cancels it).</summary>
    private CancellationTokenSource? _sendCts;

    /// <summary>Conversation continued across sends within this widget session; the
    /// Chat tab offers explicit "new conversation" (§5.5).</summary>
    private string? _currentConversationId;

    public ObservableCollection<CounterTileViewModel> Counters { get; } = [];

    [ObservableProperty]
    private string _promptText = "";

    [ObservableProperty]
    private bool _isConnected = true;

    [ObservableProperty]
    private string _statusText = "";

    [ObservableProperty]
    private string _versionText = "";

    [ObservableProperty]
    private bool _isSending;

    // -- Voice (§5.2 Talk, §5.3 Read-aloud) — all values are backend truth -----------------

    /// <summary>Talk recording is live (chip shows ● + elapsed; second click stops).</summary>
    [ObservableProperty]
    private bool _isRecording;

    /// <summary>Stop clicked — STT running (lazy sidecar start can take seconds).</summary>
    [ObservableProperty]
    private bool _isTranscribing;

    /// <summary>Elapsed recording seconds AS REPORTED BY THE BACKEND (GET /api/voice/state).</summary>
    [ObservableProperty]
    private double _recordingElapsedSeconds;

    /// <summary>Transient footer hint (recording/listening, transcribing, speaking, errors).</summary>
    [ObservableProperty]
    private string? _voiceHintText;

    /// <summary>True while the one-line prompt holds an UNCOMMITTED voice transcript
    /// (§5.2: editable before send) — drives the amber prompt-border cue (ui-review
    /// fix 4). Reverts on send, on a template overwrite or when the prompt is cleared;
    /// the view turns the class on/off via <c>WidgetView.BindStateClasses</c>.</summary>
    [ObservableProperty]
    private bool _promptHasTranscript;

    /// <summary>Clipboard text attached to the next prompt (§5.2 📋 Text) — null when none.</summary>
    [ObservableProperty]
    private string? _pendingClipboardText;

    /// <summary>Backend-held screenshot for the next prompt (§5.2 🖥 Screen) — null when none.</summary>
    [ObservableProperty]
    private string? _pendingScreenshotId;

    /// <summary>A screen capture is in flight — Send waits for it.</summary>
    [ObservableProperty]
    private bool _isCapturing;

    partial void OnIsCapturingChanged(bool value) => OnPropertyChanged(nameof(IsBusy));

    private readonly ICaptureApiClient? _capture;

    private readonly IRegionSelector? _regions;

    /// <summary>The pending screenshot came from the region overlay (✂ Partial chip).</summary>
    private bool _pendingIsRegion;

    public bool HasScreenAttachment => PendingScreenshotId is not null && !_pendingIsRegion;

    public bool HasPartialAttachment => PendingScreenshotId is not null && _pendingIsRegion;

    public string TooltipAttachPartial => Strings.Get(
        HasPartialAttachment ? "attach.partial.attachedTooltip" : "attach.partial.hint");

    public string TooltipAttachScreen => Strings.Get(
        HasScreenAttachment ? "attach.screen.attachedTooltip" : "attach.screen.hint");

    partial void OnPendingScreenshotIdChanged(string? value)
    {
        OnPropertyChanged(nameof(HasScreenAttachment));
        OnPropertyChanged(nameof(AttachScreenLabel));
        OnPropertyChanged(nameof(TooltipAttachScreen));
        OnPropertyChanged(nameof(HasPartialAttachment));
        OnPropertyChanged(nameof(AttachPartialLabel));
        OnPropertyChanged(nameof(TooltipAttachPartial));
    }

    // -- Localized labels (§10) ---------------------------------------------------------
    public string AppTitle => Strings.Get("app.title");
    public string PromptPlaceholder => Strings.Get("prompt.placeholder");
    public string SendLabel => Strings.Get("button.send");
    public string AttachPartialLabel =>
        Strings.Get(HasPartialAttachment ? "attach.partial.attached" : "attach.partial");
    public string AttachScreenLabel =>
        Strings.Get(HasScreenAttachment ? "attach.screen.attached" : "attach.screen");
    public string AttachTextLabel => string.IsNullOrEmpty(PendingClipboardText)
        ? Strings.Get("attach.text")
        : Strings.Get("attach.text.attached");
    /// <summary>
    /// 🎤 chip label (§5.2): idle → "Talk", recording → backend-reported elapsed time
    /// ("0:07"), transcribing → "…". MinWidth in the view keeps the chip from shifting.
    /// </summary>
    public string AttachTalkLabel => IsTranscribing
        ? "…"
        : IsRecording
            ? FormatElapsed(RecordingElapsedSeconds)
            : Strings.Get("attach.talk");

    public string TalkTooltip => IsRecording
        ? Strings.Get("voice.stop.tooltip")
        : Strings.Get("voice.talk.tooltip");

    /// <summary>Talk chip gate: not transcribing (bound to IsEnabled in
    /// WidgetView.axaml — the chip shows "…" while STT runs).</summary>
    public bool IsTalkAvailable => !IsTranscribing;

    public string ToggleMaximizedLabel => Strings.Get("toggle.maximized");
    public string TooltipMinimize => Strings.Get("tooltip.minimize");
    public string TooltipClose => Strings.Get("tooltip.close");
    public string TooltipSend => Strings.Get("tooltip.send");

    public string TooltipAttachText => string.IsNullOrEmpty(PendingClipboardText)
        ? Strings.Get("attach.text.hint")
        : Strings.Get("attach.text.attachedTooltip") + "\n" + Snippet(PendingClipboardText);

    public bool HasClipboardAttachment => !string.IsNullOrEmpty(PendingClipboardText);

    /// <summary>Send gate: a chat turn or a transcription is in flight.</summary>
    public bool IsBusy => IsSending || IsTranscribing || IsCapturing;

    /// <summary>Footer hint visible (§5.4 spirit: the widget shows what voice is doing).</summary>
    public bool HasVoiceHint => !string.IsNullOrEmpty(VoiceHintText);

    /// <summary>Offline hint yields to the voice hint when both would compete for the slot.</summary>
    public bool ShowOfflineHint => !IsConnected && !HasVoiceHint;

    /// <summary>Idle microcopy for the reserved hint strip (ui-review fix 5): the 15 px
    /// reservation never changes (the no-jump property), only the text inside it does.</summary>
    public string IdleHintText => Strings.Get("voice.idleHint");

    /// <summary>Idle microcopy shows only while connected and no voice hint owns the strip.</summary>
    public bool ShowIdleHint => IsConnected && !HasVoiceHint;

    partial void OnPendingClipboardTextChanged(string? value)
    {
        OnPropertyChanged(nameof(HasClipboardAttachment));
        OnPropertyChanged(nameof(AttachTextLabel));
        OnPropertyChanged(nameof(TooltipAttachText));
    }

    partial void OnIsRecordingChanged(bool value) => NotifyVoiceDependents();

    partial void OnIsTranscribingChanged(bool value) => NotifyVoiceDependents();

    partial void OnRecordingElapsedSecondsChanged(double value)
        => OnPropertyChanged(nameof(AttachTalkLabel));

    partial void OnVoiceHintTextChanged(string? value)
    {
        OnPropertyChanged(nameof(HasVoiceHint));
        OnPropertyChanged(nameof(ShowOfflineHint));
        // ShowIdleHint derives from HasVoiceHint too — without this notification the
        // idle microcopy stays visible while a voice hint shows and the two overlap
        // in the shared 15 px strip (found in the phase3-polish screenshots).
        OnPropertyChanged(nameof(ShowIdleHint));
    }

    partial void OnIsConnectedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowOfflineHint));
        OnPropertyChanged(nameof(ShowIdleHint));
    }

    partial void OnPromptTextChanged(string value)
    {
        // Clearing the prompt (manually or after a send) retires the transcript cue —
        // the amber border reverts to the idle treatment (ui-review fix 4).
        if (string.IsNullOrEmpty(value))
            PromptHasTranscript = false;
    }

    private void NotifyVoiceDependents()
    {
        OnPropertyChanged(nameof(AttachTalkLabel));
        OnPropertyChanged(nameof(TalkTooltip));
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(IsTalkAvailable));
    }

    /// <summary>
    /// Marshals async voice pushes onto the UI thread. Production wires Avalonia's
    /// dispatcher; headless tests inject a synchronous executor (the recording poll runs
    /// on a background task, like StatePollingService — same discipline).
    /// </summary>
    public Action<Action> UiInvoke { get; set; } =
        static action => Dispatcher.UIThread.InvokeAsync(action);

    public WidgetViewModel(
        IWindowActions window,
        IBrowserLauncher browser,
        ShellConfig config,
        IStateApiClient state,
        IChatApiClient chat,
        IClipboardService clipboard,
        IChatFlyout flyout,
        IVoiceApiClient voice,
        ICaptureApiClient? capture = null,
        IRegionSelector? regions = null)
    {
        _capture = capture;
        _regions = regions;
        _window = window;
        _browser = browser;
        _config = config;
        _state = state;
        _chat = chat;
        _clipboard = clipboard;
        _flyout = flyout;
        _voice = voice;

        _flyout.StopRequested += () => _sendCts?.Cancel();
    }

    /// <summary>
    /// Deep-link URL for a counter tile click (§5.6, Phase 10E-d): pipeline-backlog tiles
    /// (<see cref="PipelineTaskTypes"/>) open the Requests tab filtered to their task type;
    /// all other tiles keep the TODO deep link. EvaShell.razor routes both query shapes.
    /// </summary>
    private string DeepLinkFor(string counterId) =>
        PipelineTaskTypes.TryGetValue(counterId, out var taskType)
            ? _config.MaximizedViewUrl + "?taskType=" + Uri.EscapeDataString(taskType)
            : _config.MaximizedViewUrl + "?project=" + Uri.EscapeDataString(counterId);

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
                    OpenCommand = new CommunityToolkit.Mvvm.Input.RelayCommand(
                        () => _browser.Open(DeepLinkFor(counter.Id))),
                };
                Counters.Add(tile);
            }

            tile.Label = counter.Label;
            tile.Value = counter.Value?.ToString() ?? "–";
            tile.IsStale = counter.Stale;
        }

        // Wave 2b: the snapshot's recording flags / AudioTodo block / templates are no
        // longer consumed by the widget (toggles + template system retired — Wave 4 owns
        // the replacement capture controls); unknown JSON fields are ignored on the way in.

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
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task SendAsync()
    {
        var text = PromptText?.Trim();
        if (string.IsNullOrEmpty(text) || IsBusy)
            return;

        PromptHasTranscript = false; // sending consumes the transcript cue (ui-review fix 4)
        VoiceHintText = null; // a new turn supersedes any stale voice hint

        IsSending = true;
        _flyout.StartTurn();
        _sendCts = new CancellationTokenSource();

        var sentScreenshot = PendingScreenshotId;
        var request = new ChatStreamRequestDto(
            Text: text,
            ConversationId: _currentConversationId,
            Attachments: PendingAttachments());

        var completed = false;
        var terminal = false; // chat-done | chat-error seen — the flyout reached a terminal state
        try
        {
            // SendAsync starts on the UI thread; Avalonia's synchronization context
            // keeps every continuation (and thus the flyout updates) on the UI thread.
            await foreach (var frame in _chat.StreamChatAsync(request, _sendCts.Token))
            {
                // The stream started, so the backend consumed the screenshot that was sent.
                ReleaseSentScreenshot(sentScreenshot);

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
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Gone)
        {
            ReleaseSentScreenshot(sentScreenshot);
            _flyout.Fail(Strings.Get("attach.screen.expired"));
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

    /// <summary>Resets the chip only if it still shows the screenshot that was sent.</summary>
    private void ReleaseSentScreenshot(string? sent)
    {
        if (sent is not null && PendingScreenshotId == sent)
            PendingScreenshotId = null;
    }

    private IReadOnlyList<ChatAttachmentRequestDto>? PendingAttachments()
    {
        var attachments = new List<ChatAttachmentRequestDto>();
        if (HasClipboardAttachment)
            attachments.Add(new ChatAttachmentRequestDto("text", PendingClipboardText));
        if (PendingScreenshotId is { } screenshot)
            attachments.Add(new ChatAttachmentRequestDto("image", AttachmentId: screenshot));
        return attachments.Count == 0 ? null : attachments;
    }

    // -- Attachments (§5.2) -------------------------------------------------------------------

    /// <summary>📋 Text — toggle: attach the clipboard text to the next prompt, or
    /// detach it.</summary>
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

    /// <summary>✂ Partial — toggle: drag a region on the overlay, the backend crops it.</summary>
    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task AttachPartialAsync()
    {
        if (_capture is null || _regions is null || IsCapturing)
            return;
        if (HasPartialAttachment)
        {
            await DiscardScreenshotAsync();
            return;
        }

        await CaptureAsync(async () =>
        {
            if (!await _capture.IsAvailableAsync())
            {
                VoiceHintText = Strings.Get("attach.screen.unavailable");
                return;
            }

            var region = await _regions.SelectAsync();
            if (region is null)
                return; // cancelled
            if (region.IsTooSmall)
            {
                VoiceHintText = Strings.Get("attach.partial.tooSmall");
                return;
            }

            ScreenCaptureDto? shot;
            using (await _window.ExcludeFromCaptureAsync())
                shot = await _capture.CaptureRegionAsync(region.X, region.Y, region.Width, region.Height);
            await AcceptScreenshotAsync(shot, isRegion: true);
        });
    }

    /// <summary>🖥 Screen — toggle: the backend captures the screen (Eva's own windows excluded)
    /// and holds it for the next prompt, or discards it again.</summary>
    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task AttachScreenAsync()
    {
        if (_capture is null || IsCapturing)
            return;
        if (HasScreenAttachment)
        {
            await DiscardScreenshotAsync();
            return;
        }

        await CaptureAsync(async () =>
        {
            ScreenCaptureDto? shot;
            using (await _window.ExcludeFromCaptureAsync())
                shot = await _capture.CaptureScreenAsync();
            await AcceptScreenshotAsync(shot, isRegion: false);
        });
    }

    /// <summary>Runs one capture with Send blocked and failures shown in the hint strip.</summary>
    private async Task CaptureAsync(Func<Task> capture)
    {
        IsCapturing = true;
        try
        {
            VoiceHintText = null;
            await capture();
        }
        catch (Exception)
        {
            VoiceHintText = Strings.Get("attach.screen.failed");
        }
        finally
        {
            IsCapturing = false;
        }
    }

    /// <summary>One image per turn: a new shot replaces (and discards) the pending one.</summary>
    private async Task AcceptScreenshotAsync(ScreenCaptureDto? shot, bool isRegion)
    {
        if (shot is null)
        {
            VoiceHintText = Strings.Get("attach.screen.unavailable");
            return;
        }

        var replaced = PendingScreenshotId;
        PendingScreenshotId = null;
        _pendingIsRegion = isRegion;
        PendingScreenshotId = shot.AttachmentId;
        if (replaced is not null)
            await TryDiscardAsync(replaced);
    }

    private async Task DiscardScreenshotAsync()
    {
        var pending = PendingScreenshotId!;
        PendingScreenshotId = null;
        await TryDiscardAsync(pending);
    }

    private async Task TryDiscardAsync(string attachmentId)
    {
        try
        {
            await _capture!.DiscardAsync(attachmentId);
        }
        catch (Exception)
        {
            // the backend expires it by itself
        }
    }

    /// <summary>
    /// 🎤 Talk (§5.2): click → POST /api/voice/record/start → the chip flips to the
    /// RECORDING state (red ● + backend-reported elapsed); a second click stops and
    /// transcribes. The backend owns recording, the 120 s watchdog and STT — the widget
    /// only triggers and displays. 409 on start means a recording is already live
    /// (double click / started elsewhere) → sync to the backend truth.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task AttachTalkAsync()
    {
        if (IsTranscribing)
            return;

        // STOP always wins: a live Talk recording must stay stoppable at any time.
        if (IsRecording)
        {
            await StopTalkAsync();
            return;
        }

        try
        {
            var started = await _voice.StartRecordingAsync();
            BeginRecordingUi(started.MaxDurationSeconds);
        }
        catch (VoiceApiException ex) when (ex.StatusCode == 409)
        {
            // Already recording — adopt the live recording instead of fighting it.
            BeginRecordingUi(0);
        }
        catch (Exception ex)
        {
            // Sidecar/process problems (503), transport errors — surface the message.
            VoiceHintText = ex.Message;
        }
    }

    private void BeginRecordingUi(int maxDurationSeconds)
    {
        IsRecording = true;
        RecordingElapsedSeconds = 0;
        VoiceHintText = string.Format(CultureInfo.InvariantCulture,
            Strings.Get("voice.recording"),
            maxDurationSeconds > 0 ? maxDurationSeconds : 120); // §5.2 cap
        StartVoicePolling();
    }

    /// <summary>
    /// Stops the live recording session and brings the transcript back into the prompt.
    /// Shared by BOTH stop paths: the second Talk click (§5.2) and the external-end
    /// recovery in the state poll (M1: after the 120 s watchdog fired the backend KEEPS
    /// the buffer, so the poll path recovers the transcript here instead of dropping up
    /// to 2 min of audio). STT lazy-starts the sidecar (the first call can take seconds),
    /// so this runs behind the "Transcribing…" state; the UI stays responsive (the call
    /// is async, nothing blocks the dispatcher).
    /// </summary>
    private async Task StopTalkAsync()
    {
        StopVoicePolling();
        // The backend ends capture before STT runs — the chip leaves the recording
        // state right away and shows the (patient) transcribing state instead.
        IsRecording = false;
        IsTranscribing = true;
        VoiceHintText = Strings.Get("voice.transcribing");

        try
        {
            var transcript = await _voice.StopRecordingAsync();

            var text = transcript.Text?.Trim();
            if (!string.IsNullOrEmpty(text))
            {
                // The transcript lands in the one-line prompt — EDITABLE before send (§5.2).
                PromptText = text;
                PromptHasTranscript = true; // amber cue: the transcript waits, uncommitted
                VoiceHintText = Strings.Get("voice.transcribed");
            }
            else
            {
                VoiceHintText = Strings.Get("voice.transcribedEmpty");
            }
        }
        catch (VoiceApiException ex) when (ex.StatusCode == 409)
        {
            // The backend already finalized/discarded the recording (e.g. the turn was
            // completed elsewhere) — GET /api/voice/state carries no transcript, so
            // there is nothing recoverable: tell the user plainly instead of inventing one.
            VoiceHintText = Strings.Get("voice.recordingEnded");
        }
        catch (Exception ex)
        {
            // Sidecar/transport failure — capture already stopped server-side.
            VoiceHintText = ex.Message;
        }
        finally
        {
            IsTranscribing = false;
        }
    }

    // -- recording-state polling (§5.2 watchdog visibility) ---------------------------------

    /// <summary>
    /// Mirrors GET /api/voice/state every ~1.5 s WHILE recording: elapsed time comes from
    /// the backend (never a local stopwatch — thin client), and when the backend says the
    /// recording ended (120 s watchdog, §5.2) the stop path runs WITHOUT user action and
    /// recovers the transcript (M1: the backend keeps the buffer after the watchdog).
    /// </summary>
    private void StartVoicePolling()
    {
        StopVoicePolling();

        var cts = _voicePollCts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(VoicePollIntervalSeconds));
                while (!cts.IsCancellationRequested)
                {
                    try
                    {
                        await timer.WaitForNextTickAsync(cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    await PollVoiceStateOnceAsync(cts.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // shutdown — nothing to clean up
            }
        });
    }

    /// <summary>
    /// One polling tick: fetch GET /api/voice/state and apply it (elapsed from the
    /// backend; when the recording ended server-side — 120 s watchdog, §5.2 — run the
    /// stop path to RECOVER the transcript instead of dropping it; M1: the backend keeps
    /// the buffer after the watchdog). Public so headless tests can drive ticks
    /// deterministically instead of waiting on the timer.
    /// </summary>
    public async Task PollVoiceStateOnceAsync(CancellationToken ct = default)
    {
        VoiceStateDto state;
        try
        {
            state = await _voice.GetStateAsync(ct);
        }
        catch (Exception)
        {
            return; // backend briefly unreachable — keep the last known state
        }

        UiInvoke(() =>
        {
            if (!IsRecording)
                return; // superseded — the user stopped or the flow reset

            RecordingElapsedSeconds = state.ElapsedSeconds;
            if (!state.Recording)
            {
                // External end (watchdog cap / stopped elsewhere): stop polling and run
                // the shared stop path — it shows "Transcribing…", then lands the
                // recovered transcript in the prompt (or the plain "ended" hint when the
                // backend 409s, i.e. the recording is already gone and unrecoverable).
                // Fire-and-forget on the UI thread: every exception is handled inside.
                _ = StopTalkAsync();
            }
        });
    }

    /// <summary>
    /// Stops the recording-state poll. The CTS is deliberately NOT disposed here (m9):
    /// the background loop may still be between a cancellation check and its next
    /// <c>WaitForNextTickAsync(cts.Token)</c> await, and touching a disposed source
    /// throws ObjectDisposedException on a fire-and-forget task (unobserved). Cancel
    /// alone unwinds the loop cleanly; the GC reclaims the source.
    /// </summary>
    private void StopVoicePolling()
    {
        var cts = _voicePollCts;
        _voicePollCts = null;
        cts?.Cancel();
    }

    private static string FormatElapsed(double seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return span.ToString(@"m\:ss", CultureInfo.InvariantCulture);
    }

    private static string Snippet(string text, int max = 80)
    {
        var trimmed = text.Replace('\n', ' ').Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..(max - 1)] + "…";
    }
}
