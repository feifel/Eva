using Eva.Shell;
using Eva.Shell.Services;
using Eva.Shell.ViewModels;

namespace Eva.Tests;

/// <summary>
/// Phase 4 Unit B — the ⏺ Rec toggle (§5.4) at the view-model level: the widget posts
/// POST /api/state/recording/screen with the inverse of its current state, applies the
/// RETURNED snapshot immediately (the red ● indicator), and on failure keeps the last
/// known state + shows a hint — the /api/state poll stays the reconciliation path
/// (thin-client discipline: no local recording logic). Also proves the
/// AllowConcurrentExecutions=false double-click safety the chip binding relies on.
/// </summary>
public sealed class WidgetRecordingToggleTests
{
    [Fact]
    public async Task Toggle_OffToOn_PostsInverseAndAppliesReturnedStatus()
    {
        Strings.Load("en");
        var state = new FakeStateApi();
        var vm = Build(state);

        Assert.False(vm.ScreenRecording);

        await vm.ToggleScreenRecordingCommand.ExecuteAsync(null);

        Assert.Equal([true], state.ToggledValues); // the request body carried the inverse
        Assert.True(vm.ScreenRecording);           // the returned snapshot is applied at once
        Assert.Equal(Strings.Get("recording.screen.on"), vm.VoiceHintText);
    }

    [Fact]
    public async Task Toggle_OnToOff_PostsFalseAndClearsIndicator()
    {
        Strings.Load("en");
        var state = new FakeStateApi();
        var vm = Build(state);
        vm.ScreenRecording = true; // backend truth from the last poll

        await vm.ToggleScreenRecordingCommand.ExecuteAsync(null);

        Assert.Equal([false], state.ToggledValues);
        Assert.False(vm.ScreenRecording); // the red ● is gone (§5.4 visible indicator)
        Assert.Equal(Strings.Get("recording.screen.off"), vm.VoiceHintText);
    }

    [Fact]
    public async Task Toggle_ReturnedSnapshot_WinsOverRequestedValue()
    {
        // The response — never the request — is the truth: the endpoint may answer with
        // a state changed elsewhere (idempotent transitions, §4 contract note).
        Strings.Load("en");
        var state = new FakeStateApi
        {
            OnToggle = _ => Task.FromResult(new RecordingStatusDto(false, true)),
        };
        var vm = Build(state);
        vm.ScreenRecording = false;

        await vm.ToggleScreenRecordingCommand.ExecuteAsync(null);

        Assert.Equal([true], state.ToggledValues); // we ASKED for on …
        Assert.False(vm.ScreenRecording);          // … but the backend answered off
        Assert.True(vm.AudioRecording);
        Assert.Equal(Strings.Get("recording.screen.off"), vm.VoiceHintText);
    }

    [Fact]
    public async Task Toggle_Failure_KeepsLastKnownStateAndShowsHint()
    {
        // Revert semantics: the toggle is NOT optimistic, so a failed call leaves the
        // last known state untouched and the hint explains. The next /api/state poll
        // reconciles anything the backend did flip before its persistence error.
        Strings.Load("en");
        var state = new FakeStateApi
        {
            OnToggle = _ => throw new HttpRequestException("backend down"),
        };
        var vm = Build(state);

        vm.ScreenRecording = false;
        await vm.ToggleScreenRecordingCommand.ExecuteAsync(null);

        Assert.False(vm.ScreenRecording); // nothing flipped locally
        Assert.Equal(Strings.Get("recording.screen.failed"), vm.VoiceHintText);

        vm.ScreenRecording = true;
        await vm.ToggleScreenRecordingCommand.ExecuteAsync(null);

        Assert.True(vm.ScreenRecording); // still the last known truth
        Assert.Equal(Strings.Get("recording.screen.failed"), vm.VoiceHintText);
    }

