using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Eva.Shell.Services;

namespace Eva.Shell.ViewModels;

/// <summary>
/// Widget view model (§5.1 Wave-4 redesign, Wave-10 mic/speech round) — THIN CLIENT: every
/// rendered value arrives via the backend REST/SSE API; no business logic lives here. The
/// layout is the §5.1 sketch: request-type icon row (green dots = §5.6 backlog), ◎ bullseye
/// / ✥ move / 🗕 compact / 🗖 maximized view / ✕ minimize (Wave 13 cluster), the capture column
/// (● record → attachment, 📷
/// screenshot, 📎 attachment list popup, + add menu with clipboard text / cache picks / the
/// fixed §5.3 prompt list), the multi-line prompt area, the right controls 2×2 (▷ ▾ / 🎤 ⚙ —
/// Wave 10 added 🎤), ▾ action dropdown (§5.2 incl. "Speech to text") and ⚙ read-only
/// settings. 🎤 Talk (Wave 10): record → STT → the transcript is APPENDED to the prompt
/// (editable before send); ▾ "Speech to text" transcribes the audio attachments in list
/// order (on-demand, RAM-only §6.1). The old counter tiles are replaced by the icon row
/// (§5.6). All captures happen in the backend — the widget only triggers and displays.
/// </summary>
public partial class WidgetViewModel : ObservableObject
{
    /// <summary>
    /// Task type → glyph (presentation mapping; the icon set itself comes from
    /// GET /api/requests/counts — unknown keys render with the generic glyph).
    /// Wave 9 (§5.1/§16): the map covers EVERY known type — the backend unions
    /// <c>TaskTypeNames.Known</c> + the seeder defaults + the present folders, and the
    /// widget renders one icon per returned key ALWAYS (green dot = backlog). Glyph
    /// choices: §5.1's fixed set (✉ Mails, 💬 Teams, ◆ ToDo, ⎇ GitLab, 📕
    /// WorkLogSubmission, ▦ ToBeDocumented) plus 🎫 JiraTickets / 🗺 RoadmapReady
    /// (Wave 7a) / 🎙 Voice / 📝 WikiDraft / ◆ TodoFollowUp. The PRODUCER types
    /// (Voice, WikiDraft, TodoFollowUp) render as icons too — §5.1 says "one icon per
    /// request task type" and they DO surface in the Requests tab (fixed or dynamic
    /// subtab), so a hidden icon would strand their deep links. TodoFollowUp shares
    /// the ◆ todo-family glyph with ToDo deliberately (same domain, distinct backlog).
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string> TaskTypeGlyphs = new Dictionary<string, string>
    {
        ["Mails"] = "✉",
        ["Teams"] = "💬",
        ["ToDo"] = "◆",
        ["TodoFollowUp"] = "◆", // Phase-10 todo-suggestion type (the ◆ todo family)
        ["Voice"] = "🎙",       // voice-extraction todos (§6.5)
        ["JiraTickets"] = "🎫",
        ["RoadmapReady"] = "🗺",
        ["GitLab"] = "⎇",
        ["WorkLogSubmission"] = "📕",
        ["ToBeDocumented"] = "▦",
        ["WikiDraft"] = "📝",
        // Wave-10 fix round (ui-review SHOULD-3): physically-present request folders
        // without a glyph rendered a bare "?" + backlog dot — an error state on a
        // first-class surface. General (manual intake, §6.10) gets the index-card
        // glyph; the Jira saved-view folders get the magnifier (saved-view/search
        // semantics, 🎫-adjacent per the review); MyInvolveView shares the saved-view
        // glyph the way ToDo/TodoFollowUp share ◆ (same domain, distinct view).
        ["General"] = "🗂",
        ["MyJiraView"] = "🔍",
        ["MyInvolveView"] = "🔍",
    };

    /// <summary>
    /// Neutral glyph for a task-type folder the map does not cover (Wave-10 fix round,
    /// ui-review SHOULD-3): an honest "unmapped but real" marker — the task-type label
    /// stays in the tooltip. NEVER a bare "?" (which read as an error state on a
    /// first-class surface). Internal so the parity/coverage tests can pin it.
    /// </summary>
    internal const string UnmappedTaskTypeGlyph = "◇";

    /// <summary>Stable display order for the known task types; unknown keys append
    /// (alphabetical) so the row never reshuffles between polls.</summary>
    private static readonly IReadOnlyList<string> KnownTaskTypeOrder =
    [
        "Mails", "Teams", "ToDo", "TodoFollowUp", "Voice", "GitLab", "WorkLogSubmission",
        "ToBeDocumented", "RoadmapReady", "JiraTickets", "WikiDraft",
        "General", "MyJiraView", "MyInvolveView",
    ];

    /// <summary>
    /// Ink-heavy glyphs that sit ~2…2.5 px low in the 24 px icon cell (emoji/symbol
    /// font metrics — measured, Wave-9 ui-review SHOULD-1): they get a 2 px optical
    /// lift (negative top margin on the centered glyph). Everything else stays at
    /// the accepted emoji floor (ui-review zoom-crop verdict 2026-12-25).
    /// </summary>
    private static readonly IReadOnlySet<string> InkHeavyGlyphs =
        new HashSet<string> { "▦", "\U0001F3AB", "\U0001F5FA" }; // ToBeDocumented, JiraTickets, RoadmapReady

    /// <summary>The six fixed §5.3 prompts (key suffix — i18n per language).</summary>
    private static readonly IReadOnlyList<string> PromptKeys =
    [
        "prompt.translate.de-en", "prompt.translate.en-de", "prompt.explain",
        "prompt.detail", "prompt.fixError", "prompt.summarize",
    ];

    private readonly IWindowActions _window;
    private readonly IBrowserLauncher _browser;
    private readonly ShellConfig _config;
    private readonly IStateApiClient _state;
    private readonly IChatApiClient _chat;
    private readonly IClipboardService _clipboard;
    private readonly IChatFlyout _flyout;
    private readonly IAttachmentApiClient _attachments;
    private readonly IWidgetActionsApiClient _actions;
    private readonly IVoiceApiClient _voice;
    private readonly IRegionSelector _regions;

    /// <summary>Recording-state poll interval while ● record is live (elapsed comes from
    /// the backend — never a local stopwatch; thin-client discipline).</summary>
    private const double RecordingPollIntervalSeconds = 1.5;

    /// <summary>🎤 Talk state-poll interval while a voice recording is live (Wave 10 —
    /// same backend-truth rule as ● record).</summary>
    private const double VoicePollIntervalSeconds = 0.4; // live STT text rides this poll

    private CancellationTokenSource? _recordingPollCts;
    private CancellationTokenSource? _voicePollCts;
    private CancellationTokenSource? _sendCts;

    /// <summary>Guards the shared 🎤 stop path against a double run (user click racing
    /// the external-end recovery poll) — one transcript, never two appends.</summary>
    private bool _voiceStopInFlight;

    /// <summary>Conversation continued across quick-chat sends; the Chat tab offers
    /// explicit "new conversation" (§5.5).</summary>
    private string? _currentConversationId;

    /// <summary>Last counts snapshot (settings display + icon rebuild).</summary>
    private IReadOnlyDictionary<string, int> _counts = new Dictionary<string, int>();

    public ObservableCollection<RequestIconViewModel> RequestIcons { get; } = [];

    public ObservableCollection<AttachmentItemViewModel> Attachments { get; } = [];

    public ObservableCollection<BullseyeCacheRowViewModel> BullseyeCacheRows { get; } = [];

    [ObservableProperty]
    private string _promptText = "";

    [ObservableProperty]
    private bool _isConnected = true;

    [ObservableProperty]
    private string _statusText = "";

    [ObservableProperty]
    private string _versionText = "";

    // -- live states (§5.4 indicators) -----------------------------------------------------

    [ObservableProperty]
    private bool _isSending;

    [ObservableProperty]
    private bool _isRecording;

    [ObservableProperty]
    private double _recordingElapsedSeconds;

    [ObservableProperty]
    private int _recordingMaxSeconds;

    [ObservableProperty]
    private bool _bullseyeActive;

