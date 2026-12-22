using System.Text.Json;
using Eva.Shell;
using Eva.Shell.Services;
using Eva.Shell.ViewModels;

namespace Eva.Tests;

/// <summary>
/// Phase 3 Unit D — widget voice UX (§5.2 Talk, §5.3 Read-aloud) at the view-model
/// level with fake API clients: the Talk flow (start → recording state → second click
/// → transcript lands EDITABLE in the prompt), the 409/sidecar-error paths, the
/// backend-state poll that RECOVERS the transcript through the stop path when the
/// 120 s watchdog ends the recording (M1: the backend keeps the buffer), the
/// read-aloud routing (target "audio" → /api/voice/speak, NOT the chat stream) and
/// the Unit C rendering contract (a single chat-token frame carrying the FULL Markdown
/// must render as one whole answer — no word-by-word assumption, no empty-stream race).
/// Thin-client discipline: the VM triggers API calls and displays backend results;
/// these tests prove it owns no recording/STT/TTS logic of its own.
/// </summary>
public sealed class WidgetVoiceTests
{
    // -- Talk flow (§5.2) -------------------------------------------------------------------

    [Fact]
    public async Task Talk_Start_ArmsRecordingStateWithBackendCap()
    {
        Strings.Load("en");
        var flyout = new RecordingFlyout();
        var voice = new FakeVoiceApi();
        var vm = Build(flyout, new UnusedChatApi(), voice);

        await vm.AttachTalkCommand.ExecuteAsync(null);

        Assert.Equal(1, voice.StartCalls);
        Assert.True(vm.IsRecording);
        Assert.False(vm.IsTranscribing);
        // the cap is backend data (§5.2: 120 s) — the hint shows it, never hardcodes it.
        // The hint names the Talk chip explicitly (ui-review fix 2: red ● = live Talk).
        Assert.Equal(string.Format("Listening… click Talk ● to stop (max {0} s)", 120), vm.VoiceHintText);
        Assert.Equal("0:00", vm.AttachTalkLabel);
        Assert.Equal(Strings.Get("voice.stop.tooltip"), vm.TalkTooltip);
    }

    [Fact]
    public async Task Talk_SecondClick_StopsAndLandsEditableTranscript()
    {
        Strings.Load("en");
        var flyout = new RecordingFlyout();
        var voice = new FakeVoiceApi
        {
            OnStop = () => Task.FromResult(new VoiceTranscriptDto("buy milk and eggs", "en", 2.5)),
        };
        var vm = Build(flyout, new UnusedChatApi(), voice);

        await vm.AttachTalkCommand.ExecuteAsync(null); // arm
        Assert.True(vm.IsRecording);

        await vm.AttachTalkCommand.ExecuteAsync(null); // second click → stop + STT

        Assert.Equal(1, voice.StopCalls);
        Assert.False(vm.IsRecording);
        Assert.False(vm.IsTranscribing);
        // §5.2: the transcript lands in the one-line prompt — editable before send
        Assert.Equal("buy milk and eggs", vm.PromptText);
        Assert.True(vm.PromptHasTranscript); // amber cue on while it waits (ui-review fix 4)
        Assert.Equal(Strings.Get("voice.transcribed"), vm.VoiceHintText);
        Assert.Equal("Talk", vm.AttachTalkLabel); // chip back to idle
    }

    [Fact]
    public async Task Talk_Stop_ShowsTranscribingStateUntilSttReturns()
    {
        Strings.Load("en");
        var flyout = new RecordingFlyout();
        var gate = new TaskCompletionSource<VoiceTranscriptDto>();
        var voice = new FakeVoiceApi { OnStop = () => gate.Task };
        var vm = Build(flyout, new UnusedChatApi(), voice);

        await vm.AttachTalkCommand.ExecuteAsync(null); // arm

        // ExecuteAsync runs up to the stop call's first await — STT is provably in flight
        var stop = vm.AttachTalkCommand.ExecuteAsync(null);
        Assert.True(vm.IsTranscribing);
        Assert.False(vm.IsRecording); // polling stopped; capture is on its way out
        Assert.Equal(Strings.Get("voice.transcribing"), vm.VoiceHintText);
        Assert.Equal("…", vm.AttachTalkLabel);

        gate.SetResult(new VoiceTranscriptDto("late answer", "en", 4));
        await stop;

        Assert.False(vm.IsTranscribing);
        Assert.Equal("late answer", vm.PromptText);
    }

