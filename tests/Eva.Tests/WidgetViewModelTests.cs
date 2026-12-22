using System.Text.Json;
using Eva.Shell;
using Eva.Shell.Services;
using Eva.Shell.ViewModels;

namespace Eva.Tests;

/// <summary>
/// M2 regression (Phase 2 review): WidgetViewModel.SendAsync must not leave the flyout
/// stuck in "thinking" when the stream ends without a terminal frame (backend 500
/// mid-turn, restart, connection reset that closes cleanly) — the same recovery the
/// ChatPanel gets from its finally. All widget dependencies are interfaces and the
/// Send path never touches the Avalonia dispatcher, so the VM is testable headless.
/// </summary>
public sealed class WidgetViewModelTests
{
    [Fact]
    public async Task Send_StreamEndsWithoutTerminalFrame_FailsFlyoutWithGenericError()
    {
        Strings.Load("en");
        var flyout = new FakeFlyout();
        var vm = BuildViewModel(flyout, new FakeChatApi(_ => Frames(
            Frame("chat-conversation", """{"conversationId":"c1"}"""),
            Frame("chat-token", """{"text":"hello"}"""))));
        vm.PromptText = "hi";

        await vm.SendCommand.ExecuteAsync(null);

        // exactly one failure, with the localized generic error — not an infinite spinner
        Assert.Equal(Strings.Get("chat.errorGeneric"), Assert.Single(flyout.Failures));
        Assert.Equal(0, flyout.CompleteCount);
        Assert.False(vm.IsSending);
        Assert.Equal("hi", vm.PromptText); // a failed turn keeps the input for retry
    }

    [Fact]
    public async Task Send_ChatErrorFrame_FailsFlyoutOnceWithFrameMessage()
    {
        Strings.Load("en");
        var flyout = new FakeFlyout();
        var vm = BuildViewModel(flyout, new FakeChatApi(_ => Frames(
            Frame("chat-conversation", """{"conversationId":"c1"}"""),
            Frame("chat-error", """{"error":"provider exploded"}"""))));
        vm.PromptText = "hi";

        await vm.SendCommand.ExecuteAsync(null);

        Assert.Equal(["provider exploded"], flyout.Failures);
        Assert.Equal(0, flyout.CompleteCount);
        Assert.False(vm.IsSending);
    }

    [Fact]
    public async Task Send_ChatDoneFrame_CompletesAndClearsInput()
    {
        Strings.Load("en");
        var flyout = new FakeFlyout();
        var vm = BuildViewModel(flyout, new FakeChatApi(_ => Frames(
            Frame("chat-conversation", """{"conversationId":"c1"}"""),
            Frame("chat-token", """{"text":"hi"}"""),
            Frame("chat-done", """{"conversationId":"c1","messageId":"m1"}"""))));
        vm.PromptText = "hi";

        await vm.SendCommand.ExecuteAsync(null);

        Assert.Empty(flyout.Failures);
        Assert.Equal(1, flyout.CompleteCount);
        Assert.False(vm.IsSending);
        Assert.Equal("", vm.PromptText); // what you sent is what the backend got
    }

    [Fact]
    public async Task Send_StopRequest_CancelsInFlightStream()
    {
        Strings.Load("en");
        var flyout = new FakeFlyout();
        var vm = BuildViewModel(flyout, new FakeChatApi(StreamBlockedOn));
        vm.PromptText = "hi";

        // ExecuteAsync runs SendAsync up to the stream's first await, so the turn is
        // provably in flight when Stop is raised.
        var send = vm.SendCommand.ExecuteAsync(null);
        flyout.RaiseStop(); // Stop in the flyout cancels the turn's CTS
        await send;

        Assert.Equal(Strings.Get("flyout.stopped"), Assert.Single(flyout.Failures));
        Assert.Equal(0, flyout.CompleteCount);
        Assert.False(vm.IsSending);
    }

    // -- fixtures ------------------------------------------------------------------------------

    private static WidgetViewModel BuildViewModel(FakeFlyout flyout, IChatApiClient chat) =>
        new(
            new NoopWindowActions(),
            new NoopBrowserLauncher(),
            new ShellConfig { ConfigDir = Path.GetTempPath(), Port = ShellConfig.DefaultPort },
            new UnreachableStateApi(),
            chat,
            new UnreachableTemplateApi(),
            new NullClipboard(),
            flyout,
            new UnreachableVoiceApi());

    private static ChatFrame Frame(string type, string payloadJson) =>
        new(type, JsonSerializer.Deserialize<JsonElement>(payloadJson), null);

    private static async IAsyncEnumerable<ChatFrame> Frames(params ChatFrame[] frames)
    {
        foreach (var frame in frames)
            yield return frame;
    }

    /// <summary>A stream that blocks until its token fires (the Stop path).</summary>
    private static async IAsyncEnumerable<ChatFrame> StreamBlockedOn(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        yield break;
    }

    private sealed class FakeFlyout : IChatFlyout
    {
        public List<string> Failures { get; } = [];
        public int CompleteCount { get; private set; }

        public event Action? StopRequested;

        /// <summary>Simulates the flyout's Stop button.</summary>
        public void RaiseStop() => StopRequested?.Invoke();

        public void StartTurn() { }
        public void SetConversation(string conversationId) { }
        public void AppendToken(string text) { }
        public void Complete() => CompleteCount++;
        public void Fail(string message) => Failures.Add(message);
        public void Hide() { }
    }

    private sealed class FakeChatApi(
        Func<CancellationToken, IAsyncEnumerable<ChatFrame>> stream) : IChatApiClient
    {
        public ChatStreamRequestDto? LastRequest { get; private set; }

        public IAsyncEnumerable<ChatFrame> StreamChatAsync(
            ChatStreamRequestDto request, CancellationToken ct = default)
        {
            LastRequest = request;
            return stream(ct);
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
            throw new NotSupportedException("SendAsync must not poll state");

        public Task<RecordingStatusDto> SetScreenRecordingAsync(bool on, CancellationToken ct = default) =>
            throw new NotSupportedException("The chat tests never toggle screen recording");

        public Task<AudioTodoDto> ToggleAudioTodoAsync(bool enabled, CancellationToken ct = default) =>
            throw new NotSupportedException("The chat tests never toggle Audio→TODO");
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

    private sealed class UnreachableVoiceApi : IVoiceApiClient
    {
        public Task<VoiceRecordStartDto> StartRecordingAsync(CancellationToken ct = default) =>
            throw new NotSupportedException("The Talk flow must not run in chat tests");

        public Task<VoiceTranscriptDto> StopRecordingAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<VoiceStateDto> GetStateAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<VoiceSpeakResultDto> SpeakAsync(string input, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