    [ObservableProperty]
    private bool _isCapturing;

    [ObservableProperty]
    private bool _isRefining;

    [ObservableProperty]
    private bool _isSpeaking;

    /// <summary>🎤 Talk recording is live (Wave 10 — the button shows the red state +
    /// the backend-reported elapsed; a second click stops + transcribes).</summary>
    [ObservableProperty]
    private bool _isVoiceRecording;

    [ObservableProperty]
    private double _voiceElapsedSeconds;

    /// <summary>STT in flight (🎤 stop or ▾ "Speech to text") — the patient state while
    /// the sidecar transcribes; also gates sends (IsBusy).</summary>
    [ObservableProperty]
    private bool _isTranscribing;

    /// <summary>A todo/worklog quick-add is in flight (also gates IsBusy).</summary>
    [ObservableProperty]
    private bool _isAdding;

    // -- popups (exclusive — opening one closes the others) ----------------------------------

    [ObservableProperty]
    private bool _isAttachmentsOpen;

    [ObservableProperty]
    private bool _isAddMenuOpen;

    [ObservableProperty]
    private bool _isPromptsOpen;

    [ObservableProperty]
    private bool _isActionsOpen;

    [ObservableProperty]
    private bool _isSettingsOpen;

    [ObservableProperty]
    private bool _isCacheOpen;

    [ObservableProperty]
    private bool _isWorklogConfirmOpen;

    /// <summary>Cache popup filter: null = all, "image" = screenshots, "audio" = mic ring.</summary>
    [ObservableProperty]
    private string? _cacheKindFilter;

    [ObservableProperty]
    private string _worklogJiraTicket = "";

    /// <summary>Active LLM provider for the ⚙ settings popup (null until fetched).</summary>
    [ObservableProperty]
    private LlmStatusDto? _llmStatus;

    /// <summary>Transient hint strip (record/refine/speak/errors — honest backend wording).</summary>
    [ObservableProperty]
    private string? _hintText;

    // -- derived display ----------------------------------------------------------------------

    public bool HasHint => !string.IsNullOrEmpty(HintText);

    public bool ShowOfflineHint => !IsConnected && !HasHint;

    public bool HasAttachments => Attachments.Count > 0;

    public int AttachmentCount => Attachments.Count;

    public string AttachmentCountLabel => AttachmentCount.ToString(CultureInfo.InvariantCulture);

    /// <summary>Send gate: a chat turn, capture, refine, speech, STT or quick-add is in flight.</summary>
    public bool IsBusy => IsSending || IsCapturing || IsRefining || IsSpeaking || IsAdding || IsTranscribing;

    /// <summary>● button label: idle glyph vs backend-reported elapsed while live.</summary>
    public string RecordLabel => IsRecording ? FormatElapsed(RecordingElapsedSeconds) : "●";

    /// <summary>🎤 button label (Wave 10): idle glyph vs backend-reported elapsed while
    /// the Talk recording is live (same rule as ● record — never a local stopwatch).</summary>
    public string MicLabel => IsVoiceRecording ? FormatElapsed(VoiceElapsedSeconds) : "🎤";

    public string PromptPlaceholder => Strings.Get("prompt.placeholder");

    public string TooltipMaximize => Strings.Get("tooltip.maximize");

    public string TooltipMinimize => Strings.Get("tooltip.minimize");

    public string TooltipMove => Strings.Get("tooltip.move");

    /// <summary>🗕/🗗 tooltip — flips with the compact state.</summary>
    public string CompactTooltip => IsCompact
        ? Strings.Get("tooltip.expand")
        : Strings.Get("tooltip.compact");

    public string TooltipSend => Strings.Get("tooltip.send");

    // -- localized labels (§10) ------------------------------------------------------------------

    public string TooltipBullseye => BullseyeActive
        ? Strings.Get("bullseye.activeTooltip")
        : Strings.Get("bullseye.tooltip");

    public string TooltipRecord => IsRecording
        ? Strings.Get("record.stop.tooltip")
        : Strings.Get("record.tooltip");

    public string TooltipScreenshot => Strings.Get("screenshot.tooltip");

    public string TooltipAttachments => Strings.Get("attachments.tooltip");

    public string TooltipAdd => Strings.Get("add.tooltip");

    /// <summary>🎤 tooltip (Wave 10): idle vs live recording.</summary>
    public string TooltipMic => IsVoiceRecording
        ? Strings.Get("mic.stop.tooltip")
        : Strings.Get("mic.tooltip");

    public string ActionSpeechToTextLabel => Strings.Get("action.speechToText");

    public string AttachmentsTitle => Strings.Get("attachments.title");

    public string AttachmentsEmptyLabel => Strings.Get("attachments.empty");

    public bool HasNoAttachments => Attachments.Count == 0;

    public string CacheEmptyLabel => Strings.Get("cache.empty");

    public bool HasNoCacheRows => BullseyeCacheRows.Count == 0;

    public string ActionsTitle => Strings.Get("actions.title");

    public string SettingsTitle => Strings.Get("settings.title");

    public string CacheTitle => Strings.Get("cache.title");

    public string WorklogConfirmTitle => Strings.Get("worklog.confirmTitle");

    public string WorklogTicketWatermark => Strings.Get("worklog.jiraWatermark");

    public string WorklogAddLabel => Strings.Get("worklog.add");

    public string CancelLabel => Strings.Get("common.cancel");

    public string CloseLabel => Strings.Get("common.close");

    public string ActionNewChatLabel => Strings.Get("action.newChat");

    public string ActionQuickChatLabel => Strings.Get("action.quickChat");

    public string ActionTodoLabel => Strings.Get("action.todo");

    public string ActionWorklogLabel => Strings.Get("action.worklog");

    public string ActionRefineLabel => Strings.Get("action.refine");

    public string ActionSpeakLabel => Strings.Get("action.speak");

    public string ActionPickCacheLabel => Strings.Get("action.pickCache");

    public string AddTitle => Strings.Get("add.title");

    public string AddClipboardLabel => Strings.Get("add.clipboard");

    public string AddPartialLabel => Strings.Get("add.partial");

    public string AddScreenshotsLabel => Strings.Get("add.screenshotsCache");

    public string AddAudioLabel => Strings.Get("add.audioCache");

    public string AddPromptsLabel => Strings.Get("add.prompts");

    /// <summary>Idle microcopy for the reserved hint strip.</summary>
    public string IdleHintText => Strings.Get("hint.idle");

    public bool ShowIdleHint => IsConnected && !HasHint;

    /// <summary>🗕 compact mode (Wave 13): the widget shrinks to its icon row and parks
    /// at the bottom-right corner (🗗 restores the full widget). Drives the XAML row
    /// visibility and the code-behind window plumbing.</summary>
    [ObservableProperty]
    private bool _isCompact;

    partial void OnIsCompactChanged(bool value) => OnPropertyChanged(nameof(CompactTooltip));

    /// <summary>True while an IN-WINDOW popup card is open (drives the dim layer).
    /// The dedicated owner-child windows (▾, 📎, +, ⚙) are deliberately excluded.</summary>
    public bool IsAnyPopupOpen => IsPromptsOpen || IsCacheOpen || IsWorklogConfirmOpen;

    partial void OnHintTextChanged(string? value)
    {
        OnPropertyChanged(nameof(HasHint));
        OnPropertyChanged(nameof(ShowOfflineHint));
        OnPropertyChanged(nameof(ShowIdleHint));
    }