    [Fact]
    public async Task Toggle_InFlight_CanExecuteIsFalse_SoTheChipBindingBlocksDoubleClicks()
    {
        // AllowConcurrentExecutions=false: while the POST runs, CanExecute flips to
        // false — Avalonia disables the bound chip, so a double click cannot fire a
        // second toggle. It flips back when the call completes.
        Strings.Load("en");
        var gate = new TaskCompletionSource<RecordingStatusDto>();
        var state = new FakeStateApi { OnToggle = _ => gate.Task };
        var vm = Build(state);

        Assert.True(vm.ToggleScreenRecordingCommand.CanExecute(null));

        var inFlight = vm.ToggleScreenRecordingCommand.ExecuteAsync(null);

        Assert.True(vm.ToggleScreenRecordingCommand.IsRunning);
        Assert.False(vm.ToggleScreenRecordingCommand.CanExecute(null));

        gate.SetResult(new RecordingStatusDto(true, false));
        await inFlight;

        Assert.False(vm.ToggleScreenRecordingCommand.IsRunning);
        Assert.True(vm.ToggleScreenRecordingCommand.CanExecute(null));
        Assert.Equal([true], state.ToggledValues); // exactly one POST
    }

    // -- Phase 5 §5.4 Audio→TODO toggle (the same contract as the Rec toggle) ---------------------

    [Fact]
    public async Task AudioTodoToggle_OffToOn_PostsInverseAndAppliesReturnedState()
    {
        Strings.Load("en");
        var state = new FakeStateApi();
        var vm = Build(state);

        Assert.False(vm.AudioTodoEnabled);

        await vm.ToggleAudioRecordingCommand.ExecuteAsync(null);

        Assert.Equal([true], state.AudioToggledValues); // the request body carried the inverse
        Assert.True(vm.AudioTodoEnabled);               // the returned snapshot is applied at once
        Assert.Equal(Strings.Get("recording.audioTodo.on"), vm.VoiceHintText);
    }

    [Fact]
    public async Task AudioTodoToggle_Capturing_ReturnDrivesTheLiveIndicator()
    {
        // The backend answers with capturing=true the moment the rolling loop starts —
        // the chip's red ● indicator (§5.4 visible-indicator requirement) follows.
        Strings.Load("en");
        var state = new FakeStateApi
        {
            OnAudioToggle = _ => Task.FromResult(
                new AudioTodoDto(true, true, DateTimeOffset.UtcNow, true, "en")),
        };
        var vm = Build(state);

        await vm.ToggleAudioRecordingCommand.ExecuteAsync(null);

        Assert.True(vm.AudioTodoEnabled);
        Assert.True(vm.AudioTodoCapturing); // the red ● is live
    }

    [Fact]
    public async Task AudioTodoToggle_Failure_KeepsLastKnownStateAndShowsHint()
    {
        Strings.Load("en");
        var state = new FakeStateApi
        {
            OnAudioToggle = _ => throw new HttpRequestException("backend down"),
        };
        var vm = Build(state);

        await vm.ToggleAudioRecordingCommand.ExecuteAsync(null);

        Assert.False(vm.AudioTodoEnabled); // nothing flipped locally (not optimistic)
        Assert.Equal(Strings.Get("recording.audioTodo.failed"), vm.VoiceHintText);
    }

    [Fact]
    public void Apply_WithAudioTodoBlock_ReflectsBackendTruth()
    {
        // Older backends without the block keep the chip off (null-defensive Apply).
        Strings.Load("en");
        var vm = Build(new FakeStateApi());

        vm.Apply(Snapshot(null));
        Assert.False(vm.AudioTodoEnabled);
        Assert.False(vm.AudioTodoCapturing);

        vm.Apply(Snapshot(new AudioTodoDto(true, true, null, true, "de")));
        Assert.True(vm.AudioTodoEnabled);
        Assert.True(vm.AudioTodoCapturing);

        vm.Apply(Snapshot(new AudioTodoDto(true, false, null, true, "de")));
        Assert.True(vm.AudioTodoEnabled);
        Assert.False(vm.AudioTodoCapturing); // enabled-but-idle: the violet "armed" state
    }

