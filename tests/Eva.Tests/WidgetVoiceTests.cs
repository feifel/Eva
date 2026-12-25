using System.Text.Json;
using Eva.Shell;
using Eva.Shell.Services;
using Eva.Shell.ViewModels;

namespace Eva.Tests;

/// <summary>
/// Wave-4 widget voice/recording tests at the view-model level with fake API clients:
/// the ● record state machine mirrors the BACKEND truth (elapsed from GET
/// /api/recordings/state — never a local stopwatch; §5.4), the external-end recovery
/// keeps the clip, and the §10 i18n parity check (every EN key exists in DE with the
/// same format placeholders; the retired Talk/template/counter keys stay dead).
/// (Wave 4 removed the Talk button from the widget — voice input flows
/// record → attachment → actions; the old Talk/STT tests went with it.)
/// </summary>
public sealed class WidgetVoiceTests
{
    // -- §5.4 recording state mirrors the backend ------------------------------------------------

    [Fact]
    public async Task Poll_MirrorsBackendElapsed_NeverALocalStopwatch()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi { Recording = true, Elapsed = 7.5, MaxSeconds = 300 };
        var vm = Build(new FakeFlyout(), attachments: attachments);
        await vm.ToggleRecordCommand.ExecuteAsync(null);
        vm.RecordingElapsedSeconds = 0;

        await vm.PollRecordingStateOnceAsync();