    partial void OnIsConnectedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowOfflineHint));
        OnPropertyChanged(nameof(ShowIdleHint));
    }

    partial void OnIsPromptsOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyPopupOpen));
    partial void OnIsCacheOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyPopupOpen));
    partial void OnIsWorklogConfirmOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyPopupOpen));

    private void NotifyAttachmentsChanged()
    {
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(AttachmentCount));
        OnPropertyChanged(nameof(AttachmentCountLabel));
        OnPropertyChanged(nameof(HasNoAttachments));
    }

    partial void OnIsSendingChanged(bool value) => OnPropertyChanged(nameof(IsBusy));
    partial void OnIsCapturingChanged(bool value) => OnPropertyChanged(nameof(IsBusy));
    partial void OnIsRefiningChanged(bool value) => OnPropertyChanged(nameof(IsBusy));
    partial void OnIsSpeakingChanged(bool value) => OnPropertyChanged(nameof(IsBusy));
    partial void OnIsAddingChanged(bool value) => OnPropertyChanged(nameof(IsBusy));
    partial void OnIsTranscribingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(HasLiveText));
    }

    partial void OnIsRecordingChanged(bool value) => OnPropertyChanged(nameof(RecordLabel));

    partial void OnRecordingElapsedSecondsChanged(double value) => OnPropertyChanged(nameof(RecordLabel));

    partial void OnIsVoiceRecordingChanged(bool value)
    {
        OnPropertyChanged(nameof(HasLiveText));
        OnPropertyChanged(nameof(MicLabel));
        OnPropertyChanged(nameof(TooltipMic));
    }

    partial void OnVoiceElapsedSecondsChanged(double value) => OnPropertyChanged(nameof(MicLabel));

    /// <summary>
    /// Marshals async pushes onto the UI thread. Production wires Avalonia's dispatcher;
    /// headless tests inject a synchronous executor.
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
        IAttachmentApiClient attachments,
        IWidgetActionsApiClient actions,
        IVoiceApiClient voice,
        IRegionSelector regions)
    {
        _window = window;
        _browser = browser;
        _config = config;
        _state = state;
        _chat = chat;
        _clipboard = clipboard;
        _flyout = flyout;
        _attachments = attachments;
        _actions = actions;
        _voice = voice;
        _regions = regions;

        _flyout.StopRequested += () => _sendCts?.Cancel();
    }

    // -- window controls ------------------------------------------------------------------------

    /// <summary>🗖 — open the maximized Blazor view. OpenSticky prefers a dedicated,
    /// REUSED browser window for the fixed Eva URL (the user's 2027-01-02 request:
    /// "try to always open it in the same tab"); ShellExecute is the fallback.</summary>
    [RelayCommand]
    private void OpenMaximized() => _browser.OpenSticky(_config.MaximizedViewUrl);

    /// <summary>✕ — minimize the widget to the taskbar (Teams-style). The user's
    /// 2027-01-02 request: "minimize the widget instead of closing it". The tray menu
    /// (Show / Open Maximized / Quit) has no hide item — tray Quit is the only real
    /// shutdown (HideToTray died with the old ✕; review m5/N1).</summary>
    [RelayCommand]
    private void MinimizeWidget()
    {
        CloseAllPopups();
        _flyout.Hide();
        _window.Minimize();
    }

    /// <summary>🗕/🗗 — compact mode (Wave 13): shrink the widget to its icon row and
    /// park it at the bottom-right corner; toggling back restores the full widget and
    /// repositions it so everything stays visible. The window plumbing (height shrink,
    /// placement, resize gate) lives in the WidgetView code-behind, driven by
    /// IsCompact — the VM stays Avalonia-free.</summary>
    [RelayCommand]
    private void ToggleCompact()
    {
        if (!IsCompact)
        {
            CloseAllPopups();
            _flyout.Hide();
        }

        IsCompact = !IsCompact;
    }

    // -- icon row (§5.6) -------------------------------------------------------------------------

    /// <summary>Applies GET /api/requests/counts: one icon per task type, green dot while
    /// backlog ≥ 1. Icons are created once, then updated in place (stable order).</summary>
    public void ApplyCounts(IReadOnlyDictionary<string, int> counts)
    {
        _counts = counts;

        var ordered = counts.Keys
            .OrderBy(k => TaskTypeRank(k))
            .ThenBy(k => k, StringComparer.Ordinal)
            .ToList();

        // Remove icons whose task type vanished from the counts.
        for (var i = RequestIcons.Count - 1; i >= 0; i--)
        {
            if (!counts.ContainsKey(RequestIcons[i].TaskType))
                RequestIcons.RemoveAt(i);
        }

        foreach (var taskType in ordered)
        {
            var icon = RequestIcons.FirstOrDefault(c => c.TaskType == taskType);
            if (icon is null)
            {
                var glyph = TaskTypeGlyphs.GetValueOrDefault(taskType, UnmappedTaskTypeGlyph);
                icon = new RequestIconViewModel
                {
                    TaskType = taskType,
                    Glyph = glyph,
                    GlyphNudgeMargin = InkHeavyGlyphs.Contains(glyph)
                        ? new Thickness(0, -4, 0, 0) // 2 px optical lift (SHOULD-1)
                        : default,
                    OpenCommand = new RelayCommand(() => _browser.Open(
                        _config.MaximizedViewUrl + "?taskType=" + Uri.EscapeDataString(taskType))),
                };
                RequestIcons.Add(icon);
            }

            icon.HasBacklog = counts[taskType] > 0;
        }

        // Keep the display order of the collection aligned with `ordered`.
        for (var i = 0; i < ordered.Count; i++)
        {
            var icon = RequestIcons.FirstOrDefault(c => c.TaskType == ordered[i]);
            if (icon is not null && RequestIcons.IndexOf(icon) != i)
                RequestIcons.Move(RequestIcons.IndexOf(icon), i);
        }

        if (IsSettingsOpen)
            SettingsText = BuildSettingsText();
    }


    // -- state snapshot (GET /api/state via StatePollingService) -----------------------------------

    /// <summary>Applies a GET /api/state snapshot (called on the UI thread).</summary>
    public void Apply(StateSnapshotDto snapshot)
    {
        IsConnected = true;
        StatusText = "";
        VersionText = snapshot.Version;

        // §5.4 recording indicators mirrored from the state poll (the 1.5 s poll only
        // runs while recording — this keeps the idle/bullseye flags fresh otherwise).
        if (snapshot.Recordings is { } recordings)
        {
            BullseyeActive = recordings.BullseyeActive;

            // Recovery path (review MAJOR-1): the 5 s state poll knows the truth even
            // when the local stop POST failed — if the backend is still recording but
            // the UI went idle (or a recording was started elsewhere), re-arm the
            // indicator + the 1.5 s elapsed poll so the clip stays recoverable.
            // A STALE snapshot (recording started+stopped elsewhere mid-flight) resolves
            // in ONE cycle: the 1.5 s poll reports Recording=false → the shared stop
            // path gets a definitive 409 → idle (see StopRecordingAsync). No pre-arm
            // confirmation needed: both endpoints read the same RecordingService state
            // (GET /api/state and GET /api/recordings/state — one truth, §7), so the
            // only divergence possible is the transient race handled above.
            if (recordings.Recording && !IsRecording)
            {
                IsRecording = true;
                RecordingElapsedSeconds = recordings.ElapsedSeconds;
                RecordingMaxSeconds = recordings.MaxSeconds;
                StartRecordingPolling();
            }
        }
    }

    /// <summary>Backend unreachable — keep last known state, show the subtle hint.</summary>
    public void MarkOffline()
    {
        IsConnected = false;
        StatusText = Strings.Get("status.offline");
    }

    // -- ◎ bullseye (§5.2/§5.4) ---------------------------------------------------------------------

    [RelayCommand]
    private async Task ToggleBullseye()
    {
        try
        {
            if (BullseyeActive)
            {
                await _attachments.StopBullseyeAsync();
                BullseyeActive = false;
            }
            else
            {
                await _attachments.StartBullseyeAsync();
                BullseyeActive = true;
                HintText = Strings.Get("bullseye.active");
            }
        }
        catch (Exception ex)
        {
            HintText = ex.Message;
        }
    }

    // -- ● record (§5.4: audio-only → attachment; one mic owner) ------------------------------------

    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task ToggleRecord()
    {
        // STOP always wins: a live recording must stay stoppable at any time.
        if (IsRecording)
        {
            await StopRecordingAsync();
            return;
        }

        try
        {
            var state = await _attachments.StartRecordingAsync();
            IsRecording = true;
            RecordingElapsedSeconds = state.ElapsedSeconds;
            RecordingMaxSeconds = state.MaxSeconds;
            HintText = string.Format(Strings.Get("record.listening"),
                RecordingMaxSeconds > 0 ? RecordingMaxSeconds : 0);
            StartRecordingPolling();
        }
        catch (Exception ex)
        {
            // 409 = another mic owner is active (record vs bullseye vs Talk) — surface honestly.
            HintText = ex.Message;
        }
    }

    private async Task StopRecordingAsync()
    {
        StopRecordingPolling();
        IsRecording = false;

        try
        {
            var item = await _attachments.StopRecordingAsync();
            AddAttachment(item);
            HintText = Strings.Get("record.stopped");
        }
        catch (ApiException ex) when (ex.StatusCode == 409)
        {
            // The backend DEFINITIVELY says no recording exists ("no recording is in
            // progress") — a stale adoption sampled a start+stop mid-flight, or a
            // second stop raced the cap watchdog. Stay idle: re-arming here recreated
            // the phantom loop (adopt → poll-false → stop-409 → re-arm → …, a stop-POST
            // storm every 1.5 s) and left the conflict guard blocking ● + 🎤 for the
            // rest of the session. The backend body is English-only — the localized
            // honest hint replaces it.
            HintText = Strings.Get("record.ended");
        }
        catch (Exception ex)
        {
            // The stop POST failed with an AMBIGUOUS failure (network down / 5xx) but
            // the backend may still be recording — restore the honest UI state so the
            // user can retry the stop (review MAJOR-1: without this, widget+tray show
            // idle while the mic stays hot, and the only escape is waiting for the
            // backend cap).
            IsRecording = true;
            StartRecordingPolling();
            HintText = ex.Message;
        }
    }

    /// <summary>
    /// Mirrors GET /api/recordings/state every ~1.5 s WHILE recording: elapsed comes from
    /// the backend (never a local stopwatch); when the backend ends the recording (cap)
    /// the stop path runs WITHOUT user action so the clip still lands in the list.
    /// Public so headless tests can drive ticks deterministically.
    /// </summary>
    public async Task PollRecordingStateOnceAsync(CancellationToken ct = default)
    {
        RecordingsStateDto state;
        try
        {
            state = await _attachments.GetRecordingStateAsync(ct);
        }
        catch (Exception)
        {
            return; // backend briefly unreachable — keep the last known state
        }

        UiInvoke(() =>
        {
            BullseyeActive = state.BullseyeActive;
            if (!IsRecording)
                return; // superseded — the user stopped or the flow reset

            RecordingElapsedSeconds = state.ElapsedSeconds;
            if (!state.Recording)
            {
                // External end (cap / stopped elsewhere): leave the recording state and
                // recover the clip through the shared stop path.
                _ = StopRecordingAsync();
            }
        });
    }

    private void StartRecordingPolling()
    {
        StopRecordingPolling();

        var cts = _recordingPollCts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(RecordingPollIntervalSeconds));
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

                    await PollRecordingStateOnceAsync(cts.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // shutdown — nothing to clean up
            }
        });
    }

    /// <summary>Cancel-only stop (the background loop may still be between awaits —
    /// disposing the CTS there would throw on a fire-and-forget task).</summary>
    private void StopRecordingPolling()
    {
        var cts = _recordingPollCts;
        _recordingPollCts = null;
        cts?.Cancel();
    }

    // -- live STT text (2026-12-31) -----------------------------------------------------------

    /// <summary>Final words of the running recording (append-only, from GET /api/voice/state).</summary>
    [ObservableProperty]
    private string _liveCommitted = "";

    /// <summary>The engine's current guess for the unfinished tail — REPLACED on every update.</summary>
    [ObservableProperty]
    private string _liveDraft = "";

    /// <summary>What was already in the prompt when the recording began (+ separator) —
    /// the live view shows it first so the user sees where the transcript will land.</summary>
    [ObservableProperty]
    private string _liveBase = "";

    /// <summary>Live overlay is shown while recording/transcribing once there is any live text.</summary>
    public bool HasLiveText =>
        (IsVoiceRecording || IsTranscribing) && (LiveCommitted.Length > 0 || LiveDraft.Length > 0);

    /// <summary>Normal-weight run: existing prompt text + committed words.</summary>
    public string LiveCommittedDisplay => LiveBase + LiveCommitted;

    /// <summary>Dimmed/italic run: the draft, space-separated from committed words.</summary>
    public string LiveDraftDisplay =>
        LiveDraft.Length == 0 ? "" : (LiveCommitted.Length > 0 ? " " : "") + LiveDraft;

    partial void OnLiveCommittedChanged(string value) => RaiseLiveChanged();

    partial void OnLiveDraftChanged(string value) => RaiseLiveChanged();

    partial void OnLiveBaseChanged(string value) => RaiseLiveChanged();

    private void RaiseLiveChanged()
    {
        OnPropertyChanged(nameof(HasLiveText));
        OnPropertyChanged(nameof(LiveCommittedDisplay));
        OnPropertyChanged(nameof(LiveDraftDisplay));
    }

    /// <summary>Applies the backend's live text (UI thread). Public for headless tests.</summary>
    public void ApplyLiveText(string? committed, string? draft)
    {
        LiveCommitted = committed ?? "";
        LiveDraft = draft ?? "";
    }

    private void ClearLiveText()
    {
        LiveCommitted = "";
        LiveDraft = "";
        LiveBase = "";
    }

    // -- 🎤 Talk (§5.2 Wave 10: record → STT → transcript appended to the prompt) ----------

    /// <summary>
    /// 🎤 button (Wave 10): click → POST /api/voice/record/start → the button flips to the
    /// red recording state (backend-reported elapsed); a second click stops and STT
    /// transcribes, then the transcript is APPENDED to the prompt text area (editable
    /// before send). The backend owns recording, the 120 s watchdog and STT — the widget
    /// only triggers and displays.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task ToggleMic()
    {
        if (IsTranscribing)
            return;

        // STOP always wins: a live Talk recording must stay stoppable at any time.
        if (IsVoiceRecording)
        {
            await StopMicAsync();
            return;
        }

        // Collision guard (§5.4, shared mic): while ● capture recording is live the
        // provider belongs to it — the backend would answer 409 anyway; the local
        // mirror gives the instant, localized honest-busy state (Phase-5 pattern).
        if (IsRecording)
        {
            HintText = Strings.Get("mic.conflict");
            return;
        }

        try
        {
            var started = await _voice.StartRecordingAsync();
            ClearLiveText();
            LiveBase = string.IsNullOrWhiteSpace(PromptText) ? "" : PromptText.TrimEnd() + "\n\n";
            IsVoiceRecording = true;
            VoiceElapsedSeconds = 0;
            HintText = string.Format(Strings.Get("mic.recording"),
                started.MaxDurationSeconds > 0 ? started.MaxDurationSeconds : 120);
            StartMicPolling();
        }
        catch (ApiException ex) when (ex.StatusCode == 409)
        {
            // A recording is live elsewhere (or the ● session grabbed the provider
            // first) — surface the honest busy state, never a silent double-record.
            HintText = Strings.Get("mic.conflict");
        }
        catch (Exception ex)
        {
            // Sidecar/process problems (503), transport errors — surface the message.
            HintText = ex.Message;
        }
    }

    /// <summary>
    /// Stops the live Talk recording and brings the transcript back into the prompt.
    /// Shared by BOTH stop paths: the second 🎤 click and the external-end recovery in
    /// the state poll (after the 120 s watchdog fired the backend KEEPS the buffer, so
    /// the poll path recovers the transcript here instead of dropping up to 2 min of
    /// audio). STT lazy-starts the sidecar (the first call can take seconds) — the
    /// patient "Transcribing…" state keeps the UI honest while it runs.
    /// </summary>
    private async Task StopMicAsync()
    {
        if (_voiceStopInFlight)
            return;
        _voiceStopInFlight = true;

        StopMicPolling();
        // One last poll so the overlay shows the newest live text instead of a stale
        // snapshot while the final transcript is being produced (best effort).
        try
        {
            var last = await _voice.GetStateAsync();
            if (last.Recording)
                ApplyLiveText(last.LiveCommitted, last.LiveDraft);
        }
        catch (Exception)
        {
            // keep the last snapshot
        }
        // The backend ends capture before STT runs — the button leaves the recording
        // state right away and shows the (patient) transcribing state instead.
        IsVoiceRecording = false;
        IsTranscribing = true;
        HintText = Strings.Get("mic.transcribing");

        try
        {
            var transcript = await _voice.StopRecordingAsync();
            // Honesty split (2026-12-25 live-test report): a SILENT capture (muted /
            // unplugged mic, wrong default device) is NOT "no speech detected" — the
            // backend measured it before STT and flags it; tell the user to check the
            // microphone instead of implying the model heard nothing.
            if (transcript.Silent)
            {
                HintText = Strings.Get("mic.silence");
                return;
            }
            AppendTranscriptToPrompt(transcript.Text);
        }
        catch (ApiException ex) when (ex.StatusCode == 409)
        {
            // The backend already finalized the recording (e.g. stopped elsewhere) —
            // there is nothing recoverable: tell the user plainly instead of inventing
            // a transcript.
            HintText = Strings.Get("mic.recordingEnded");
        }
        catch (Exception ex)
        {
            // Review MINOR-1: the stop POST failed (network down / 5xx) but the backend
            // MAY still be recording — mirror the ● flow's StopRecordingAsync catch:
            // restore the honest recording UI state so the user can retry the stop (the
            // poll then self-heals via 409 → mic.recordingEnded, or the 120 s cap ends
            // it). Without this the widget shows idle while the mic stays hot.
            IsVoiceRecording = true;
            StartMicPolling();
            HintText = ex.Message;
        }
        finally
        {
            IsTranscribing = false;
            _voiceStopInFlight = false;
            if (!IsVoiceRecording)
                ClearLiveText(); // the final text now lives in the prompt (or the stop failed)
        }
    }

    /// <summary>Appends a transcript to the prompt as an editable paragraph (§5.2 —
    /// "editable before send"; existing text survives, separated by a blank line).</summary>
    private void AppendTranscriptToPrompt(string? text)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            HintText = Strings.Get("mic.transcribedEmpty");
            return;
        }

        PromptText = string.IsNullOrEmpty(PromptText)
            ? text
            : PromptText.TrimEnd() + "\n\n" + text;
        HintText = Strings.Get("mic.transcribed");
    }

    /// <summary>
    /// Mirrors GET /api/voice/state every ~1.5 s WHILE the 🎤 recording is live: elapsed
    /// comes from the backend; when the backend ends the recording (120 s watchdog /
    /// stopped elsewhere) the shared stop path recovers the transcript WITHOUT user
    /// action. Public so headless tests can drive ticks deterministically.
    /// </summary>
    public async Task PollMicStateOnceAsync(CancellationToken ct = default)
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
            if (!IsVoiceRecording)
                return; // superseded — the user stopped or the flow reset

            VoiceElapsedSeconds = state.ElapsedSeconds;
            if (state.Recording)
                ApplyLiveText(state.LiveCommitted, state.LiveDraft);
            if (!state.Recording)
            {
                // External end: recover the buffer through the shared stop path (the
                // backend keeps it after the watchdog — §6.5).
                _ = StopMicAsync();
            }
        });
    }

    private void StartMicPolling()
    {
        StopMicPolling();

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

                    await PollMicStateOnceAsync(cts.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // shutdown — nothing to clean up
            }
        });
    }

    private void StopMicPolling()
    {
        var cts = _voicePollCts;
        _voicePollCts = null;
        cts?.Cancel();
    }

    // -- 📷 screenshot (§5.2) ------------------------------------------------------------------------

    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task TakeScreenshot()
    {
        if (IsCapturing)
            return; // re-entrancy — also blocks while the ✂ partial overlay/capture is live

        IsCapturing = true;
        try
        {
            HintText = null;
            var item = await _attachments.TakeScreenshotAsync();
            AddAttachment(item);
            HintText = Strings.Get("screenshot.added");
        }
        catch (ApiException ex) when (ex.StatusCode == 501)
        {
            HintText = Strings.Get("screenshot.unavailable");
        }
        catch (Exception ex)
        {
            HintText = ex.Message;
        }
        finally
        {
            IsCapturing = false;
        }
    }

    /// <summary>
    /// ✂ Partial screenshot (+ add menu, §5.2): drag a region on the overlay, the BACKEND
    /// crops it (native resolution) and files it into the attachment list. Hide/restore
    /// discipline: the selector hides every Eva window; on cancel everything is already
    /// back, but on selection the windows stay hidden until this method's finally — the
    /// X11 root grab cannot exclude windows (no WDA_EXCLUDEFROMCAPTURE equivalent), so a
    /// re-shown widget could land inside the captured region.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task TakePartialScreenshot()
    {
        if (IsCapturing)
            return; // re-entrancy — a second click while the overlay/capture is live is a no-op

        CloseAllPopups();
        IsCapturing = true;
        HintText = null;
        RegionSelection? selection = null;
        try
        {
            selection = await _regions.SelectAsync();
            if (selection is null)
                return; // cancelled — the selector already restored the windows
            if (selection.Region.IsTooSmall)
            {
                HintText = Strings.Get("add.partial.tooSmall");
                return;
            }

            try
            {
                var item = await _attachments.TakePartialScreenshotAsync(
                    selection.Region.X, selection.Region.Y,
                    selection.Region.Width, selection.Region.Height);
                AddAttachment(item);
                HintText = Strings.Get("add.partial.attached");
            }
            catch (ApiException ex) when (ex.StatusCode == 501)
            {
                HintText = Strings.Get("screenshot.unavailable");
            }
        }
        catch (Exception ex)
        {
            HintText = ex.Message; // 400 invalid/outside-screen, 503 capture failed, transport
        }
        finally
        {
            selection?.Restore(); // ALL paths: the windows are back before anything else proceeds
            IsCapturing = false;
        }
    }

    // -- 📎 attachments popup (§5.2) -------------------------------------------------------------------

    [RelayCommand]
    private async Task ToggleAttachments()
    {
        if (IsAttachmentsOpen)
        {
            IsAttachmentsOpen = false;
            return;
        }

        CloseAllPopups();
        await RefreshAttachmentsAsync();
        IsAttachmentsOpen = true;
    }

    /// <summary>Server truth is the only source — rebuild the popup list from the API.</summary>
    public async Task RefreshAttachmentsAsync()
    {
        try
        {
            var items = await _attachments.ListAsync();
            UiInvoke(() =>
            {
                Attachments.Clear();
                foreach (var item in items)
                    Attachments.Add(Wrap(item));
                NotifyAttachmentsChanged();
            });
        }
        catch (Exception)
        {
            // offline — the popup keeps showing the last known list
        }
    }

    private void AddAttachment(AttachmentDto item)
    {
        if (Attachments.Any(a => a.Item.Id == item.Id))
            return;

        Attachments.Insert(0, Wrap(item));
        NotifyAttachmentsChanged();
    }

    /// <summary>Row VM with its OWN remove + download commands wired (the popup template
    /// binds the row, never the widget VM — keeps the DataTemplate clean).</summary>
    private AttachmentItemViewModel Wrap(AttachmentDto item) => new()
    {
        Item = item,
        RemoveCommand = new RelayCommand(() => _ = RemoveAttachmentAsync(item.Id)),
        DownloadCommand = new RelayCommand(() => DownloadAttachment(item.Id)),
    };

    /// <summary>
    /// ⬇ popup row → open the backend download URL in the DEFAULT browser (the
    /// IBrowserLauncher Open seam — xdg-open/ShellExecute, cross-platform; the 🗖
    /// maximized-view button's sticky app-mode path is a separate OpenSticky branch). The browser's save dialog is the user's choice of location;
    /// §6.1: an explicit user download of their OWN capture, text-free interaction log
    /// on the backend. No Avalonia file-save dialog — one less platform surface.
    /// </summary>
    private void DownloadAttachment(string attachmentId) =>
        // new Uri(base, relative) — NOT string concatenation: Uri.ToString()
        // normalizes the base to a trailing slash, which would yield a double
        // slash (caught by Attachment_Download_OpensTheBackendDownloadUrlInBrowser).
        _browser.Open(new Uri(_config.BaseUrl,
            $"api/attachments/{Uri.EscapeDataString(attachmentId)}/download").ToString());

    [RelayCommand]
    private async Task RemoveAttachment(AttachmentItemViewModel? item)
    {
        if (item is not null)
            await RemoveAttachmentAsync(item.Item.Id);
    }

    private async Task RemoveAttachmentAsync(string attachmentId)
    {
        try
        {
            await _attachments.RemoveAsync(attachmentId);
        }
        catch (ApiException ex) when (ex.StatusCode == 404)
        {
            // already gone server-side — the local row is stale, drop it
        }
        catch (Exception ex)
        {
            // Network/5xx: the row stays (the next popup-open refresh settles it) and
            // the failure is surfaced — dropping it locally would drift the UI from
            // server truth (review MINOR-5).
            HintText = ex.Message;
            return;
        }

        var stale = Attachments.FirstOrDefault(a => a.Item.Id == attachmentId);
        if (stale is not null)
            Attachments.Remove(stale);
        NotifyAttachmentsChanged();
    }

    /// <summary>Click on the popup dim layer (or any popup ✕) closes everything.</summary>
    [RelayCommand]
    private void ClosePopups() => CloseAllPopups();

    // -- + add menu (§5.2) ------------------------------------------------------------------------------

    [RelayCommand]
    private void ToggleAddMenu()
    {
        if (IsAddMenuOpen)
        {
            IsAddMenuOpen = false;
            return;
        }

        CloseAllPopups();
        IsAddMenuOpen = true;
    }

    [RelayCommand]
    private void OpenPrompts()
    {
        CloseAllPopups();
        IsPromptsOpen = true;
    }

    /// <summary>The six fixed §5.3 prompt list — inserted into the prompt area, user
    /// edits before send. Appended (newline-separated) so existing text survives.</summary>
    public IReadOnlyList<PromptItemViewModel> Prompts => PromptKeys.Select(key =>
    {
        var text = Strings.Get(key);
        return new PromptItemViewModel
        {
            Text = text,
            InsertCommand = new RelayCommand(() => InsertPrompt(text)),
        };
    }).ToList();

    public string AppTitle => Strings.Get("app.title");

    [RelayCommand]
    private void InsertPrompt(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        PromptText = string.IsNullOrEmpty(PromptText)
            ? text
            : PromptText.TrimEnd() + "\n" + text;
        CloseAllPopups();
    }

    /// <summary>+ menu "Text from clipboard" → POST /api/attachments/text.</summary>
    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task AddClipboardText()
    {
        CloseAllPopups();

        var text = await _clipboard.GetTextAsync();
        if (string.IsNullOrWhiteSpace(text))
        {
            HintText = Strings.Get("clipboard.empty");
            return;
        }

        try
        {
            var item = await _attachments.AddTextAsync(text.Trim());
            AddAttachment(item);
            HintText = Strings.Get("clipboard.attached");
        }
        catch (Exception ex)
        {
            HintText = ex.Message; // cap exceeded → honest 400 wording from the backend
        }
    }

    /// <summary>+ menu "Screenshots from cache" / "Audio from cache" / ▾ "Pick from cache".</summary>
    [RelayCommand]
    private async Task OpenCache(string? kind)
    {
        CacheKindFilter = kind;
        CloseAllPopups();

        try
        {
            var items = await _attachments.GetBullseyeCacheAsync();
            UiInvoke(() =>
            {
                BullseyeCacheRows.Clear();
                foreach (var item in items.Where(i => kind is null || i.Kind == kind))
                    BullseyeCacheRows.Add(new BullseyeCacheRowViewModel
                    {
                        Item = item,
                        PickCommand = new RelayCommand(() => _ = PickBullseyeItemCore(item)),
                    });
            });
            OnPropertyChanged(nameof(HasNoCacheRows));
        }
        catch (Exception ex)
        {
            HintText = ex.Message;
        }

        IsCacheOpen = true;
    }

    /// <summary>Row Pick → the cache item copies into the attachment list (the ring item
    /// stays — picks are non-destructive, §5.2).</summary>
    private async Task PickBullseyeItemCore(BullseyeCacheItemDto item)
    {
        try
        {
            var picked = await _attachments.PickFromBullseyeAsync(item.Id);
            AddAttachment(picked);
            HintText = Strings.Get("cache.picked");
        }
        catch (Exception ex)
        {
            // 409 = mic owner busy, 404 = evicted while the popup was open — honest message.
            HintText = ex.Message;
        }
    }

    [RelayCommand]
    private async Task PickBullseyeItem(BullseyeCacheItemDto? item)
    {
        if (item is not null)
            await PickBullseyeItemCore(item);
    }

    // -- ▷ quick chat (§5.1/§5.2 — response in the flyout) ------------------------------------------------

    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task QuickSend()
    {
        var text = PromptText?.Trim();
        if (string.IsNullOrEmpty(text) || IsBusy)
            return;

        // Wave 5 review E: quick chat always closes the ▾ menu (and any in-window
        // popup) — the other action commands already did; this was the only gap.
        CloseAllPopups();

        HintText = null;
        IsSending = true;
        _flyout.StartTurn();
        _sendCts = new CancellationTokenSource();

        var sentIds = AttachmentIdsOrNull();
        var request = new ChatStreamRequestDto(
            Text: text,
            ConversationId: _currentConversationId,
            AttachmentIds: sentIds);

        var completed = false;
        var terminal = false;
        try
        {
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

            // Stream ended WITHOUT a terminal frame — fail the flyout instead of leaving
            // it stuck in "thinking" (same contract as ChatPanel's finally).
            if (!terminal)
                _flyout.Fail(Strings.Get("chat.errorGeneric"));
        }
        catch (OperationCanceledException)
        {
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
                PromptText = ""; // what you sent is what the backend got

            // §5.2 drop-on-attempt: the backend consumed the accepted ids — sync the list
            // with the server truth in EVERY case (the failure paths show what remains).
            await RefreshAttachmentsAsync();
        }
    }

    private IReadOnlyList<string>? AttachmentIdsOrNull() =>
        SendableAttachmentIds(Attachments.Select(a => a.Item));

    /// <summary>The attachment ids a send/refine may carry: everything except
    /// AUDIO. The backend rejects untranscribed audio with an honest 400
    /// (§5.2 — an on-demand STT flow for attachment audio is a later wave;
    /// AttachmentResolution), and the server-truth refresh pulls EVERY RAM
    /// attachment into the widget list — including ● recordings that were never
    /// meant for this turn. Blindly carrying them 400s every send while any
    /// recording exists (wave12 enter-check root cause). Talk's STT path
    /// consumes audio separately; text/image ride on.</summary>
    internal static IReadOnlyList<string>? SendableAttachmentIds(IEnumerable<AttachmentDto> items)
    {
        var ids = items
            .Where(a => !string.Equals(a.Kind, "audio", StringComparison.Ordinal))
            .Select(a => a.Id)
            .ToList();
        return ids.Count == 0 ? null : ids;
    }

    // -- ▾ actions (§5.2) ----------------------------------------------------------------------------------

    [RelayCommand]
    private void ToggleActions()
    {
        if (IsActionsOpen)
        {
            IsActionsOpen = false;
            return;
        }

        CloseAllPopups();
        IsActionsOpen = true;
    }

    /// <summary>▾ "Send to new chat": the turn runs in the background (persisted by the
    /// backend on completion), then the maximized Chats view opens. Attachments ride
    /// the same RAM ids — they resolve server-side.</summary>
    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task SendToNewChat()
    {
        var text = PromptText?.Trim();
        if (string.IsNullOrEmpty(text) || IsBusy)
            return;

        CloseAllPopups();
        HintText = Strings.Get("action.newChat.sending");
        IsSending = true;

        var sentIds = AttachmentIdsOrNull();
        var request = new ChatStreamRequestDto(Text: text, AttachmentIds: sentIds);

        try
        {
            await foreach (var frame in _chat.StreamChatAsync(request, CancellationToken.None))
            {
                // Background consumption — the Chats tab renders the persisted turn.
                // Adopt the new conversation id so the widget's quick-chat context
                // follows the LATEST conversation (review MINOR-3: a ▷ sent right
                // after would otherwise land in the previous conversation).
                if (frame.Type == "chat-conversation")
                {
                    var conversationId = frame.GetString("conversationId");
                    if (!string.IsNullOrEmpty(conversationId))
                        _currentConversationId = conversationId;
                }
            }

            PromptText = "";
        }
        catch (Exception ex)
        {
            HintText = ex.Message;
        }
        finally
        {
            IsSending = false;
            await RefreshAttachmentsAsync();
            // DELIBERATE plain Open (review m4 decision): this surface must SHOW the
            // conversation that was just started — the sticky re-activation path only
            // focuses the remembered app window and cannot navigate it, so it would
            // point the user at a stale view. A fresh tab/window is the honest result.
            _browser.Open(_config.MaximizedViewUrl);
        }
    }

    /// <summary>▾ "Add to Todo list": quick-add from prompt + attachment ids. Screenshot
    /// attachments persist with the todo; audio is excluded from the id list (same
    /// filter as sends — see <see cref="SendableAttachmentIds"/>); the backend's audio
    /// 400 stays as defense-in-depth.</summary>
    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task AddToTodo()
    {
        if (IsBusy) // concurrent attachment-id consumption — same gate as QuickSend (review MINOR-4)
            return;

        var text = PromptText?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            CloseAllPopups();
            HintText = Strings.Get("action.todo.empty");
            return;
        }

        CloseAllPopups();
        IsAdding = true;

        // First line → title (backend caps 2 KB), the rest → body.
        var newline = text.IndexOf('\n');
        var title = (newline < 0 ? text : text[..newline]).Trim();
        var body = newline < 0 ? null : text[(newline + 1)..].Trim();
        if (title.Length > 2000)
            title = title[..1999] + "…";

        try
        {
            await _actions.CreateTodoAsync(title, string.IsNullOrWhiteSpace(body) ? null : body,
                AttachmentIdsOrNull());
            PromptText = "";
            HintText = Strings.Get("action.todo.added");
        }
        catch (Exception ex)
        {
            HintText = ex.Message;
        }
        finally
        {
            IsAdding = false;
            await RefreshAttachmentsAsync();
        }
    }

    /// <summary>▾ "Add to worklog" — opens the confirm (optional Jira ticket field).</summary>
    [RelayCommand]
    private void OpenWorklogConfirm()
    {
        CloseAllPopups();
        WorklogJiraTicket = "";
        IsWorklogConfirmOpen = true;
    }

    [RelayCommand]
    private void CancelWorklogConfirm() => IsWorklogConfirmOpen = false;

    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task ConfirmWorklog()
    {
        if (IsBusy) // same gate as the other send paths (review MINOR-4)
            return;

        var text = PromptText?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            IsWorklogConfirmOpen = false;
            HintText = Strings.Get("action.worklog.empty");
            return;
        }

        IsAdding = true;
        var ticket = WorklogJiraTicket.Trim();

        try
        {
            await _actions.CreateWorklogAsync(text, ticket.Length == 0 ? null : ticket);
            PromptText = "";
            WorklogJiraTicket = "";
            IsWorklogConfirmOpen = false;
            HintText = Strings.Get("action.worklog.added");
        }
        catch (Exception ex)
        {
            HintText = ex.Message;
        }
        finally
        {
            IsAdding = false;
        }
    }

    /// <summary>▾ "Refine with AI": bounded LLM rewrite; the result replaces the prompt
    /// text EDITABLE. <c>refined:false</c> keeps the original + shows the backend's note
    /// (in-band 200 — never a second error shape).</summary>
    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task Refine()
    {
        var text = PromptText?.Trim();
        if (string.IsNullOrEmpty(text) || IsBusy)
            return;

        CloseAllPopups();
        IsRefining = true;
        HintText = Strings.Get("action.refine.working");

        try
        {
            var outcome = await _actions.RefineAsync(text, AttachmentIdsOrNull());
            PromptText = outcome.Text;
            HintText = outcome.Refined
                ? Strings.Get("action.refine.done")
                : outcome.Note ?? Strings.Get("action.refine.fallback");
        }
        catch (Exception ex)
        {
            HintText = ex.Message;
        }
        finally
        {
            IsRefining = false;
        }
    }

    /// <summary>
    /// ▾ "Speech to text" (Wave 10, §5.2): transcribe the attached audio file(s) via STT
    /// and APPEND the transcript(s) to the prompt text area (editable before send). Every
    /// AUDIO attachment is transcribed in LIST ORDER, each one appended as a paragraph;
    /// no audio attachment → honest hint. RAM-only — the backend's transcribe seam feeds
    /// the store bytes to the sidecar and never persists the audio (§6.1; the
    /// AttachmentResolution "audio is not auto-transcribed" contract keeps this as the
    /// on-demand path).
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task SpeechToText()
    {
        // Review NIT-4: the concurrency gate comes FIRST (before popups close and the
        // no-audio hint — same shape as AddToTodo), so a busy widget never mutates UI
        // state it is not allowed to act on.
        if (IsBusy) // concurrent attachment consumption / send — same gate as the other actions
            return;

        CloseAllPopups();

        // Review MINOR-2: pin the CANONICAL order — collection order wobbles (the add
        // path inserts at 0, RefreshAttachmentsAsync rebuilds oldest-first), so the
        // transcript paragraphs are ordered by CreatedAt, the stable identity.
        var audio = Attachments
            .Where(a => a.Item.Kind == "audio")
            .OrderBy(a => a.Item.CreatedAt)
            .ToList();
        if (audio.Count == 0)
        {
            HintText = Strings.Get("action.speechToText.noAudio");
            return;
        }

        IsTranscribing = true;
        HintText = Strings.Get("action.speechToText.working");

        var paragraphs = new List<string>();
        var silentAttachments = 0;
        try
        {
            foreach (var attachment in audio)
            {
                var transcript = await _voice.TranscribeAttachmentAsync(attachment.Item.Id);
                // Honesty split (2026-12-25): a silent attachment (muted mic / wrong
                // default device) is counted separately — it must not masquerade as
                // "no speech detected" when NOTHING was captured. Audible attachments
                // still contribute their paragraphs in a mixed batch.
                if (transcript.Silent)
                {
                    silentAttachments++;
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(transcript.Text))
                    paragraphs.Add(transcript.Text.Trim());
            }
        }
        catch (Exception ex)
        {
            // One honest state, no half-prompts: a failed leg aborts the whole batch
            // (the user can retry — the attachments are untouched).
            HintText = ex.Message;
            return;
        }
        finally
        {
            IsTranscribing = false;
        }

        if (paragraphs.Count == 0)
        {
            HintText = Strings.Get(silentAttachments > 0
                ? "action.speechToText.silence"
                : "action.speechToText.empty");
            return;
        }

        var joined = string.Join("\n\n", paragraphs);
        PromptText = string.IsNullOrEmpty(PromptText)
            ? joined
            : PromptText.TrimEnd() + "\n\n" + joined;
        HintText = Strings.Get("action.speechToText.done");
    }

    /// <summary>▾ "Read aloud" — streaming TTS of the prompt text (§6.5). No language is
    /// sent: the backend speaks in the shared <c>voice:language</c> setting (⚙) with the
    /// selected voice, so the one action follows the user's choice.</summary>
    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task Speak()
    {
        var text = PromptText?.Trim();
        if (string.IsNullOrEmpty(text) || IsBusy)
            return;

        CloseAllPopups();
        IsSpeaking = true;
        HintText = Strings.Get("action.speak.working");

        try
        {
            await _actions.SpeakAsync(text);
            HintText = Strings.Get("action.speak.done");
        }
        catch (Exception ex)
        {
            HintText = ex.Message;
        }
        finally
        {
            IsSpeaking = false;
        }
    }

    // -- ⚙ settings (§5.1 — minimal honest slice; the LLM key editor is a later wave) ------------------

    [RelayCommand]
    private async Task ToggleSettings()
    {
        if (IsSettingsOpen)
        {
            IsSettingsOpen = false;
            return;
        }

        CloseAllPopups();
        EnsureVoiceOptions();
        IsSettingsOpen = true;

        try
        {
            LlmStatus = await _actions.GetLlmStatusAsync();
        }
        catch (Exception)
        {
            LlmStatus = null; // backend unreachable — the popup shows what it knows
        }

        // Shared voice language (STT + TTS): show what the backend currently uses.
        try
        {
            var voiceState = await _voice.GetStateAsync();
            SetVoiceLanguageLocal(voiceState.DefaultLanguage);
            SetVoiceNameLocal(voiceState.DefaultVoice); // the EFFECTIVE voice (explicit, else nina)
        }
        catch (Exception)
        {
            // keep the last known value
        }

        SettingsText = BuildSettingsText();
    }

    // -- shared voice language (2026-12-31): ONE setting for STT + TTS ----------------------------

    /// <summary>Current shared voice language: <c>de</c> | <c>en</c> (mirrors the backend).</summary>
    [ObservableProperty]
    private string _voiceLanguage = "de";

    private bool _suppressVoiceLanguagePush;

    private void EnsureVoiceOptions()
    {
        if (VoiceOptions.Count == 0)
            BuildVoiceOptions();
    }

    public string VoiceLanguageLabel => Strings.Get("settings.voiceLanguage");

    public string VoiceLanguageHint => Strings.Get("settings.voiceLanguage.hint");

    public string LanguageEnglishLabel => Strings.Get("language.en");

    public string LanguageGermanLabel => Strings.Get("language.de");

    public bool IsVoiceLanguageEnglish
    {
        get => VoiceLanguage == "en";
        set { if (value) _ = SetVoiceLanguageAsync("en"); }
    }

    public bool IsVoiceLanguageGerman
    {
        get => VoiceLanguage == "de";
        set { if (value) _ = SetVoiceLanguageAsync("de"); }
    }

    partial void OnVoiceLanguageChanged(string value)
    {
        OnPropertyChanged(nameof(IsVoiceLanguageEnglish));
        OnPropertyChanged(nameof(IsVoiceLanguageGerman));
    }

    private void SetVoiceLanguageLocal(string? language)
    {
        var normalized = language?.Trim().ToLowerInvariant();
        if (normalized is not ("en" or "de"))
            return;
        _suppressVoiceLanguagePush = true;
        try { VoiceLanguage = normalized; }
        finally { _suppressVoiceLanguagePush = false; }
    }

    // -- TTS voice (2026-12-31): explicit choice wins, else the backend default (nina) ---------------

    /// <summary>Libra's fixed voices and the language each is native to (versions.py).</summary>
    internal static readonly (string Id, string Language)[] KnownVoices =
    [
        ("nina", "en"), ("sofia", "en"), ("aliya", "en"), ("maya", "en"),
        ("omar", "de"), ("jon", "en"), ("bob", "en"), ("sam", "en"),
    ];

    public System.Collections.ObjectModel.ObservableCollection<VoiceOptionViewModel> VoiceOptions { get; } = [];

    [ObservableProperty]
    private string _voiceName = "nina";

    public string VoiceNameLabel => Strings.Get("settings.voice");

    public string VoiceNameHint => Strings.Get("settings.voice.hint");

    private void BuildVoiceOptions()
    {
        VoiceOptions.Clear();
        foreach (var (id, _) in KnownVoices)
        {
            var label = char.ToUpperInvariant(id[0]) + id[1..];
            VoiceOptions.Add(new VoiceOptionViewModel(id, label, id == VoiceName,
                pick => _ = SetVoiceNameAsync(pick)));
        }
    }

    partial void OnVoiceNameChanged(string value)
    {
        foreach (var option in VoiceOptions)
            option.SetSelectedSilently(option.Id == value);
    }

    private void SetVoiceNameLocal(string? voice)
    {
        var normalized = voice?.Trim().ToLowerInvariant();
        if (normalized is null || !KnownVoices.Any(v => v.Id == normalized))
            return;
        VoiceName = normalized;
    }

    /// <summary>Selects the TTS voice and pushes it (PUT /api/settings voiceName); rolls back
    /// to the previous choice when the backend refuses. Public for tests.</summary>
    public async Task SetVoiceNameAsync(string voice)
    {
        if (voice == VoiceName)
            return;
        var previous = VoiceName;
        VoiceName = voice;
        try
        {
            await _voice.SetVoiceNameAsync(voice);
        }
        catch (Exception ex)
        {
            SetVoiceNameLocal(previous);
            HintText = ex.Message;
        }
    }

    /// <summary>Selects the shared voice language and pushes it to the backend
    /// (PUT /api/settings voiceLanguage — immediate, no restart). Public for tests.</summary>
    public async Task SetVoiceLanguageAsync(string language)
    {
        if (_suppressVoiceLanguagePush || language == VoiceLanguage)
            return;
        var previous = VoiceLanguage;
        VoiceLanguage = language;
        try
        {
            await _voice.SetVoiceLanguageAsync(language);
        }
        catch (Exception ex)
        {
            SetVoiceLanguageLocal(previous); // the backend did not take it — show the truth
            HintText = ex.Message;
        }
    }

    [ObservableProperty]
    private string _settingsText = "";

    private string BuildSettingsText()
    {
        var lines = new List<string>();

        if (LlmStatus is { } llm)
        {
            var provider = string.Format(Strings.Get("settings.provider"), llm.DisplayName);
            var auth = llm.GitHub.SignedIn
                ? string.Format(Strings.Get("settings.signedIn"), llm.GitHub.Login ?? "")
                : Strings.Get("settings.signedOut");
            lines.Add(provider + " — " + auth);
        }
        else
        {
            lines.Add(Strings.Get("settings.unavailable"));
        }

        lines.Add(IsRecording
            ? string.Format(Strings.Get("settings.recording.on"), FormatElapsed(RecordingElapsedSeconds))
            : Strings.Get("settings.recording.off"));

        lines.Add(BullseyeActive
            ? Strings.Get("settings.bullseye.on")
            : Strings.Get("settings.bullseye.off"));

        if (_counts.Count > 0)
        {
            var backlog = string.Join(" · ", _counts
                .OrderBy(kv => TaskTypeRank(kv.Key))
                .Select(kv => $"{kv.Key} {kv.Value}"));
            lines.Add(string.Format(Strings.Get("settings.backlog"), backlog));
        }

        lines.Add(Strings.Get("settings.deferred"));
        return string.Join("\n", lines);
    }

    private void CloseAllPopups()
    {
        IsAttachmentsOpen = false;
        IsAddMenuOpen = false;
        IsPromptsOpen = false;
        IsActionsOpen = false;
        IsSettingsOpen = false;
        IsCacheOpen = false;
        IsWorklogConfirmOpen = false;
    }

    private static int TaskTypeRank(string taskType)
    {
        var idx = -1;
        for (var i = 0; i < KnownTaskTypeOrder.Count; i++)
        {
            if (KnownTaskTypeOrder[i] == taskType)
            {
                idx = i;
                break;
            }
        }

        return idx < 0 ? int.MaxValue : idx;
    }

    private static string FormatElapsed(double seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return span.ToString(@"m\:ss", CultureInfo.InvariantCulture);
    }
}

/// <summary>One selectable TTS voice in the ⚙ popup (RadioButton row).</summary>
public sealed partial class VoiceOptionViewModel(string id, string label, bool selected, Action<string> onPick)
    : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    private bool _isSelected = selected;
    private bool _silent;

    public string Id { get; } = id;

    public string Label { get; } = label;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
                return;
            _isSelected = value;
            OnPropertyChanged();
            if (value && !_silent)
                onPick(Id);
        }
    }

    /// <summary>Mirrors backend/VM state without triggering a PUT.</summary>
    internal void SetSelectedSilently(bool value)
    {
        _silent = true;
        try { IsSelected = value; }
        finally { _silent = false; }
    }
}
