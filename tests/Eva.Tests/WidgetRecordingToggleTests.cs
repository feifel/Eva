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

        public Task<StateSnapshotDto> GetStateAsync(CancellationToken ct = default) =>
            throw new NotSupportedException("these tests do not poll /api/state");

        public Task<RecordingStatusDto> SetScreenRecordingAsync(bool on, CancellationToken ct = default)
        {
            ToggledValues.Add(on);
            return OnToggle?.Invoke(on)
                   ?? Task.FromResult(new RecordingStatusDto(on, false)); // echo the request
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