        Assert.True(vm.IsRecording);
        Assert.Equal(7.5, vm.RecordingElapsedSeconds); // backend-reported, not a stopwatch
        Assert.Equal("0:07", vm.RecordLabel); // m\:ss truncates the fraction
    }

    [Fact]
    public async Task Poll_ExternalEnd_LeavesTheRecordingStateAndRecoversTheClip()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi();
        var vm = Build(new FakeFlyout(), attachments: attachments);
        await vm.ToggleRecordCommand.ExecuteAsync(null);

        attachments.Recording = false; // the cap fired server-side — the poll must SEE it
        await vm.PollRecordingStateOnceAsync();
        await Task.Delay(60); // the recovery runs fire-and-forget on the UI invoke

        Assert.False(vm.IsRecording);
        Assert.Equal(1, attachments.RecordStopCalls);
        var item = Assert.Single(vm.Attachments);
        Assert.Equal("audio", item.Item.Kind); // the clip still landed — never dropped
    }

    [Fact]
    public async Task Poll_IdleState_StillMirrorsTheBullseyeFlag()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi { Recording = false, BullseyeActive = true };
        var vm = Build(new FakeFlyout(), attachments: attachments);

        await vm.PollRecordingStateOnceAsync();

        Assert.True(vm.BullseyeActive); // ◎ stays visible without an active ● record
        Assert.False(vm.IsRecording);
        Assert.Equal(0, attachments.RecordStopCalls); // no recovery without a live record
    }

    [Fact]
    public async Task Record_StopWhilePolling_DoesNotDoubleFinalize()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi();
        var vm = Build(new FakeFlyout(), attachments: attachments);
        await vm.ToggleRecordCommand.ExecuteAsync(null);

        await vm.ToggleRecordCommand.ExecuteAsync(null); // user stops (poll may still tick)
        await vm.PollRecordingStateOnceAsync();           // a late tick must not re-stop

        Assert.Equal(1, attachments.RecordStopCalls);
        Assert.Single(vm.Attachments);
        Assert.False(vm.IsRecording);
    }

    // -- i18n parity (§10): en/de key sets and format placeholders must not drift ------------------

    [Fact]
    public void Strings_EnDe_KeepKeyAndPlaceholderParity()
    {
        var en = EmbeddedSet("en");
        var de = EmbeddedSet("de");

        Assert.NotEmpty(en);
        Assert.True(en.Count > 80, $"expected the full Wave-4 key set, got {en.Count}");
        Assert.Equal(
            en.Keys.OrderBy(k => k, StringComparer.Ordinal),
            de.Keys.OrderBy(k => k, StringComparer.Ordinal));

        foreach (var (key, enValue) in en)
        {
            // e.g. record.listening keeps {0} in both languages
            Assert.Equal(
                string.Join("|", Placeholders(enValue)),
                string.Join("|", Placeholders(de[key])),
                ignoreCase: true);
        }

        // Wave 4 (CR 2026-12-25): the Talk button, the template system and the old
        // counter tiles are REMOVED — their keys must not linger in either set.
        Assert.DoesNotContain(en.Keys, k => k.StartsWith("template.", StringComparison.Ordinal));
        Assert.DoesNotContain(de.Keys, k => k.StartsWith("template.", StringComparison.Ordinal));
        foreach (var key in new[]
        {
            // template manager (Wave 2b)
            "tooltip.templateManager",
            // old counter tiles / toggles
            "toggle.rec", "tooltip.rec", "toggle.audio", "toggle.audio.system",
            "tooltip.audioTodo", "tooltip.audioTodo.capturing", "tooltip.audioTodo.capturingSystem",
            "recording.audioTodo.on", "recording.audioTodo.off", "recording.audioTodo.failed",
            "recording.screen.on", "recording.screen.off", "recording.screen.failed",
            "tray.tooltip.listening",
            // Talk flow (Wave 4 — voice input now flows record → attachment → actions)
            "attach.talk", "voice.talk.tooltip", "voice.stop.tooltip", "voice.recording",
            "voice.transcribing", "voice.transcribed", "voice.transcribedEmpty",
            "voice.recordingEnded", "voice.idleHint", "voice.speaking", "voice.spoken",
            "voice.talk.audioBlocked",
            // old one-attachment chips (replaced by the §5.2 attachment list)
            "attach.partial", "attach.partial.attached", "attach.partial.hint",
            "attach.partial.attachedTooltip", "attach.partial.tooSmall",
            "attach.screen", "attach.screen.attached", "attach.screen.hint",
            "attach.screen.attachedTooltip", "attach.screen.expired", "attach.screen.failed",
            "attach.screen.unavailable", "attach.text", "attach.text.attached", "attach.text.hint",
            "attach.text.attachedTooltip", "attach.text.empty",
            "overlay.region.hint",
            // window controls renamed in the §5.1 redesign
            "toggle.maximized", "tooltip.minimize", "tooltip.close", "button.send",
            // audio error keys (the backend owns capture wording now)
            "audio.error.accessDenied", "audio.error.noDevice", "audio.error.deviceLost",
            "audio.error.failed",
        })
        {
            Assert.False(en.ContainsKey(key), $"EN still carries the retired key {key}");
            Assert.False(de.ContainsKey(key), $"DE still carries the retired key {key}");
        }
    }

    // -- fixtures -------------------------------------------------------------------------------

    private static WidgetViewModel Build(FakeFlyout flyout, FakeAttachmentApi attachments)
    {
        var vm = new WidgetViewModel(
            new NoopWindowActions(),
            new NoopBrowserLauncher(),
            new ShellConfig { ConfigDir = Path.GetTempPath(), Port = ShellConfig.DefaultPort },
            new UnreachableStateApi(),
            new UnusedChatApi(),
            new NullClipboard(),
            flyout,
            attachments,
            new UnusedActionsApi());
        // Headless: apply async pushes synchronously (no Avalonia dispatcher running).
        vm.UiInvoke = static action => action();
        return vm;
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

    private sealed class FakeFlyout : IChatFlyout
    {
        public List<string> Failures { get; } = [];
        public int CompleteCount { get; private set; }

        public event Action? StopRequested;

        public void RaiseStop() => StopRequested?.Invoke();

        public void StartTurn() { }
        public void SetConversation(string conversationId) { }
        public void AppendToken(string text) { }
        public void Complete() => CompleteCount++;
        public void Fail(string message) => Failures.Add(message);
        public void Hide() { }
    }

    private sealed class FakeAttachmentApi : IAttachmentApiClient
    {
        public List<AttachmentDto> Items { get; } = [];

        public int RecordStartCalls { get; private set; }
        public int RecordStopCalls { get; private set; }

        public bool Recording { get; set; }
        public double Elapsed { get; set; }
        public int MaxSeconds { get; set; } = 120;
        public bool BullseyeActive { get; set; }

        public Task<IReadOnlyList<AttachmentDto>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AttachmentDto>>(Items.ToArray());

        public Task RemoveAsync(string attachmentId, CancellationToken ct = default) => Task.CompletedTask;

        public Task<AttachmentDto> AddTextAsync(string text, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<AttachmentDto> TakeScreenshotAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<RecordingsStateDto> GetRecordingStateAsync(CancellationToken ct = default) =>
            Task.FromResult(new RecordingsStateDto(Recording, Elapsed, MaxSeconds, BullseyeActive));

        public Task<RecordingsStateDto> StartRecordingAsync(CancellationToken ct = default)
        {
            RecordStartCalls++;
            Recording = true;
            return Task.FromResult(new RecordingsStateDto(true, 0, MaxSeconds, BullseyeActive));
        }

        public Task<AttachmentDto> StopRecordingAsync(CancellationToken ct = default)
        {
            RecordStopCalls++;
            Recording = false;
            var item = new AttachmentDto($"r{RecordStopCalls}", "audio", DateTimeOffset.UnixEpoch,
                8192, "record");
            Items.Add(item);
            return Task.FromResult(item);
        }

        public Task StartBullseyeAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task StopBullseyeAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<IReadOnlyList<BullseyeCacheItemDto>> GetBullseyeCacheAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<BullseyeCacheItemDto>>([]);

        public Task<AttachmentDto> PickFromBullseyeAsync(string cacheItemId, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    /// <summary>Chat client that must never run in the recording-only paths.</summary>
    private sealed class UnusedChatApi : IChatApiClient
    {
        public IAsyncEnumerable<ChatFrame> StreamChatAsync(
            ChatStreamRequestDto request, CancellationToken ct = default)
        {
            throw new InvalidOperationException("the chat stream must not run here");
        }
    }

    /// <summary>Actions client that must never run in the recording-only paths.</summary>
    private sealed class UnusedActionsApi : IWidgetActionsApiClient
    {
        public Task<IReadOnlyDictionary<string, int>> GetRequestCountsAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<LlmStatusDto> GetLlmStatusAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<RefineResponseDto> RefineAsync(
            string text, IReadOnlyList<string>? attachmentIds, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task CreateTodoAsync(
            string title, string? body, IReadOnlyList<string>? attachmentIds, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task CreateWorklogAsync(string text, string? jiraTicket, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task SpeakAsync(string input, string language, CancellationToken ct = default) =>
            throw new NotSupportedException();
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
            throw new NotSupportedException("the recording tests do not poll /api/state");
    }

    private sealed class NullClipboard : IClipboardService
    {
        public Task<string?> GetTextAsync() => Task.FromResult<string?>(null);
    }
}