using System.Text.Json;
using Eva.Shell;
using Eva.Shell.Services;
using Eva.Shell.ViewModels;

namespace Eva.Tests;

/// <summary>
/// Phase 3 Unit D — widget voice UX (§5.2 Talk) at the view-model level with fake
/// API clients: the Talk flow (start → recording state → second click → transcript
/// lands EDITABLE in the prompt), the 409/sidecar-error paths, the backend-state poll
/// that RECOVERS the transcript through the stop path when the 120 s watchdog ends
/// the recording (M1: the backend keeps the buffer) and the Unit C rendering contract
/// (a single chat-token frame carrying the FULL Markdown must render as one whole
/// answer — no word-by-word assumption, no empty-stream race). (Wave 2b: the
/// read-aloud routing went with the retired template system.)
/// Thin-client discipline: the VM triggers API calls and displays backend results;
/// these tests prove it owns no recording/STT logic of its own.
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
    public async Task TranscriptPromptCue_OnWhileWaiting_OffOnClearOrSend()
    {
        Strings.Load("en");
        var voice = new FakeVoiceApi
        {
            OnStop = () => Task.FromResult(new VoiceTranscriptDto("buy milk", "en", 1)),
        };
        var chat = new FakeChatApi(_ => Frames(
            Frame("chat-done", """{"conversationId":"c1","messageId":"m1"}""")));
        var vm = Build(new RecordingFlyout(), chat, voice);

        // transcript lands → cue ON (the prompt border turns amber in the view)
        await vm.AttachTalkCommand.ExecuteAsync(null);
        await vm.AttachTalkCommand.ExecuteAsync(null);
        Assert.Equal("buy milk", vm.PromptText);
        Assert.True(vm.PromptHasTranscript);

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

        // Wave 2b (CR 2026-12-25): the template system and the ⏺ Rec / 🎙 Audio→TODO
        // toggles are REMOVED — their keys must not linger in either set.
        Assert.DoesNotContain(en.Keys, k => k.StartsWith("template.", StringComparison.Ordinal));
        Assert.DoesNotContain(de.Keys, k => k.StartsWith("template.", StringComparison.Ordinal));
        Assert.DoesNotContain(en.Keys.Concat(de.Keys), k => k == "tooltip.templateManager");
        foreach (var key in new[]
        {
            "toggle.rec", "tooltip.rec", "toggle.audio", "toggle.audio.system",
            "tooltip.audioTodo", "tooltip.audioTodo.capturing", "tooltip.audioTodo.capturingSystem",
            "recording.audioTodo.on", "recording.audioTodo.off", "recording.audioTodo.failed",
            "recording.screen.on", "recording.screen.off", "recording.screen.failed",
            "voice.talk.audioBlocked", "audio.error.accessDenied", "audio.error.noDevice",
            "audio.error.deviceLost", "audio.error.failed", "tray.tooltip.listening",
            "voice.speaking", "voice.spoken",
        })
        {
            Assert.False(en.ContainsKey(key), $"EN still carries the retired key {key}");
            Assert.False(de.ContainsKey(key), $"DE still carries the retired key {key}");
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
        RecordingFlyout flyout, IChatApiClient chat, FakeVoiceApi voice)
    {
        var vm = new WidgetViewModel(
            new NoopWindowActions(),
            new NoopBrowserLauncher(),
            new ShellConfig { ConfigDir = Path.GetTempPath(), Port = ShellConfig.DefaultPort },
            new UnreachableStateApi(),
            chat,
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

        public VoiceStateDto State { get; set; } = new(true, false, 0, 0f, "nina", "en");

        public Func<Task<VoiceRecordStartDto>>? OnStart { get; set; }
        public Func<Task<VoiceTranscriptDto>>? OnStop { get; set; }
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
    }

    private sealed class NullClipboard : IClipboardService
    {
        public Task<string?> GetTextAsync() => Task.FromResult<string?>(null);
    }
}
