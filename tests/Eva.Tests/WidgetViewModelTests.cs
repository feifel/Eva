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

    // -- Phase 10E-d: counter-tile deep links (SPECS §5.6 + §16 pipeline-backlog row) --------

    [Fact]
    public void Apply_CounterTiles_PipelineTilesDeepLinkRequestsTab_OtherTilesKeepProjectDeepLink()
    {
        Strings.Load("en");
        var browser = new RecordingBrowserLauncher();
        var vm = BuildViewModel(new FakeFlyout(), new FakeChatApi(_ => Frames()), browser: browser);

        vm.Apply(new StateSnapshotDto(
            "test", DateTimeOffset.UnixEpoch,
            [
                new CounterDto("mail", "Mail", 3, false, DateTimeOffset.UnixEpoch),
                new CounterDto("teams", "Teams", 1, false, DateTimeOffset.UnixEpoch),
                new CounterDto("jira_new", "JIRA new", 0, false, DateTimeOffset.UnixEpoch),
            ],
            [],
            new RecordingStatusDto(false, false)));

        var root = $"http://127.0.0.1:{ShellConfig.DefaultPort}/";
        foreach (var tile in vm.Counters)
            tile.OpenCommand!.Execute(null);

        Assert.Equal(3, vm.Counters.Count);
        Assert.Equal(root + "?taskType=Mails", browser.Urls[0]);   // mail  → Requests tab
        Assert.Equal(root + "?taskType=Teams", browser.Urls[1]);   // teams → Requests tab
        Assert.Equal(root + "?project=jira_new", browser.Urls[2]); // non-pipeline → TODO list
    }

    // -- fixtures ------------------------------------------------------------------------------

    private static WidgetViewModel BuildViewModel(
        FakeFlyout flyout, IChatApiClient chat, IWindowActions? window = null, ICaptureApiClient? capture = null,
        IRegionSelector? regions = null, IBrowserLauncher? browser = null) =>
        new(
            window ?? new NoopWindowActions(),
            browser ?? new NoopBrowserLauncher(),
            new ShellConfig { ConfigDir = Path.GetTempPath(), Port = ShellConfig.DefaultPort },
            new UnreachableStateApi(),
            chat,
            new UnreachableTemplateApi(),
            new NullClipboard(),
            flyout,
            new UnreachableVoiceApi(),
            capture, regions);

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

    [Fact]
    public async Task ScreenAttachment_CapturesWithSelfExclusion_RidesOnOneTurn()
    {
        var log = new List<string>();
        var chat = new FakeChatApi(_ => Frames(Frame("chat-done", "{}")));
        Strings.Load("en");
        var vm = BuildViewModel(new FakeFlyout(), chat, new ExcludingWindowActions(log), new FakeCaptureApi(log));

        await vm.AttachScreenCommand.ExecuteAsync(null);
        Assert.Equal(["exclude", "capture", "restore"], log);
        Assert.True(vm.HasScreenAttachment);

        vm.PromptText = "what is this?";
        await vm.SendCommand.ExecuteAsync(null);

        var attachment = Assert.Single(chat.LastRequest!.Attachments!);
        Assert.Equal(("image", "shot-1"), (attachment.Kind, attachment.AttachmentId));
        Assert.False(vm.HasScreenAttachment);
    }

    [Fact]
    public async Task ScreenAttachment_SecondClickDiscards()
    {
        var log = new List<string>();
        var vm = BuildViewModel(new FakeFlyout(), new FakeChatApi(_ => Frames()), capture: new FakeCaptureApi(log));

        await vm.AttachScreenCommand.ExecuteAsync(null);
        await vm.AttachScreenCommand.ExecuteAsync(null);

        Assert.Equal(["capture", "discard shot-1"], log);
        Assert.False(vm.HasScreenAttachment);
    }

    [Fact]
    public async Task ScreenAttachment_TakenDuringAStreamingTurn_Survives()
    {
        Strings.Load("en");
        var release = new TaskCompletionSource();
        async IAsyncEnumerable<ChatFrame> Slow()
        {
            yield return Frame("chat-conversation", """{"conversationId":"c1"}""");
            await release.Task;
            yield return Frame("chat-done", "{}");
        }

        var vm = BuildViewModel(new FakeFlyout(), new FakeChatApi(_ => Slow()), capture: new FakeCaptureApi([]));
        await vm.AttachScreenCommand.ExecuteAsync(null);
        vm.PromptText = "hi";
        var send = vm.SendCommand.ExecuteAsync(null);
        Assert.False(vm.HasScreenAttachment); // the sent shot is consumed

        await vm.AttachScreenCommand.ExecuteAsync(null);
        release.SetResult();
        await send;

        Assert.Equal("shot-2", vm.PendingScreenshotId);
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.Gone, false)]
    [InlineData(System.Net.HttpStatusCode.InternalServerError, true)] // never consumed → kept
    public async Task ScreenAttachment_FailedSend_ResetsOnlyWhenExpired(System.Net.HttpStatusCode status, bool kept)
    {
        Strings.Load("en");
        var flyout = new FakeFlyout();
        var vm = BuildViewModel(flyout, new FakeChatApi(_ => throw new HttpRequestException("server text", null, status)),
            capture: new FakeCaptureApi([]));
        await vm.AttachScreenCommand.ExecuteAsync(null);
        vm.PromptText = "hi";

        await vm.SendCommand.ExecuteAsync(null);

        Assert.Equal(kept, vm.HasScreenAttachment);
        Assert.Equal(kept ? "server text" : Strings.Get("attach.screen.expired"), Assert.Single(flyout.Failures));
    }

    [Fact]
    public async Task Send_IsBlockedWhileACaptureIsRunning()
    {
        Strings.Load("en");
        var gate = new TaskCompletionSource();
        var chat = new FakeChatApi(_ => Frames(Frame("chat-done", "{}")));
        var vm = BuildViewModel(new FakeFlyout(), chat, capture: new FakeCaptureApi([], gate.Task));
        vm.PromptText = "hi";

        var capture = vm.AttachScreenCommand.ExecuteAsync(null);
        Assert.True(vm.IsBusy);
        await vm.SendCommand.ExecuteAsync(null);
        Assert.Null(chat.LastRequest);

        gate.SetResult();
        await capture;
        Assert.False(vm.IsBusy);
    }

    private sealed class FakeRegions(Func<Task<PixelRegion?>> select) : IRegionSelector
    {
        public Task<PixelRegion?> SelectAsync() => select();
    }

    [Fact]
    public async Task Partial_CapturesTheSelection_BlocksSend_RidesOnOneTurn()
    {
        Strings.Load("en");
        var log = new List<string>();
        var selection = new TaskCompletionSource<PixelRegion?>();
        var chat = new FakeChatApi(_ => Frames(Frame("chat-done", "{}")));
        var vm = BuildViewModel(new FakeFlyout(), chat, new ExcludingWindowActions(log),
            new FakeCaptureApi(log), new FakeRegions(() => selection.Task));
        vm.PromptText = "hi";

        var attach = vm.AttachPartialCommand.ExecuteAsync(null);
        await vm.SendCommand.ExecuteAsync(null);
        Assert.Null(chat.LastRequest);
        selection.SetResult(new PixelRegion(-1920, 10, 300, 200));
        await attach;

        Assert.Equal(["exclude", "region -1920,10 300x200", "restore"], log);
        Assert.True(vm.HasPartialAttachment);
        Assert.False(vm.HasScreenAttachment);

        await vm.SendCommand.ExecuteAsync(null);
        Assert.Equal("shot-1", Assert.Single(chat.LastRequest!.Attachments!).AttachmentId);
        Assert.False(vm.HasPartialAttachment);
    }

    [Theory]
    [InlineData(true, null, false)]  // Esc / right-click
    [InlineData(true, 3, true)]      // tiny → hint
    [InlineData(false, 100, true)]   // platform cannot capture → no overlay, hint
    public async Task Partial_CancelTinyOrUnavailable_CapturesNothing(bool available, int? size, bool hint)
    {
        Strings.Load("en");
        var log = new List<string>();
        var selected = false;
        var vm = BuildViewModel(new FakeFlyout(), new FakeChatApi(_ => Frames()),
            capture: new FakeCaptureApi(log) { Available = available },
            regions: new FakeRegions(() =>
            {
                selected = true;
                return Task.FromResult(size is { } n ? new PixelRegion(0, 0, n, n) : null);
            }));

        await vm.AttachPartialCommand.ExecuteAsync(null);

        Assert.Empty(log);
        Assert.Equal(available, selected);
        Assert.Equal(hint, vm.HasVoiceHint);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Partial_ReplacesAScreenShot_AndTheSecondClickDiscards()
    {
        var log = new List<string>();
        var vm = BuildViewModel(new FakeFlyout(), new FakeChatApi(_ => Frames()), capture: new FakeCaptureApi(log),
            regions: new FakeRegions(() => Task.FromResult<PixelRegion?>(new PixelRegion(0, 0, 50, 50))));

        await vm.AttachScreenCommand.ExecuteAsync(null);
        await vm.AttachPartialCommand.ExecuteAsync(null);
        await vm.AttachPartialCommand.ExecuteAsync(null);

        Assert.Equal(["capture", "region 0,0 50x50", "discard shot-1", "discard shot-2"], log);
        Assert.Null(vm.PendingScreenshotId);
    }

    [Fact]
    public async Task Partial_SelectorThrows_ShowsFailure_AndKeepsThePendingShot()
    {
        Strings.Load("en");
        var log = new List<string>();
        var vm = BuildViewModel(new FakeFlyout(), new FakeChatApi(_ => Frames()), capture: new FakeCaptureApi(log),
            regions: new FakeRegions(() => throw new InvalidOperationException("no overlay")));
        await vm.AttachScreenCommand.ExecuteAsync(null);

        await vm.AttachPartialCommand.ExecuteAsync(null);

        Assert.Equal(Strings.Get("attach.screen.failed"), vm.VoiceHintText);
        Assert.Equal("shot-1", vm.PendingScreenshotId);
        Assert.False(vm.IsBusy);
        Assert.Equal(["capture"], log);
    }

    private sealed class FakeCaptureApi(List<string> log, Task? gate = null) : ICaptureApiClient
    {
        private int _shots;

        public bool Available { get; init; } = true;

        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(Available);

        public Task<ScreenCaptureDto?> CaptureRegionAsync(
            int x, int y, int width, int height, CancellationToken ct = default)
        {
            log.Add($"region {x},{y} {width}x{height}");
            return Task.FromResult<ScreenCaptureDto?>(new ScreenCaptureDto($"shot-{++_shots}", width, height, 100));
        }

        public async Task<ScreenCaptureDto?> CaptureScreenAsync(CancellationToken ct = default)
        {
            log.Add("capture");
            if (gate is not null)
                await gate;
            return new ScreenCaptureDto($"shot-{++_shots}", 10, 10, 100);
        }

        public Task DiscardAsync(string attachmentId, CancellationToken ct = default)
        {
            log.Add("discard " + attachmentId);
            return Task.CompletedTask;
        }
    }

    private sealed class ExcludingWindowActions(List<string> log) : IWindowActions, IDisposable
    {
        public void Minimize() { }
        public void HideToTray() { }

        public void ShowFromTray() { }

        public Task<IDisposable> ExcludeFromCaptureAsync()
        {
            log.Add("exclude");
            return Task.FromResult<IDisposable>(this);
        }

        public void Dispose() => log.Add("restore");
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

    /// <summary>Records every opened URL (Phase 10E-d counter-tile deep-link test).</summary>
    private sealed class RecordingBrowserLauncher : IBrowserLauncher
    {
        public List<string> Urls { get; } = [];

        public void Open(string url) => Urls.Add(url);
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