    [Fact]
    public void TalkGate_AudioTodoOn_DisablesTalk_WithLocalizedHint()
    {
        // §5.4 collision: both mic surfaces share the microphone — while Audio→TODO
        // owns it the Talk chip is gated and the tooltip explains why.
        Strings.Load("en");
        var vm = Build(new FakeStateApi());

        Assert.True(vm.IsTalkAvailable);

        vm.AudioTodoEnabled = true;

        Assert.False(vm.IsTalkAvailable);
        Assert.True(vm.AudioTodoActive);
        Assert.Equal(Strings.Get("voice.talk.audioBlocked"), vm.TalkTooltip);

        vm.AudioTodoEnabled = false;

        Assert.True(vm.IsTalkAvailable);
        Assert.Equal(Strings.Get("voice.talk.tooltip"), vm.TalkTooltip);
    }

    private static StateSnapshotDto Snapshot(AudioTodoDto? audioTodo) =>
        new("0.0.0", DateTimeOffset.UtcNow, [], [], new RecordingStatusDto(false, false), audioTodo);

    // -- fixture ------------------------------------------------------------------------------

    private static WidgetViewModel Build(IStateApiClient state)
    {
        var vm = new WidgetViewModel(
            new NoopWindowActions(),
            new NoopBrowserLauncher(),
            new ShellConfig { ConfigDir = Path.GetTempPath(), Port = ShellConfig.DefaultPort },
            state,
            new UnreachableChatApi(),
            new UnreachableTemplateApi(),
            new NullClipboard(),
            new NoopFlyout(),
            new UnreachableVoiceApi());
        // Headless: apply async pushes synchronously (no Avalonia dispatcher running).
        vm.UiInvoke = static action => action();
        return vm;
    }

    private sealed class FakeStateApi : IStateApiClient
    {
        public List<bool> ToggledValues { get; } = [];

        public Func<bool, Task<RecordingStatusDto>>? OnToggle { get; set; }

        public List<bool> AudioToggledValues { get; } = [];

        public Func<bool, Task<AudioTodoDto>>? OnAudioToggle { get; set; }

        public Task<StateSnapshotDto> GetStateAsync(CancellationToken ct = default) =>
            throw new NotSupportedException("these tests do not poll /api/state");

        public Task<RecordingStatusDto> SetScreenRecordingAsync(bool on, CancellationToken ct = default)
        {
            ToggledValues.Add(on);
            return OnToggle?.Invoke(on)
                   ?? Task.FromResult(new RecordingStatusDto(on, false)); // echo the request
        }

        public Task<AudioTodoDto> ToggleAudioTodoAsync(bool enabled, CancellationToken ct = default)
        {
            AudioToggledValues.Add(enabled);
            return OnAudioToggle?.Invoke(enabled)
                   ?? Task.FromResult(new AudioTodoDto(enabled, false, null, null, "en")); // echo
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

    private sealed class NoopFlyout : IChatFlyout
    {
        public event Action? StopRequested { add { } remove { } }

        public void StartTurn() { }
        public void SetConversation(string conversationId) { }
        public void AppendToken(string text) { }
        public void Complete() { }
        public void Fail(string message) { }
        public void Hide() { }
    }

    private sealed class UnreachableChatApi : IChatApiClient
    {
        public IAsyncEnumerable<ChatFrame> StreamChatAsync(
            ChatStreamRequestDto request, CancellationToken ct = default) =>
            throw new NotSupportedException("the toggle never runs a chat turn");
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

    private sealed class UnreachableVoiceApi : IVoiceApiClient
    {
        public Task<VoiceRecordStartDto> StartRecordingAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<VoiceTranscriptDto> StopRecordingAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<VoiceStateDto> GetStateAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<VoiceSpeakResultDto> SpeakAsync(string input, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class NullClipboard : IClipboardService
    {
        public Task<string?> GetTextAsync() => Task.FromResult<string?>(null);
    }
}