    [Fact]
    public async Task Talk_Start_AlreadyRecording409_AdoptsLiveRecording()
    {
        Strings.Load("en");
        var flyout = new RecordingFlyout();
        var voice = new FakeVoiceApi
        {
            OnStart = () => throw new VoiceApiException(409, "A recording is already in progress"),
        };
        var vm = Build(flyout, new UnusedChatApi(), voice);

        await vm.AttachTalkCommand.ExecuteAsync(null);

        // A recording is live (started elsewhere / double click) — adopt backend truth
        // instead of showing an error.
        Assert.True(vm.IsRecording);
        Assert.Equal(Strings.Get("voice.stop.tooltip"), vm.TalkTooltip);
        Assert.Contains("max 120 s", vm.VoiceHintText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Talk_Start_SidecarDown_ShowsErrorAndStaysIdle()
    {
        Strings.Load("en");
        var flyout = new RecordingFlyout();
        var voice = new FakeVoiceApi
        {
            OnStart = () => throw new VoiceApiException(503, "voice sidecar unavailable: spawn failed"),
        };
        var vm = Build(flyout, new UnusedChatApi(), voice);

        await vm.AttachTalkCommand.ExecuteAsync(null);

        Assert.False(vm.IsRecording);
        Assert.Equal("voice sidecar unavailable: spawn failed", vm.VoiceHintText);
        Assert.Equal("Talk", vm.AttachTalkLabel);
    }

    [Fact]
    public async Task Talk_Stop_NotRecording409_ResetsWithEndedHint()
    {
        Strings.Load("en");
        var flyout = new RecordingFlyout();
        var voice = new FakeVoiceApi
        {
            OnStop = () => throw new VoiceApiException(409, "No recording in progress"),
        };
        var vm = Build(flyout, new UnusedChatApi(), voice);

        await vm.AttachTalkCommand.ExecuteAsync(null); // arm
        await vm.AttachTalkCommand.ExecuteAsync(null); // stop → backend says it's gone

        Assert.False(vm.IsRecording);
        Assert.False(vm.IsTranscribing);
        Assert.Equal(Strings.Get("voice.recordingEnded"), vm.VoiceHintText);
        Assert.Equal("", vm.PromptText); // nothing invented
    }

    [Fact]
    public async Task Talk_Stop_SttFailure_ResetsAndShowsMessage()
    {
        Strings.Load("en");
        var flyout = new RecordingFlyout();
        var voice = new FakeVoiceApi
        {
            OnStop = () => throw new VoiceApiException(502, "voice sidecar failed"),
        };
        var vm = Build(flyout, new UnusedChatApi(), voice);

        await vm.AttachTalkCommand.ExecuteAsync(null);
        await vm.AttachTalkCommand.ExecuteAsync(null);

        Assert.False(vm.IsRecording);
        Assert.False(vm.IsTranscribing);
        Assert.Equal("voice sidecar failed", vm.VoiceHintText);
    }

    // -- recording-state poll (§5.2 watchdog visibility + M1 transcript recovery) -----------

    [Fact]
    public async Task Talk_Poll_ReportsBackendElapsed()
    {
        Strings.Load("en");
        var voice = new FakeVoiceApi
        {
            State = new VoiceStateDto(true, false, 7, 0.4f, "nina", "en"),
        };
        var vm = Build(new RecordingFlyout(), new UnusedChatApi(), voice);

        await vm.AttachTalkCommand.ExecuteAsync(null);
        await vm.PollVoiceStateOnceAsync();

        Assert.Equal(7, vm.RecordingElapsedSeconds);
        Assert.Equal("0:07", vm.AttachTalkLabel);
        Assert.True(vm.IsRecording);
        Assert.Equal(0, voice.StopCalls); // a live recording is never stopped by a poll
    }

    [Fact]
    public async Task Talk_Poll_WatchdogEnded_RecoversTranscriptViaStopPath()
    {
        Strings.Load("en");
        var voice = new FakeVoiceApi
        {
            // the 120 s watchdog fired server-side — state says: not recording
            State = new VoiceStateDto(false, false, 120, 0f, "nina", "en"),
            // M1: the backend KEEPS the buffer after the watchdog — stop returns it,
            // so the poll recovers the transcript instead of dropping 2 min of audio.
            OnStop = () => Task.FromResult(new VoiceTranscriptDto("watchdog recovery", "en", 120)),
        };
        var vm = Build(new RecordingFlyout(), new UnusedChatApi(), voice);

        await vm.AttachTalkCommand.ExecuteAsync(null);
        Assert.True(vm.IsRecording);

        await vm.PollVoiceStateOnceAsync();

        Assert.Equal(1, voice.StopCalls); // the poll ran the stop path
        Assert.False(vm.IsRecording);
        Assert.False(vm.IsTranscribing);
        Assert.Equal("watchdog recovery", vm.PromptText); // recovered transcript lands EDITABLE
        Assert.Equal(Strings.Get("voice.transcribed"), vm.VoiceHintText);
        Assert.Equal("Talk", vm.AttachTalkLabel); // chip back to idle
    }

    [Fact]
    public async Task Talk_Poll_WatchdogEnded_Stop409_FallsBackToEndedHint()
    {
        Strings.Load("en");
        var voice = new FakeVoiceApi
        {
            State = new VoiceStateDto(false, false, 120, 0f, "nina", "en"),
            // the backend already finalized/discarded the recording (e.g. the turn
            // completed elsewhere) — nothing recoverable, no transcript invented.
            OnStop = () => throw new VoiceApiException(409, "No recording in progress"),
        };
        var vm = Build(new RecordingFlyout(), new UnusedChatApi(), voice);

        await vm.AttachTalkCommand.ExecuteAsync(null);
        await vm.PollVoiceStateOnceAsync();

        Assert.Equal(1, voice.StopCalls);
        Assert.False(vm.IsRecording);
        Assert.False(vm.IsTranscribing);
        Assert.Equal(Strings.Get("voice.recordingEnded"), vm.VoiceHintText);
        Assert.Equal("", vm.PromptText);
    }

    [Fact]
    public async Task Talk_Poll_WatchdogEnded_EmptyTranscript_ShowsEmptyHint()
    {
        Strings.Load("en");
        var voice = new FakeVoiceApi
        {
            State = new VoiceStateDto(false, false, 120, 0f, "nina", "en"),
            OnStop = () => Task.FromResult(new VoiceTranscriptDto("", "en", 120)),
        };
        var vm = Build(new RecordingFlyout(), new UnusedChatApi(), voice);

        await vm.AttachTalkCommand.ExecuteAsync(null);
        await vm.PollVoiceStateOnceAsync();

        Assert.Equal(1, voice.StopCalls);
        Assert.Equal(Strings.Get("voice.transcribedEmpty"), vm.VoiceHintText);
        Assert.Equal("", vm.PromptText);
        Assert.False(vm.IsTranscribing);
    }

    [Fact]
    public async Task Talk_Poll_AfterRecovery_LateTickIsNoOp()
    {
        Strings.Load("en");
        var voice = new FakeVoiceApi
        {
            State = new VoiceStateDto(false, false, 120, 0f, "nina", "en"),
            OnStop = () => Task.FromResult(new VoiceTranscriptDto("recovered", "en", 120)),
        };
        var vm = Build(new RecordingFlyout(), new UnusedChatApi(), voice);

        await vm.AttachTalkCommand.ExecuteAsync(null);
        await vm.PollVoiceStateOnceAsync(); // recovers the transcript
        await vm.PollVoiceStateOnceAsync(); // late tick — the session is already consumed

        Assert.Equal(1, voice.StopCalls); // no second stop against a dead session
        Assert.Equal("recovered", vm.PromptText);
    }

    [Fact]
    public async Task Talk_Poll_UnreachableBackend_KeepsLastKnownState()
    {
        Strings.Load("en");
        var voice = new FakeVoiceApi();
        var vm = Build(new RecordingFlyout(), new UnusedChatApi(), voice);
        await vm.AttachTalkCommand.ExecuteAsync(null);
        await vm.PollVoiceStateOnceAsync(); // elapsed 0 applied

        voice.OnGetState = _ => throw new HttpRequestException("down");
        await vm.PollVoiceStateOnceAsync(); // must not crash, must not reset

        Assert.True(vm.IsRecording);
        Assert.Equal(0, vm.RecordingElapsedSeconds);
    }

    [Fact]
    public async Task Talk_RapidStartStopCycles_PollLifecycleStaysCoherent()
    {
        // m9 guard: every second click cancels the recording-state poll while its
        // background loop may still be awaiting its next tick. The CTS is never
        // disposed out from under the loop (cancel-only), and the state machine
        // (chip, hint, transcription flags) must stay coherent through the cycles.
        Strings.Load("en");
        var voice = new FakeVoiceApi(); // stop returns the default "transcript"
        var vm = Build(new RecordingFlyout(), new UnusedChatApi(), voice);

        for (var cycle = 0; cycle < 5; cycle++)
        {
            await vm.AttachTalkCommand.ExecuteAsync(null); // arm → starts the poll
            Assert.True(vm.IsRecording);
            await vm.AttachTalkCommand.ExecuteAsync(null); // stop → cancels the poll + STT
            Assert.False(vm.IsRecording);
            Assert.False(vm.IsTranscribing);
        }

        Assert.Equal(5, voice.StartCalls);
        Assert.Equal(5, voice.StopCalls);
        Assert.Equal("transcript", vm.PromptText); // the last cycle's transcript landed
        Assert.Equal(Strings.Get("voice.transcribed"), vm.VoiceHintText);
    }

    [Fact]
    public void VoiceClientTimeout_MatchesBackendSidecarBudget()
    {
        // m2: the first STT lazy-starts the sidecar AND can download model weights —
        // the widget client must never abort before the backend's own 600 s budget
        // (VoiceSidecarClient), or a slow first transcription dies client-side.
        Assert.True(VoiceApiClient.RecommendedClientTimeout >= TimeSpan.FromSeconds(600));
    }

    // -- Read-aloud (§5.3 template 1: target "audio" → speak, not chat) ----------------------

    [Fact]
    public async Task Speak_AudioTargetTemplate_RoutesToSpeakNotChat()
    {
        Strings.Load("en");
        var flyout = new RecordingFlyout();
        var chat = new UnusedChatApi();
        var voice = new FakeVoiceApi();
        var vm = Build(flyout, chat, voice, new FakeTemplateApi());

        // template #1 "Read aloud" — routing reads the BACKEND target field, no id logic
        vm.SelectedTemplate = new TemplateOption("read-aloud", "Read aloud",
            "Read the following text aloud: {text}", "audio");
        vm.PromptText = "Hello world";

        await vm.SendCommand.ExecuteAsync(null);

        Assert.Equal(1, voice.SpeakCalls);
        Assert.Equal("Hello world", Assert.Single(voice.SpokenInputs));
        Assert.Equal(0, chat.StreamCalls); // the chat stream must NOT run
        Assert.Empty(flyout.Failures);
        Assert.Equal("", vm.PromptText); // what you sent is what the backend spoke
        Assert.False(vm.IsSpeaking);
        Assert.Equal(Strings.Get("voice.spoken"), vm.VoiceHintText);
    }

    [Fact]
    public async Task Speak_NonAudioTarget_StillStreamsChat()
    {
        Strings.Load("en");
        var flyout = new RecordingFlyout();
        var voice = new FakeVoiceApi();
        var chat = new FakeChatApi(_ => Frames(
            Frame("chat-conversation", """{"conversationId":"c1"}"""),
            Frame("chat-token", """{"text":"hi"}"""),
            Frame("chat-done", """{"conversationId":"c1","messageId":"m1"}""")));
        var vm = Build(flyout, chat, voice);

        vm.SelectedTemplate = new TemplateOption("explain-context", "Explain xxx",
            "Explain {xxx}", "chat");
        vm.PromptText = "why?";

        await vm.SendCommand.ExecuteAsync(null);

        Assert.Equal(0, voice.SpeakCalls);
        Assert.Equal(1, chat.StreamCalls);
        Assert.Equal(1, flyout.CompleteCount);
    }

    [Fact]
    public async Task Speak_NoPlayer503_ShowsClearErrorAndKeepsPrompt()
    {
        Strings.Load("en");
        var flyout = new RecordingFlyout();
        var voice = new FakeVoiceApi
        {
            OnSpeak = _ => throw new VoiceApiException(503,
                "voice sidecar unavailable: no audio playback tool found (pw-play or paplay)"),
        };
        var vm = Build(flyout, new UnusedChatApi(), voice, new FakeTemplateApi());

        vm.SelectedTemplate = new TemplateOption("read-aloud", "Read aloud",
            "Read the following text aloud: {text}", "audio");
        vm.PromptText = "Hallo Welt";

        await vm.SendCommand.ExecuteAsync(null);

        Assert.Equal(1, voice.SpeakCalls);
        Assert.Equal("Hallo Welt", vm.PromptText); // kept for a retry
        Assert.Contains("no audio playback tool", vm.VoiceHintText, StringComparison.Ordinal);
        Assert.False(vm.IsSpeaking);
        Assert.False(vm.IsBusy);
    }

    // -- Unit C rendering contract: ONE token frame with the FULL Markdown ---------------------

    [Fact]
    public async Task Send_SingleTokenMarkdownFrame_RendersWholeAnswerOnce()
    {
        Strings.Load("en");
        var flyout = new RecordingFlyout();

        // template #6 answers arrive as ONE token frame with the complete Markdown —
        // the flyout must render it as one whole answer (no word-by-word assumption,
        // no empty-stream race): exactly one AppendToken with the verbatim text, then
        // Complete — never Fail.
        const string markdown = "# Extracted text\n\n**Bold** and `code` with a list:\n\n- one\n- two";
        var chat = new FakeChatApi(_ => Frames(
            Frame("chat-conversation", """{"conversationId":"c1"}"""),
            Frame("chat-token", JsonSerializer.Serialize(new { text = markdown })),
            Frame("chat-done", """{"conversationId":"c1","messageId":"m1","source":"screenshot"}""")));
        var vm = Build(flyout, chat, new FakeVoiceApi());
        vm.PromptText = "extract";

        await vm.SendCommand.ExecuteAsync(null);

        Assert.Equal(markdown, Assert.Single(flyout.Tokens));
        Assert.Equal(1, flyout.CompleteCount);
        Assert.Empty(flyout.Failures);
        Assert.False(vm.IsSending);
        Assert.Equal("", vm.PromptText);
    }

    // -- transcript prompt cue (ui-review fix 4) --------------------------------------------------

    [Fact]
    public async Task TranscriptPromptCue_OnWhileWaiting_OffOnSendClearOrTemplateOverwrite()
    {
        Strings.Load("en");
        var voice = new FakeVoiceApi
        {
            OnStop = () => Task.FromResult(new VoiceTranscriptDto("buy milk", "en", 1)),
        };
        var chat = new FakeChatApi(_ => Frames(
            Frame("chat-done", """{"conversationId":"c1","messageId":"m1"}""")));
        var vm = Build(new RecordingFlyout(), chat, voice, new FakeTemplateApi());

        // transcript lands → cue ON (the prompt border turns amber in the view)
        await vm.AttachTalkCommand.ExecuteAsync(null);
        await vm.AttachTalkCommand.ExecuteAsync(null);
        Assert.Equal("buy milk", vm.PromptText);
        Assert.True(vm.PromptHasTranscript);

        // a template overwrite replaces the prompt → cue OFF
        vm.SelectedTemplate = new TemplateOption("t", "T", "body", "chat");
        Assert.Equal("rendered body", vm.PromptText);
        Assert.False(vm.PromptHasTranscript);

        // user clears the prompt → cue OFF
        await vm.AttachTalkCommand.ExecuteAsync(null);
        await vm.AttachTalkCommand.ExecuteAsync(null);
        Assert.True(vm.PromptHasTranscript);
        vm.PromptText = "";
        Assert.False(vm.PromptHasTranscript);

        // send consumes the transcript → cue OFF
        await vm.AttachTalkCommand.ExecuteAsync(null);
        await vm.AttachTalkCommand.ExecuteAsync(null);
        Assert.True(vm.PromptHasTranscript);
        await vm.SendCommand.ExecuteAsync(null);
        Assert.False(vm.PromptHasTranscript);
        Assert.Equal("", vm.PromptText);
    }

    // -- hint-strip exclusivity (phase3-polish screenshot defect) --------------------------------

    [Fact]
    public void VoiceHint_Set_RaisesShowIdleHintNotification_MicrocopyNeverOverlaps()
    {
        Strings.Load("en");
        var vm = Build(new RecordingFlyout(), new UnusedChatApi(), new FakeVoiceApi());
        // Fresh VM is connected with no hint → the idle microcopy owns the strip.
        Assert.True(vm.ShowIdleHint);

        var notified = new List<string?>();
        vm.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

        vm.VoiceHintText = "Listening…";
        Assert.False(vm.ShowIdleHint);                                  // derived state…
        Assert.Contains(nameof(vm.ShowIdleHint), notified);             // …and the view hears it
        Assert.True(vm.HasVoiceHint);
        Assert.False(vm.ShowOfflineHint);

        vm.VoiceHintText = null;
        Assert.True(vm.ShowIdleHint);
        Assert.Contains(nameof(vm.ShowIdleHint), notified);
    }

    // -- i18n parity (§10): en/de key sets and format placeholders must not drift -------------

    [Fact]
    public void Strings_EnDe_KeepKeyAndPlaceholderParity()
    {
        var en = EmbeddedSet("en");
        var de = EmbeddedSet("de");

        Assert.Equal(
            en.Keys.OrderBy(k => k, StringComparer.Ordinal),
            de.Keys.OrderBy(k => k, StringComparer.Ordinal));

        foreach (var (key, enValue) in en)
        {
            // e.g. voice.recording keeps {0} in both languages
            Assert.Equal(
                string.Join("|", Placeholders(enValue)),
                string.Join("|", Placeholders(de[key])),
                ignoreCase: true);
        }
    }

    private static Dictionary<string, string> EmbeddedSet(string language)
    {
        var assembly = typeof(Strings).Assembly;
        var name = assembly.GetManifestResourceNames()
            .First(n => n.EndsWith($"Strings-{language}.json", StringComparison.OrdinalIgnoreCase));
        using var stream = assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Strings-{language}.json not embedded");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream) ?? [];
    }

    private static string[] Placeholders(string value) =>
        System.Text.RegularExpressions.Regex.Matches(value, @"\{\d+\}")
            .Select(m => m.Value)
            .OrderBy(v => v, StringComparer.Ordinal)
            .ToArray();

    // -- fixtures -------------------------------------------------------------------------------

    private static WidgetViewModel Build(
        RecordingFlyout flyout, IChatApiClient chat, FakeVoiceApi voice,
        ITemplateApiClient? templates = null)
    {
        var vm = new WidgetViewModel(
            new NoopWindowActions(),
            new NoopBrowserLauncher(),
            new ShellConfig { ConfigDir = Path.GetTempPath(), Port = ShellConfig.DefaultPort },
            new UnreachableStateApi(),
            chat,
            templates ?? new UnreachableTemplateApi(),
            new NullClipboard(),
            flyout,
            voice);
        // Headless: apply async pushes synchronously (no Avalonia dispatcher running).
        vm.UiInvoke = static action => action();
        return vm;
    }

    private static ChatFrame Frame(string type, string payloadJson) =>
        new(type, JsonSerializer.Deserialize<JsonElement>(payloadJson), null);

    private static async IAsyncEnumerable<ChatFrame> Frames(params ChatFrame[] frames)
    {
        foreach (var frame in frames)
            yield return frame;
    }

    private sealed class FakeVoiceApi : IVoiceApiClient
    {
        public int StartCalls { get; private set; }
        public int StopCalls { get; private set; }
        public int SpeakCalls { get; private set; }
        public List<string> SpokenInputs { get; } = [];

        public VoiceStateDto State { get; set; } = new(true, false, 0, 0f, "nina", "en");

        public Func<Task<VoiceRecordStartDto>>? OnStart { get; set; }
        public Func<Task<VoiceTranscriptDto>>? OnStop { get; set; }
        public Func<string, Task<VoiceSpeakResultDto>>? OnSpeak { get; set; }
        public Func<CancellationToken, Task<VoiceStateDto>>? OnGetState { get; set; }

        public Task<VoiceRecordStartDto> StartRecordingAsync(CancellationToken ct = default)
        {
            StartCalls++;
            return OnStart?.Invoke() ?? Task.FromResult(new VoiceRecordStartDto(true, 120, false));
        }

        public Task<VoiceTranscriptDto> StopRecordingAsync(CancellationToken ct = default)
        {
            StopCalls++;
            return OnStop?.Invoke() ?? Task.FromResult(new VoiceTranscriptDto("transcript", "en", 1.5));
        }

        public Task<VoiceStateDto> GetStateAsync(CancellationToken ct = default) =>
            OnGetState?.Invoke(ct) ?? Task.FromResult(State);

        public Task<VoiceSpeakResultDto> SpeakAsync(string input, CancellationToken ct = default)
        {
            SpeakCalls++;
            SpokenInputs.Add(input);
            return OnSpeak?.Invoke(input)
                   ?? Task.FromResult(new VoiceSpeakResultDto(true, "nina", "en", 24000, 1.0));
        }
    }

    /// <summary>Flyout double that records every appended token (rendering assertions).</summary>
    private sealed class RecordingFlyout : IChatFlyout
    {
        public List<string> Tokens { get; } = [];
        public List<string> Failures { get; } = [];
        public int CompleteCount { get; private set; }

        public event Action? StopRequested;

        /// <summary>Simulates the flyout's Stop button (parity with WidgetViewModelTests).</summary>
        public void RaiseStop() => StopRequested?.Invoke();

        public void StartTurn() { }
        public void SetConversation(string conversationId) { }
        public void AppendToken(string text) => Tokens.Add(text);
        public void Complete() => CompleteCount++;
        public void Fail(string message) => Failures.Add(message);
        public void Hide() { }
    }

    private sealed class FakeChatApi(
        Func<CancellationToken, IAsyncEnumerable<ChatFrame>> stream) : IChatApiClient
    {
        public int StreamCalls { get; private set; }

        public IAsyncEnumerable<ChatFrame> StreamChatAsync(
            ChatStreamRequestDto request, CancellationToken ct = default)
        {
            StreamCalls++;
            return stream(ct);
        }
    }

    /// <summary>Chat client that must never run in the voice-only paths.</summary>
    private sealed class UnusedChatApi : IChatApiClient
    {
        public int StreamCalls { get; private set; }

        public IAsyncEnumerable<ChatFrame> StreamChatAsync(
            ChatStreamRequestDto request, CancellationToken ct = default)
        {
            StreamCalls++;
            throw new InvalidOperationException("the chat stream must not run here");
        }
    }

    /// <summary>Template render double — renders deterministically (no backend).</summary>
    private sealed class FakeTemplateApi : ITemplateApiClient
    {
        public Task<IReadOnlyList<TemplateDto>> GetAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TemplateDto>>([]);

        public Task<TemplateDto?> CreateAsync(TemplateUpsertDto dto, CancellationToken ct = default) =>
            Task.FromResult<TemplateDto?>(null);

        public Task<TemplateDto?> UpdateAsync(string id, TemplateUpsertDto dto, CancellationToken ct = default) =>
            Task.FromResult<TemplateDto?>(null);

        public Task<bool> DeleteAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(false);

        public Task<TemplateRenderResultDto?> RenderAsync(
            string id, TemplateRenderRequestDto request, CancellationToken ct = default) =>
            Task.FromResult<TemplateRenderResultDto?>(
                new TemplateRenderResultDto("rendered body", []));
    }

    private sealed class NoopWindowActions : IWindowActions
    {
        public void Minimize() { }
        public void HideToTray() { }
        public void ShowFromTray() { }
    }

    private sealed class NoopBrowserLauncher : IBrowserLauncher
    {
        public void Open(string url) { }
    }

    private sealed class UnreachableStateApi : IStateApiClient
    {
        public Task<StateSnapshotDto> GetStateAsync(CancellationToken ct = default) =>
            throw new NotSupportedException("the voice tests do not poll /api/state");

        public Task<RecordingStatusDto> SetScreenRecordingAsync(bool on, CancellationToken ct = default) =>
            throw new NotSupportedException("the voice tests never toggle screen recording");

        public Task<AudioTodoDto> ToggleAudioTodoAsync(bool enabled, CancellationToken ct = default) =>
            throw new NotSupportedException("the voice tests never toggle Audio→TODO");
    }

    private sealed class UnreachableTemplateApi : ITemplateApiClient
    {
        public Task<IReadOnlyList<TemplateDto>> GetAllAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<TemplateDto?> CreateAsync(TemplateUpsertDto dto, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<TemplateDto?> UpdateAsync(string id, TemplateUpsertDto dto, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<bool> DeleteAsync(string id, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<TemplateRenderResultDto?> RenderAsync(
            string id, TemplateRenderRequestDto request, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class NullClipboard : IClipboardService
    {
        public Task<string?> GetTextAsync() => Task.FromResult<string?>(null);
    }
}
