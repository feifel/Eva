using System.Text.Json;
using Eva.Shell;
using Eva.Shell.Services;
using Eva.Shell.ViewModels;

namespace Eva.Tests;

/// <summary>
/// Wave-4 widget view-model tests (§5.1 redesign): the flyout-recovery contract (a stream
/// ending without a terminal frame must fail the flyout, never spin), the icon row
/// (§5.6 counts → green dots → deep links), the ● record → attachment flow, the 📎 popup
/// remove, the ▾ action payloads (todo/worklog/refine/speak), the + menu and the quick-chat
/// attachmentIds ride-along. All dependencies are interfaces and the Send path never
/// touches the Avalonia dispatcher — the VM is testable headless (UiInvoke swapped for a
/// synchronous executor). Thin-client discipline: the VM triggers API calls and displays
/// backend results; it owns no business logic.
/// </summary>
public sealed class WidgetViewModelTests
{
    // -- flyout recovery (kept contract from Phase 2 M2) -------------------------------------

    [Fact]
    public async Task Send_StreamEndsWithoutTerminalFrame_FailsFlyoutWithGenericError()
    {
        Strings.Load("en");
        var flyout = new FakeFlyout();
        var vm = Build(flyout, chat: FakeChat.Api(_ => Frames(
            Frame("chat-conversation", """{"conversationId":"c1"}"""),
            Frame("chat-token", """{"text":"hello"}"""))));
        vm.PromptText = "hi";

        await vm.QuickSendCommand.ExecuteAsync(null);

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
        var vm = Build(flyout, chat: FakeChat.Api(_ => Frames(
            Frame("chat-conversation", """{"conversationId":"c1"}"""),
            Frame("chat-error", """{"error":"provider exploded"}"""))));
        vm.PromptText = "hi";

        await vm.QuickSendCommand.ExecuteAsync(null);

        Assert.Equal(["provider exploded"], flyout.Failures);
        Assert.Equal(0, flyout.CompleteCount);
        Assert.False(vm.IsSending);
    }

    [Fact]
    public async Task Send_ChatDoneFrame_CompletesAndClearsInput()
    {
        Strings.Load("en");
        var flyout = new FakeFlyout();
        var vm = Build(flyout, chat: FakeChat.Api(_ => Frames(
            Frame("chat-conversation", """{"conversationId":"c1"}"""),
            Frame("chat-token", """{"text":"hi"}"""),
            Frame("chat-done", """{"conversationId":"c1","messageId":"m1"}"""))));
        vm.PromptText = "hi";

        await vm.QuickSendCommand.ExecuteAsync(null);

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
        var vm = Build(flyout, chat: FakeChat.Api(StreamBlockedOn));
        vm.PromptText = "hi";

        // ExecuteAsync runs SendAsync up to the stream's first await, so the turn is
        // provably in flight when Stop is raised.
        var send = vm.QuickSendCommand.ExecuteAsync(null);
        flyout.RaiseStop(); // Stop in the flyout cancels the turn's CTS
        await send;

        Assert.Equal(Strings.Get("flyout.stopped"), Assert.Single(flyout.Failures));
        Assert.Equal(0, flyout.CompleteCount);
        Assert.False(vm.IsSending);
    }

    // -- §5.2 attachmentIds ride-along (drop-on-attempt sync) ----------------------------------

    [Fact]
    public async Task Send_CarriesAttachmentIds_AndRefreshesTheListAfterwards()
    {
        Strings.Load("en");
        var flyout = new FakeFlyout();
        var attachments = new FakeAttachmentApi();
        attachments.Items.Add(new AttachmentDto("a1", "image", DateTimeOffset.UnixEpoch, 4096, "screenshot"));
        var chat = FakeChat.Api(_ => Frames(Frame("chat-done", "{}")));
        // drop-on-attempt: the backend consumes the accepted ids once the turn starts
        chat.OnStreamStart = () => attachments.Items.Clear();
        var vm = Build(flyout, chat: chat, attachments: attachments);

        await vm.RefreshAttachmentsAsync();
        Assert.Single(vm.Attachments);
        vm.PromptText = "what is this?";
        await vm.QuickSendCommand.ExecuteAsync(null);

        Assert.Equal(["a1"], chat.LastRequest!.AttachmentIds);
        // the list syncs with the server truth (which consumed the ids)
        Assert.Empty(vm.Attachments);
        Assert.Equal("", vm.PromptText);
    }

    // -- §5.6 icon row: counts → green dots → deep links -----------------------------------------

    [Fact]
    public void Counts_IconsGreenDotsStableOrderAndDeepLinks()
    {
        Strings.Load("en");
        var browser = new RecordingBrowserLauncher();
        var vm = Build(new FakeFlyout(), browser: browser);

        vm.ApplyCounts(new Dictionary<string, int>
        {
            ["Teams"] = 2,
            ["Mails"] = 1,
            ["GitLab"] = 0,
            ["CustomType"] = 3,
        });

        // known types keep the documented order; unknown keys append alphabetically
        Assert.Equal(
            ["Mails", "Teams", "GitLab", "CustomType"],
            vm.RequestIcons.Select(i => i.TaskType).ToList());

        Assert.True(vm.RequestIcons[0].HasBacklog);  // Mails 1 → green dot
        Assert.True(vm.RequestIcons[1].HasBacklog);  // Teams 2 → green dot
        Assert.False(vm.RequestIcons[2].HasBacklog); // GitLab 0 → no dot
        Assert.True(vm.RequestIcons[3].HasBacklog);  // unknown key with backlog → dot

        var root = $"http://127.0.0.1:{ShellConfig.DefaultPort}/";
        foreach (var icon in vm.RequestIcons)
            icon.OpenCommand!.Execute(null);

        Assert.Equal(root + "?taskType=Mails", browser.Urls[0]);
        Assert.Equal(root + "?taskType=Teams", browser.Urls[1]);
        Assert.Equal(root + "?taskType=GitLab", browser.Urls[2]);
        Assert.Equal(root + "?taskType=CustomType", browser.Urls[3]);
    }

    [Fact]
    public void Glyphs_NoBareQuestionMark_MappedTypesAndNeutralFallback()
    {
        // Wave-10 fix round (ui-review SHOULD-3): physically-present request folders
        // without a glyph rendered a bare "?" + backlog dot — an error state on a
        // first-class surface. The map must cover the shipped folders, and ANY unmapped
        // type must get the neutral ◇ fallback (tooltip keeps the label), never "?".
        Strings.Load("en");
        var vm = Build(new FakeFlyout());

        vm.ApplyCounts(new Dictionary<string, int>
        {
            ["Mails"] = 1,
            ["General"] = 2,        // manual intake (§6.10) — was a bare "?"
            ["MyJiraView"] = 0,     // Jira saved view — was a bare "?"
            ["MyInvolveView"] = 1,  // Jira "involved in" view — was a bare "?"
            ["SomeUnknownType"] = 3, // not in the map → neutral fallback
        });

        var mappedGlyphs = WidgetViewModel.TaskTypeGlyphs.Values.ToHashSet();
        mappedGlyphs.Add(WidgetViewModel.UnmappedTaskTypeGlyph);

        foreach (var icon in vm.RequestIcons)
        {
            Assert.NotEqual("?", icon.Glyph); // NEVER a bare question mark
            Assert.Contains(icon.Glyph, mappedGlyphs);
        }

        // The shipped folders must render their REAL glyph, not the fallback.
        Assert.Equal("🗂", vm.RequestIcons.First(i => i.TaskType == "General").Glyph);
        Assert.Equal("🔍", vm.RequestIcons.First(i => i.TaskType == "MyJiraView").Glyph);
        Assert.Equal("🔍", vm.RequestIcons.First(i => i.TaskType == "MyInvolveView").Glyph);
        Assert.Equal(WidgetViewModel.UnmappedTaskTypeGlyph,
            vm.RequestIcons.First(i => i.TaskType == "SomeUnknownType").Glyph);

        // No mapped glyph may itself be the bare "?" (pins the dictionary, not just
        // the rendering path).
        Assert.DoesNotContain("?", WidgetViewModel.TaskTypeGlyphs.Values);
    }

    [Fact]
    public void Counts_VanishedType_RemovesItsIcon_AndReapplyUpdatesInPlace()
    {
        Strings.Load("en");
        var vm = Build(new FakeFlyout());

        vm.ApplyCounts(new Dictionary<string, int> { ["Mails"] = 1, ["Teams"] = 0 });
        vm.ApplyCounts(new Dictionary<string, int> { ["Mails"] = 0 });

        var icon = Assert.Single(vm.RequestIcons);
        Assert.Equal("Mails", icon.TaskType);
        Assert.False(icon.HasBacklog); // same icon instance, updated in place
    }

    // -- §5.4 ● record → attachment ---------------------------------------------------------------

    [Fact]
    public async Task Record_Start_ArmsRecordingStateWithBackendCap()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi { MaxSeconds = 300 };
        var vm = Build(new FakeFlyout(), attachments: attachments);

        await vm.ToggleRecordCommand.ExecuteAsync(null);

        Assert.True(vm.IsRecording);
        Assert.Equal(1, attachments.RecordStartCalls);
        Assert.Equal(300, vm.RecordingMaxSeconds);
        // Wave-10 fix round (SHOULD-2): the glyph swaps to the backend-reported elapsed
        // while recording — the hint must name what the user actually sees/clicks.
        Assert.Equal(string.Format("Recording… (max {0} s) — click the timer to stop", 300), vm.HintText);
        Assert.Equal("0:00", vm.RecordLabel);
    }

    [Fact]
    public async Task Record_Stop_LandsTheClipInTheAttachmentList()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi();
        var vm = Build(new FakeFlyout(), attachments: attachments);

        await vm.ToggleRecordCommand.ExecuteAsync(null);
        await vm.ToggleRecordCommand.ExecuteAsync(null); // second click stops

        Assert.Equal(1, attachments.RecordStopCalls);
        Assert.False(vm.IsRecording);
        var item = Assert.Single(vm.Attachments);
        Assert.Equal("audio", item.Item.Kind);
        Assert.Equal("record", item.Item.Source);
        Assert.Equal(Strings.Get("record.stopped"), vm.HintText);
    }

    [Fact]
    public async Task Record_Conflict409_SurfacedHonestAndStateUnchanged()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi
        {
            RecordStartError = new ApiException(409, "the microphone is owned by another session"),
        };
        var vm = Build(new FakeFlyout(), attachments: attachments);

        await vm.ToggleRecordCommand.ExecuteAsync(null);

        Assert.False(vm.IsRecording);
        Assert.Equal("the microphone is owned by another session", vm.HintText);
    }

    [Fact]
    public async Task Record_Poll_ExternalEnd_RecoversTheClip()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi();
        var vm = Build(new FakeFlyout(), attachments: attachments);
        await vm.ToggleRecordCommand.ExecuteAsync(null);
        attachments.Recording = false; // the cap fired server-side

        await vm.PollRecordingStateOnceAsync();
        await Task.Delay(60); // the recovery runs fire-and-forget on the UI invoke

        Assert.False(vm.IsRecording);
        Assert.Equal(1, attachments.RecordStopCalls);
        Assert.Single(vm.Attachments); // the clip still landed — never dropped
    }

    [Fact]
    public async Task Record_StopFailure_RestoresTheHonestRecordingState()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi
        {
            RecordStopError = new ApiException(500, "backend unreachable"),
        };
        var vm = Build(new FakeFlyout(), attachments: attachments);
        await vm.ToggleRecordCommand.ExecuteAsync(null); // start
        Assert.True(vm.IsRecording);

        await vm.ToggleRecordCommand.ExecuteAsync(null); // stop fails

        // Review MAJOR-1: the stop POST failed but the backend may still be recording —
        // the UI must NOT claim idle (otherwise the mic stays hot with no way to stop).
        Assert.Equal(1, attachments.RecordStopCalls);
        Assert.True(vm.IsRecording);
        Assert.Equal("backend unreachable", vm.HintText);
    }

    [Fact]
    public void Apply_LiveRecordingSnapshot_ReArmsTheIndicator()
    {
        Strings.Load("en");
        var vm = Build(new FakeFlyout());

        // The 5 s state poll knows the truth even when the local stop POST failed
        // (review MAJOR-1): a live recording re-arms the indicator + the elapsed poll.
        vm.Apply(new StateSnapshotDto("1", DateTimeOffset.UnixEpoch, [],
            Recordings: new RecordingsStateDto(true, 12, 600, false)));

        Assert.True(vm.IsRecording);
        Assert.Equal(12d, vm.RecordingElapsedSeconds);
        Assert.Equal(600, vm.RecordingMaxSeconds);

        // A dead snapshot must never re-arm.
        var vm2 = Build(new FakeFlyout());
        vm2.Apply(new StateSnapshotDto("1", DateTimeOffset.UnixEpoch, [],
            Recordings: new RecordingsStateDto(false, 0, 600, false)));
        Assert.False(vm2.IsRecording);
    }

    // -- phantom-recording loop (QA-found MAJOR): the 409 catch kills the storm -------

    [Fact]
    public async Task Record_PhantomAdoption_Stop409_StaysIdle_AndTheLoopStaysDead()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi
        {
            RecordStopError = new ApiException(409, "no recording is in progress"),
        };
        var vm = Build(new FakeFlyout(), attachments: attachments);

        // Stale 5 s snapshot — a recording was started+stopped elsewhere mid-flight:
        // the adoption re-arms (the review MAJOR-1 recovery path, kept).
        vm.Apply(new StateSnapshotDto("1", DateTimeOffset.UnixEpoch, [],
            Recordings: new RecordingsStateDto(true, 12, 600, false)));
        Assert.True(vm.IsRecording);

        // The 1.5 s poll reports Recording=false (the truth) → the shared stop path
        // fires; the backend DEFINITIVELY says no recording exists.
        attachments.Recording = false;
        await vm.PollRecordingStateOnceAsync();
        await Task.Delay(60); // the recovery runs fire-and-forget on the UI invoke

        Assert.False(vm.IsRecording);                  // idle — NO phantom re-arm
        Assert.Equal(1, attachments.RecordStopCalls);  // exactly one stop attempt
        Assert.Equal(Strings.Get("record.ended"), vm.HintText); // localized, not the EN 409 body

        // The loop is dead: a second tick must not re-arm or re-stop. (Previously this
        // was an infinite adopt → poll-false → stop-409 → re-arm storm every 1.5 s,
        // ~160 GET+stop pairs in 4 min, with ● + 🎤 blocked by the conflict guard.)
        await vm.PollRecordingStateOnceAsync();
        await Task.Delay(60);

        Assert.False(vm.IsRecording);
        Assert.Equal(1, attachments.RecordStopCalls);
        Assert.Equal(Strings.Get("record.ended"), vm.HintText);
    }

    [Fact]
    public async Task Record_StopAmbiguousFailure_StillReArms_ReviewMajor1Contract()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi
        {
            RecordStopError = new ApiException(503, "device busy"),
        };
        var vm = Build(new FakeFlyout(), attachments: attachments);

        // The SAME phantom scenario but with an AMBIGUOUS failure (5xx / network shape):
        // the backend MAY still be recording — the honest UI state must come back so
        // the user can retry the stop (review MAJOR-1 preserved; only the definitive
        // 409 stays idle).
        vm.Apply(new StateSnapshotDto("1", DateTimeOffset.UnixEpoch, [],
            Recordings: new RecordingsStateDto(true, 12, 600, false)));
        attachments.Recording = false;
        await vm.PollRecordingStateOnceAsync();
        await Task.Delay(60);

        Assert.True(vm.IsRecording);
        Assert.Equal(1, attachments.RecordStopCalls);
        Assert.Equal("device busy", vm.HintText);
    }

    [Fact]
    public async Task Record_UserClickStop_Stop409_StaysIdle()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi
        {
            RecordStopError = new ApiException(409, "no recording is in progress"),
        };
        var vm = Build(new FakeFlyout(), attachments: attachments);
        await vm.ToggleRecordCommand.ExecuteAsync(null); // start
        Assert.True(vm.IsRecording);

        await vm.ToggleRecordCommand.ExecuteAsync(null); // user-click stop → 409

        // The user-click entry shares the stop path with the poll entry — the
        // definitive 409 stays idle there too (no phantom re-arm on the MOST
        // common stop entry; review MINOR 1 — cheap insurance against a future
        // refactor splitting the two paths).
        Assert.False(vm.IsRecording);
        Assert.Equal(1, attachments.RecordStopCalls);
        Assert.Equal(Strings.Get("record.ended"), vm.HintText);
    }

    // -- 📷 screenshot -----------------------------------------------------------------------------

    [Fact]
    public async Task Screenshot_501_HonestHint()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi { ScreenshotError = new ApiException(501, "no capture implementation") };
        var vm = Build(new FakeFlyout(), attachments: attachments);

        await vm.TakeScreenshotCommand.ExecuteAsync(null);

        Assert.Equal(Strings.Get("screenshot.unavailable"), vm.HintText);
        Assert.Empty(vm.Attachments);
        Assert.False(vm.IsCapturing);
    }

    [Fact]
    public async Task Screenshot_503_BackendMessageSurfaced()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi { ScreenshotError = new ApiException(503, "screen capture failed") };
        var vm = Build(new FakeFlyout(), attachments: attachments);

        await vm.TakeScreenshotCommand.ExecuteAsync(null);

        Assert.Equal("screen capture failed", vm.HintText);
    }

    // -- ✂ Partial screenshot (§5.2: region overlay → POST /api/capture/screenshot-region) ----------
    //
    // The hide-until-capture-done contract: the selector hides every Eva window; on cancel
    // it restores them before returning null; on selection the VM restores them in its
    // finally — only AFTER the backend capture returned (the X11 root grab cannot exclude
    // windows, so a re-shown widget could land inside the captured region).

    [Fact]
    public async Task PartialScreenshot_Selection_PostsTheRegionAttachesAndRestores()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi();
        var regions = new FakeRegionSelector { NextRegion = new PixelRegion(100, 50, 320, 240) };
        var vm = Build(new FakeFlyout(), attachments: attachments, regions: regions);

        await vm.TakePartialScreenshotCommand.ExecuteAsync(null);

        var call = Assert.Single(attachments.PartialCalls);
        Assert.Equal((100, 50, 320, 240), call); // physical pixels, verbatim from the overlay
        var item = Assert.Single(vm.Attachments);
        Assert.Equal("image", item.Item.Kind);
        Assert.Equal("screenshot", item.Item.Source);
        Assert.Equal(Strings.Get("add.partial.attached"), vm.HintText);
        Assert.Equal(1, regions.RestoreCount); // the windows are back after the capture
        Assert.False(vm.IsCapturing);
    }

    [Fact]
    public async Task PartialScreenshot_Cancel_NoCaptureAndWindowsRestored()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi();
        var regions = new FakeRegionSelector(); // no scripted region → Esc/right-click cancel
        var vm = Build(new FakeFlyout(), attachments: attachments, regions: regions);

        await vm.TakePartialScreenshotCommand.ExecuteAsync(null);

        Assert.Empty(attachments.PartialCalls); // cancel never captures
        Assert.Empty(vm.Attachments);
        Assert.Equal(1, regions.RestoreCount);
        Assert.False(vm.IsCapturing);
    }

    [Fact]
    public async Task PartialScreenshot_TooSmall_NoCaptureHonestHintAndRestored()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi();
        var regions = new FakeRegionSelector { NextRegion = new PixelRegion(10, 10, 4, 4) };
        var vm = Build(new FakeFlyout(), attachments: attachments, regions: regions);

        await vm.TakePartialScreenshotCommand.ExecuteAsync(null);

        Assert.Empty(attachments.PartialCalls); // an accidental click never reaches the API
        Assert.Equal(Strings.Get("add.partial.tooSmall"), vm.HintText);
        Assert.Equal(1, regions.RestoreCount);
        Assert.False(vm.IsCapturing);
    }

    [Fact]
    public async Task PartialScreenshot_501_ReusesTheUnavailableHintAndRestores()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi { PartialError = new ApiException(501, "no capture implementation") };
        var regions = new FakeRegionSelector { NextRegion = new PixelRegion(0, 0, 100, 100) };
        var vm = Build(new FakeFlyout(), attachments: attachments, regions: regions);

        await vm.TakePartialScreenshotCommand.ExecuteAsync(null);

        Assert.Single(attachments.PartialCalls);
        Assert.Equal(Strings.Get("screenshot.unavailable"), vm.HintText);
        Assert.Equal(1, regions.RestoreCount);
        Assert.False(vm.IsCapturing);
    }

    [Fact]
    public async Task PartialScreenshot_CaptureFails_BackendMessageSurfacedAndRestored()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi { PartialError = new ApiException(503, "screen capture failed") };
        var regions = new FakeRegionSelector { NextRegion = new PixelRegion(0, 0, 100, 100) };
        var vm = Build(new FakeFlyout(), attachments: attachments, regions: regions);

        await vm.TakePartialScreenshotCommand.ExecuteAsync(null);

        Assert.Equal("screen capture failed", vm.HintText); // the 503 body, not a generic message
        Assert.Equal(1, regions.RestoreCount);
        Assert.False(vm.IsCapturing);
    }

    [Fact]
    public async Task PartialScreenshot_ReEntrancy_SecondInvocationIsANoOp()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi();
        var regions = new FakeRegionSelector
        {
            NextRegion = new PixelRegion(0, 0, 64, 64),
            Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var vm = Build(new FakeFlyout(), attachments: attachments, regions: regions);

        var first = vm.TakePartialScreenshotCommand.ExecuteAsync(null);
        // The first invocation sits inside the overlay (gated) — a second click while it
        // is live must be a no-op (the toolkit's AllowConcurrentExecutions=false only
        // greys the UI out; the IsCapturing guard is the real gate).
        await vm.TakePartialScreenshotCommand.ExecuteAsync(null);

        Assert.Equal(1, regions.CallCount);
        Assert.Empty(attachments.PartialCalls);

        regions.Gate!.SetResult();
        await first;

        Assert.Single(attachments.PartialCalls);
        Assert.Equal(1, regions.RestoreCount);
        Assert.False(vm.IsCapturing);
    }

    [Fact]
    public async Task PartialScreenshot_WindowsStayHiddenUntilTheCaptureReturns()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi
        {
            PartialGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var regions = new FakeRegionSelector { NextRegion = new PixelRegion(0, 0, 64, 64) };
        var vm = Build(new FakeFlyout(), attachments: attachments, regions: regions);

        var running = vm.TakePartialScreenshotCommand.ExecuteAsync(null);

        // The command runs up to the gated POST (both fakes complete their pre-POST
        // awaits inline — xUnit has no SynchronizationContext): the call is on file,
        // the windows MUST still be hidden. Restoring before the backend capture
        // returns is the exact X11 defect the hide-until-capture-done contract exists
        // to prevent (a re-shown widget could land inside the captured region).
        for (var i = 0; i < 100 && attachments.PartialCalls.Count == 0; i++)
            await Task.Delay(10);
        Assert.Single(attachments.PartialCalls);
        Assert.Equal(0, regions.RestoreCount);

        attachments.PartialGate!.SetResult();
        await running;

        Assert.Equal(1, regions.RestoreCount); // restore only after the POST returned
        Assert.False(vm.IsCapturing);
    }

    [Fact]
    public async Task PartialScreenshot_Live_FullScreenshotIsGuardedToNoOp()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi
        {
            PartialGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var regions = new FakeRegionSelector { NextRegion = new PixelRegion(0, 0, 64, 64) };
        var vm = Build(new FakeFlyout(), attachments: attachments, regions: regions);

        var running = vm.TakePartialScreenshotCommand.ExecuteAsync(null);
        for (var i = 0; i < 100 && attachments.PartialCalls.Count == 0; i++)
            await Task.Delay(10);

        // 📷 while the ✂ selection/capture is live — the IsCapturing guard makes it a
        // no-op: no API call, because the full-screen grab WOULD capture the overlay.
        await vm.TakeScreenshotCommand.ExecuteAsync(null);
        Assert.Equal(0, attachments.ScreenshotCalls);

        attachments.PartialGate!.SetResult();
        await running;
        Assert.Equal(0, attachments.ScreenshotCalls);
    }

    // -- 📎 popup remove ----------------------------------------------------------------------------

    [Fact]
    public async Task Attachment_Remove_CallsDeleteAndDropsTheRow()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi();
        attachments.Items.Add(new AttachmentDto("a1", "image", DateTimeOffset.UnixEpoch, 10, "screenshot"));
        var vm = Build(new FakeFlyout(), attachments: attachments);
        await vm.RefreshAttachmentsAsync();

        await vm.RemoveAttachmentCommand.ExecuteAsync(vm.Attachments[0]);

        Assert.Equal(["a1"], attachments.Removed);
        Assert.Empty(vm.Attachments);
        Assert.True(vm.HasNoAttachments);
    }

    // -- 📎 popup ⬇ download (user request 2026-12-25) ----------------------------------------------

    [Fact]
    public async Task Attachment_Download_OpensTheBackendDownloadUrlInBrowser()
    {
        Strings.Load("en");
        var browser = new RecordingBrowserLauncher();
        var attachments = new FakeAttachmentApi();
        attachments.Items.Add(new AttachmentDto("a1", "audio", DateTimeOffset.UnixEpoch, 8192, "record"));
        var vm = Build(new FakeFlyout(), browser: browser, attachments: attachments);
        await vm.RefreshAttachmentsAsync();

        var row = Assert.Single(vm.Attachments);
        Assert.NotNull(row.DownloadCommand);
        Assert.Equal(Strings.Get("attachments.download"), row.DownloadTooltip);

        row.DownloadCommand!.Execute(null);

        // the SAME browser-open seam as the □ maximized-view button — no Avalonia
        // file-save dialog; the backend URL streams the RAM bytes with a
        // Content-Disposition the browser turns into its save dialog.
        Assert.Equal(
            $"http://127.0.0.1:{ShellConfig.DefaultPort}/api/attachments/a1/download",
            Assert.Single(browser.Urls));
        // download is non-destructive: the row stays until the user removes it
        Assert.Single(vm.Attachments);
        Assert.Empty(attachments.Removed);
    }

    [Fact]
    public async Task Attachment_RemoveFailure_KeepsTheRowAndSurfacesTheError()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi
        {
            RemoveError = new ApiException(500, "backend unreachable"),
        };
        attachments.Items.Add(new AttachmentDto("a1", "image", DateTimeOffset.UnixEpoch, 10, "screenshot"));
        var vm = Build(new FakeFlyout(), attachments: attachments);
        await vm.RefreshAttachmentsAsync();

        await vm.RemoveAttachmentCommand.ExecuteAsync(vm.Attachments[0]);

        // Review MINOR-5: a failed DELETE must not drop the local row (UI would drift
        // from server truth) — the error is surfaced and the next refresh settles it.
        Assert.Single(vm.Attachments);
        Assert.Equal("backend unreachable", vm.HintText);
    }
    // -- ▾ Refine with AI -------------------------------------------------------------------------

    [Fact]
    public async Task Refine_ReplacesThePromptText_EditableBeforeSend()
    {
        Strings.Load("en");
        var actions = new FakeActionsApi
        {
            RefineResult = new RefineResponseDto("a polished prompt", true, null),
        };
        var vm = Build(new FakeFlyout(), actions: actions);
        vm.PromptText = "rough idea";

        await vm.RefineCommand.ExecuteAsync(null);

        Assert.Equal("a polished prompt", vm.PromptText);
        Assert.Equal(Strings.Get("action.refine.done"), vm.HintText);
        Assert.False(vm.IsRefining);
    }

    [Fact]
    public async Task Refine_NotRefined_KeepsOriginalAndShowsTheNote()
    {
        Strings.Load("en");
        var actions = new FakeActionsApi
        {
            RefineResult = new RefineResponseDto("rough idea", false, "provider busy"),
        };
        var vm = Build(new FakeFlyout(), actions: actions);
        vm.PromptText = "rough idea";

        await vm.RefineCommand.ExecuteAsync(null);

        Assert.Equal("rough idea", vm.PromptText); // the ORIGINAL stays in the input
        Assert.Equal("provider busy", vm.HintText); // the in-band note is surfaced
    }

    // -- ▾ Add to Todo list -------------------------------------------------------------------------

    [Fact]
    public async Task Todo_Payload_FirstLineTitleRestBodyAndAttachmentIds()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi();
        attachments.Items.Add(new AttachmentDto("a1", "image", DateTimeOffset.UnixEpoch, 10, "screenshot"));
        var actions = new FakeActionsApi();
        var vm = Build(new FakeFlyout(), attachments: attachments, actions: actions);
        await vm.RefreshAttachmentsAsync();
        vm.PromptText = "buy milk\nwith eggs";

        await vm.AddToTodoCommand.ExecuteAsync(null);

        var call = Assert.Single(actions.TodoCalls);
        Assert.Equal("buy milk", call.Title);
        Assert.Equal("with eggs", call.Body);
        Assert.Equal(["a1"], call.Ids);
        Assert.Equal(Strings.Get("action.todo.added"), vm.HintText);
        Assert.Equal("", vm.PromptText); // the action consumed the prompt
    }

    [Fact]
    public async Task Todo_EmptyPrompt_NoCall_HonestHint()
    {
        Strings.Load("en");
        var actions = new FakeActionsApi();
        var vm = Build(new FakeFlyout(), actions: actions);

        await vm.AddToTodoCommand.ExecuteAsync(null);

        Assert.Empty(actions.TodoCalls);
        Assert.Equal(Strings.Get("action.todo.empty"), vm.HintText);
    }

    [Fact]
    public async Task Todo_Backend400_AudioIdsSurfaceTheBackendMessage()
    {
        Strings.Load("en");
        var actions = new FakeActionsApi
        {
            TodoError = new ApiException(400, "audio attachment needs transcription first"),
        };
        var vm = Build(new FakeFlyout(), actions: actions);
        vm.PromptText = "remember the thing";

        await vm.AddToTodoCommand.ExecuteAsync(null);

        Assert.Equal("audio attachment needs transcription first", vm.HintText);
        Assert.Equal("remember the thing", vm.PromptText); // a failed action keeps the prompt
    }

    // -- ▾ Add to worklog (confirm + optional Jira ticket) -------------------------------------------

    [Fact]
    public async Task Worklog_Confirm_PostsTextAndOptionalTicket()
    {
        Strings.Load("en");
        var actions = new FakeActionsApi();
        var vm = Build(new FakeFlyout(), actions: actions);
        vm.PromptText = "fixed the login flow";
        vm.OpenWorklogConfirmCommand.Execute(null);
        Assert.True(vm.IsWorklogConfirmOpen);
        vm.WorklogJiraTicket = "EVA-42";

        await vm.ConfirmWorklogCommand.ExecuteAsync(null);

        var call = Assert.Single(actions.WorklogCalls);
        Assert.Equal("fixed the login flow", call.Text);
        Assert.Equal("EVA-42", call.Ticket);
        Assert.False(vm.IsWorklogConfirmOpen);
        Assert.Equal("", vm.PromptText);
        Assert.Equal(Strings.Get("action.worklog.added"), vm.HintText);
    }

    [Fact]
    public async Task Worklog_EmptyPrompt_HonestHint_NoCall()
    {
        Strings.Load("en");
        var actions = new FakeActionsApi();
        var vm = Build(new FakeFlyout(), actions: actions);
        vm.OpenWorklogConfirmCommand.Execute(null);

        await vm.ConfirmWorklogCommand.ExecuteAsync(null); // no prompt text

        Assert.Empty(actions.WorklogCalls);
        Assert.False(vm.IsWorklogConfirmOpen);
        Assert.Equal(Strings.Get("action.worklog.empty"), vm.HintText);
    }

    // -- ▾ Read aloud ------------------------------------------------------------------------

    [Fact]
    public async Task Speak_SendsOnlyTheText_LanguageAndVoiceComeFromTheSharedSettings()
    {
        // One "Read aloud" action: no language/voice parameter — the backend resolves the
        // shared voice:language + voice:name settings (⚙).
        Strings.Load("en");
        var actions = new FakeActionsApi();
        var vm = Build(new FakeFlyout(), actions: actions);
        vm.PromptText = "hello world";

        await vm.SpeakCommand.ExecuteAsync(null);

        Assert.Equal("hello world", Assert.Single(actions.SpeakCalls));
        Assert.Equal(Strings.Get("action.speak.done"), vm.HintText);
        Assert.Equal("Read aloud", vm.ActionSpeakLabel);
    }

    // -- ◎ bullseye ------------------------------------------------------------------------------------

    [Fact]
    public async Task Bullseye_Toggle_StartsAndStops()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi();
        var vm = Build(new FakeFlyout(), attachments: attachments);

        await vm.ToggleBullseyeCommand.ExecuteAsync(null);
        Assert.True(vm.BullseyeActive);
        Assert.Equal(1, attachments.BullseyeStartCalls);

        await vm.ToggleBullseyeCommand.ExecuteAsync(null);
        Assert.False(vm.BullseyeActive);
        Assert.Equal(1, attachments.BullseyeStopCalls);
    }

    [Fact]
    public async Task Bullseye_Conflict409_SurfacedHonest()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi
        {
            BullseyeError = new ApiException(409, "record is running"),
        };
        var vm = Build(new FakeFlyout(), attachments: attachments);

        await vm.ToggleBullseyeCommand.ExecuteAsync(null);

        Assert.False(vm.BullseyeActive);
        Assert.Equal("record is running", vm.HintText);
    }

    // -- cache pick ------------------------------------------------------------------------------------

    [Fact]
    public async Task CachePick_FiltersAndPicksIntoTheAttachmentList()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi
        {
            Cache =
            [
                new BullseyeCacheItemDto("c1", "image", DateTimeOffset.UnixEpoch, 12, 2048),
                new BullseyeCacheItemDto("c2", "audio", DateTimeOffset.UnixEpoch, 30, 4096, 8.0),
            ],
        };
        var vm = Build(new FakeFlyout(), attachments: attachments);

        await vm.OpenCacheCommand.ExecuteAsync(null); // no filter → all rows
        Assert.Equal(2, vm.BullseyeCacheRows.Count);
        Assert.True(vm.IsCacheOpen);

        await vm.OpenCacheCommand.ExecuteAsync("audio"); // filtered
        var audioOnly = Assert.Single(vm.BullseyeCacheRows);
        Assert.Equal("audio", audioOnly.Item.Kind);

        audioOnly.PickCommand!.Execute(null);
        await Task.Delay(60); // the row command is fire-and-forget on purpose

        Assert.Equal(["c2"], attachments.Picked);
        var attachment = Assert.Single(vm.Attachments);
        Assert.Equal("cache-pick", attachment.Item.Source);
    }

    // -- + add menu: clipboard text + §5.3 prompt list ---------------------------------------------------

    [Fact]
    public async Task ClipboardText_PostsTheTextAndAttaches()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi();
        var vm = Build(new FakeFlyout(), attachments: attachments, clipboard: new FakeClipboard("copied text"));

        await vm.AddClipboardTextCommand.ExecuteAsync(null);

        Assert.Equal(["copied text"], attachments.AddedText);
        var attachment = Assert.Single(vm.Attachments);
        Assert.Equal("text", attachment.Item.Kind);
        Assert.Equal(Strings.Get("clipboard.attached"), vm.HintText);
    }

    [Fact]
    public async Task ClipboardText_Empty_HonestHint()
    {
        Strings.Load("en");
        var vm = Build(new FakeFlyout(), clipboard: new FakeClipboard(null));

        await vm.AddClipboardTextCommand.ExecuteAsync(null);

        Assert.Equal(Strings.Get("clipboard.empty"), vm.HintText);
    }

    [Fact]
    public void InsertPrompt_AppendsToTheExistingText_AndTheListIsTheSixFixedOnes()
    {
        Strings.Load("en");
        var vm = Build(new FakeFlyout());
        vm.PromptText = "context:";

        Assert.Equal(6, vm.Prompts.Count); // §5.3 — exactly the fixed list

        vm.InsertPromptCommand.Execute(vm.Prompts[0].Text);

        Assert.Equal("context:\n" + Strings.Get("prompt.translate.de-en"), vm.PromptText);
    }

    // -- ▾ Send to new chat ------------------------------------------------------------------------------

    [Fact]
    public async Task NewChat_ConsumesTheStreamThenOpensTheBrowser()
    {
        Strings.Load("en");
        var browser = new RecordingBrowserLauncher();
        var chat = FakeChat.Api(_ => Frames(Frame("chat-done", "{}")));
        var vm = Build(new FakeFlyout(), chat: chat, browser: browser);
        vm.PromptText = "chat this";

        await vm.SendToNewChatCommand.ExecuteAsync(null);

        Assert.Equal(1, chat.StreamCalls);
        Assert.Null(chat.LastRequest!.ConversationId); // a NEW conversation
        Assert.Equal("", vm.PromptText);
        Assert.Equal($"http://127.0.0.1:{ShellConfig.DefaultPort}/", Assert.Single(browser.Urls));
    }

    [Fact]
    public async Task NewChat_AdoptsTheNewConversationId_ForTheNextQuickSend()
    {
        Strings.Load("en");
        var chat = FakeChat.Api(_ => Frames(
            Frame("chat-conversation", """{"conversationId":"conv-new"}"""),
            Frame("chat-done", "{}")));
        var vm = Build(new FakeFlyout(), chat: chat);
        vm.PromptText = "first";

        await vm.SendToNewChatCommand.ExecuteAsync(null);

        // Review MINOR-3: the widget's quick-chat context follows the LATEST conversation —
        // a ▷ right after must not silently land in the previous one.
        Assert.Null(chat.LastRequest!.ConversationId);

        vm.PromptText = "second";
        await vm.QuickSendCommand.ExecuteAsync(null);
        Assert.Equal("conv-new", chat.LastRequest!.ConversationId);
    }

    // -- Wave 5 fix round: ▾ actions menu state contract (M-2 / E / J); Wave-14
    //    follow-up: the in-widget overlay layer + its IsAnyPopupOpen dim-veil flag
    //    are GONE — every popup (incl. Prompts/cache/worklog-confirm) is an
    //    owner-child window; exclusivity is the remaining state contract.

    [Fact]
    public async Task Popups_AreExclusive_OpeningOneClosesTheOthers()
    {
        Strings.Load("en");
        var vm = Build(new FakeFlyout(), attachments: new FakeAttachmentApi());

        vm.IsActionsOpen = true;
        vm.IsAttachmentsOpen = true;
        vm.IsPromptsOpen = true; // stale sibling the open command must clear

        vm.OpenPromptsCommand.Execute(null);
        Assert.True(vm.IsPromptsOpen);
        Assert.False(vm.IsActionsOpen);
        Assert.False(vm.IsAttachmentsOpen);

        vm.IsWorklogConfirmOpen = true; // stale
        vm.OpenWorklogConfirmCommand.Execute(null);
        Assert.True(vm.IsWorklogConfirmOpen);
        Assert.False(vm.IsPromptsOpen);

        // The cache picker fetches the ring first, then opens — same exclusivity.
        vm.IsCacheOpen = true; // stale
        await vm.OpenCacheCommand.ExecuteAsync(null);
        Assert.True(vm.IsCacheOpen);
        Assert.False(vm.IsWorklogConfirmOpen);
    }

    [Fact]
    public async Task CloseAllPopups_ClearsTheActionsMenu()
    {
        Strings.Load("en");
        var vm = Build(new FakeFlyout(), attachments: new FakeAttachmentApi());

        vm.ToggleActionsCommand.Execute(null);
        Assert.True(vm.IsActionsOpen);

        // Opening any sibling popup routes through CloseAllPopups — the menu must go.
        await vm.ToggleAttachmentsCommand.ExecuteAsync(null);
        Assert.True(vm.IsAttachmentsOpen);
        Assert.False(vm.IsActionsOpen);

        // Sanity: the toggle command still opens and closes the menu on its own.
        vm.ToggleActionsCommand.Execute(null);
        Assert.True(vm.IsActionsOpen);
        vm.ToggleActionsCommand.Execute(null);
        Assert.False(vm.IsActionsOpen);
    }

    [Fact]
    public async Task QuickSend_ClosesTheActionsMenu()
    {
        Strings.Load("en");
        var vm = Build(new FakeFlyout(), chat: FakeChat.Api(_ => Frames(Frame("chat-done", "{}"))));
        vm.IsActionsOpen = true; // e.g. the menu's "Quick chat" row fired this command
        vm.PromptText = "hi";

        await vm.QuickSendCommand.ExecuteAsync(null);

        // Wave 5 review E: quick chat was the only action command that left the ▾
        // menu open — it now closes like all the others.
        Assert.False(vm.IsActionsOpen);
    }

    // -- fixtures ---------------------------------------------------------------------------------------

    // -- Wave 13 window controls (2027-01-02 user request) ------------------------------------

    [Fact]
    public void MinimizeWidget_ClosesPopupsHidesFlyoutAndMinimizesTheWindow()
    {
        Strings.Load("en");
        var flyout = new FakeFlyout();
        var windows = new RecordingWindowActions();
        var vm = Build(flyout, windows: windows);
        vm.IsPromptsOpen = true; // an open popup must not survive the minimize

        vm.MinimizeWidgetCommand.Execute(null);

        Assert.Equal(1, windows.MinimizeCount);
        Assert.Equal(1, flyout.HideCount);
        Assert.False(vm.IsPromptsOpen);
    }

    [Fact]
    public void ToggleCompact_FlipsStateAndTooltip()
    {
        Strings.Load("en");
        var vm = Build(new FakeFlyout());

        vm.ToggleCompactCommand.Execute(null);
        Assert.True(vm.IsCompact);
        Assert.Equal(Strings.Get("tooltip.expand"), vm.CompactTooltip);

        vm.ToggleCompactCommand.Execute(null);
        Assert.False(vm.IsCompact);
        Assert.Equal(Strings.Get("tooltip.compact"), vm.CompactTooltip);
    }

    [Fact]
    public void OpenMaximized_UsesTheStickyBrowserPath()
    {
        Strings.Load("en");
        var browser = new RecordingBrowserLauncher();
        var vm = Build(new FakeFlyout(), browser: browser);

        vm.OpenMaximizedCommand.Execute(null);

        // the same-window contract lives in OpenSticky — a plain Open would spawn a
        // fresh browser tab/window per click (the user's original complaint)
        Assert.Single(browser.StickyUrls);
        Assert.Empty(browser.Urls);
        Assert.Contains("127.0.0.1", browser.StickyUrls[0], StringComparison.Ordinal);
    }

    private static WidgetViewModel Build(
        FakeFlyout flyout,
        IChatApiClient? chat = null,
        FakeAttachmentApi? attachments = null,
        FakeActionsApi? actions = null,
        IBrowserLauncher? browser = null,
        IClipboardService? clipboard = null,
        FakeRegionSelector? regions = null,
        IWindowActions? windows = null)
    {
        var vm = new WidgetViewModel(
            windows ?? new NoopWindowActions(),
            browser ?? new NoopBrowserLauncher(),
            new ShellConfig { ConfigDir = Path.GetTempPath(), Port = ShellConfig.DefaultPort },
            new UnreachableStateApi(),
            chat ?? FakeChat.Api(_ => Frames()),
            clipboard ?? new FakeClipboard(null),
            flyout,
            attachments ?? new FakeAttachmentApi(),
            actions ?? new FakeActionsApi(),
            new UnusedVoiceApi(),
            regions ?? new FakeRegionSelector());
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
        public int HideCount { get; private set; }

        public event Action? StopRequested;

        public void RaiseStop() => StopRequested?.Invoke();

        public void StartTurn() { }
        public void SetConversation(string conversationId) { }
        public void AppendToken(string text) { }
        public void Complete() => CompleteCount++;
        public void Fail(string message) => Failures.Add(message);
        public void Hide() => HideCount++;
    }

    /// <summary>Wave 13: the ✕ minimize contract is observable — the window action
    /// must receive exactly one Minimize (never a Hide/close).</summary>
    private sealed class RecordingWindowActions : IWindowActions
    {
        public int MinimizeCount { get; private set; }

        public void Minimize() => MinimizeCount++;
        public void ShowFromTray() { }
    }

    private sealed class FakeAttachmentApi : IAttachmentApiClient
    {
        public List<AttachmentDto> Items { get; } = [];
        public List<string> Removed { get; } = [];
        public ApiException? RemoveError { get; set; }
        public List<string> AddedText { get; } = [];
        public List<string> Picked { get; } = [];
        public IReadOnlyList<BullseyeCacheItemDto> Cache { get; set; } = [];

        public int RecordStartCalls { get; private set; }
        public int RecordStopCalls { get; private set; }
        public int BullseyeStartCalls { get; private set; }
        public int BullseyeStopCalls { get; private set; }

        public bool Recording { get; set; }
        public double Elapsed { get; set; }
        public int MaxSeconds { get; set; } = 120;
        public bool BullseyeActive { get; set; }

        public ApiException? RecordStartError { get; set; }
        public ApiException? RecordStopError { get; set; }
        public ApiException? ScreenshotError { get; set; }
        public ApiException? BullseyeError { get; set; }

        public Task<IReadOnlyList<AttachmentDto>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AttachmentDto>>(Items.ToArray());

        public Task RemoveAsync(string attachmentId, CancellationToken ct = default)
        {
            Removed.Add(attachmentId);
            if (RemoveError is not null)
                throw RemoveError;
            Items.RemoveAll(i => i.Id == attachmentId);
            return Task.CompletedTask;
        }

        public Task<AttachmentDto> AddTextAsync(string text, CancellationToken ct = default)
        {
            AddedText.Add(text);
            var item = new AttachmentDto($"t{AddedText.Count}", "text", DateTimeOffset.UnixEpoch,
                text.Length, "clipboard");
            Items.Add(item);
            return Task.FromResult(item);
        }

        public int ScreenshotCalls { get; private set; }

        public Task<AttachmentDto> TakeScreenshotAsync(CancellationToken ct = default)
        {
            ScreenshotCalls++;
            if (ScreenshotError is not null)
                throw ScreenshotError;
            var item = new AttachmentDto($"s{Items.Count + 1}", "image", DateTimeOffset.UnixEpoch,
                4096, "screenshot");
            Items.Add(item);
            return Task.FromResult(item);
        }

        public List<(int X, int Y, int Width, int Height)> PartialCalls { get; } = [];
        public ApiException? PartialError { get; set; }

        /// <summary>Optional gate: TakePartialScreenshotAsync stays pending until it fires
        /// (the restore-after-POST contract tests).</summary>
        public TaskCompletionSource? PartialGate { get; set; }

        public async Task<AttachmentDto> TakePartialScreenshotAsync(
            int x, int y, int width, int height, CancellationToken ct = default)
        {
            PartialCalls.Add((x, y, width, height));
            if (PartialGate is not null)
                await PartialGate.Task;
            if (PartialError is not null)
                throw PartialError;
            var item = new AttachmentDto($"p{x}x{width}y{y}", "image", DateTimeOffset.UnixEpoch,
                2048, "screenshot");
            Items.Add(item);
            return item;
        }

        public Task<RecordingsStateDto> GetRecordingStateAsync(CancellationToken ct = default) =>
            Task.FromResult(new RecordingsStateDto(Recording, Elapsed, MaxSeconds, BullseyeActive));

        public Task<RecordingsStateDto> StartRecordingAsync(CancellationToken ct = default)
        {
            RecordStartCalls++;
            if (RecordStartError is not null)
                throw RecordStartError;
            Recording = true;
            return Task.FromResult(new RecordingsStateDto(true, 0, MaxSeconds, BullseyeActive));
        }

        public Task<AttachmentDto> StopRecordingAsync(CancellationToken ct = default)
        {
            RecordStopCalls++;
            if (RecordStopError is not null)
                throw RecordStopError;
            Recording = false;
            var item = new AttachmentDto($"r{RecordStopCalls}", "audio", DateTimeOffset.UnixEpoch,
                8192, "record");
            Items.Add(item);
            return Task.FromResult(item);
        }

        public Task StartBullseyeAsync(CancellationToken ct = default)
        {
            BullseyeStartCalls++;
            if (BullseyeError is not null)
                throw BullseyeError;
            BullseyeActive = true;
            return Task.CompletedTask;
        }

        public Task StopBullseyeAsync(CancellationToken ct = default)
        {
            BullseyeStopCalls++;
            BullseyeActive = false;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<BullseyeCacheItemDto>> GetBullseyeCacheAsync(CancellationToken ct = default) =>
            Task.FromResult(Cache);

        public Task<AttachmentDto> PickFromBullseyeAsync(string cacheItemId, CancellationToken ct = default)
        {
            Picked.Add(cacheItemId);
            var item = new AttachmentDto($"p{cacheItemId}", "image", DateTimeOffset.UnixEpoch,
                2048, "cache-pick");
            Items.Add(item);
            return Task.FromResult(item);
        }
    }

    /// <summary>
    /// The ✂ Partial region overlay as a test double: hands out a scripted selection and
    /// counts restores (the hide-until-capture-done contract — on cancel the selector
    /// restores internally before returning null; on selection the VM owns Restore).
    /// </summary>
    private sealed class FakeRegionSelector : IRegionSelector
    {
        public PixelRegion? NextRegion { get; set; }
        public int CallCount { get; private set; }
        public int RestoreCount { get; private set; }

        /// <summary>Optional gate: SelectAsync stays pending until it fires (re-entrancy tests).</summary>
        public TaskCompletionSource? Gate { get; set; }

        public async Task<RegionSelection?> SelectAsync()
        {
            CallCount++;
            if (Gate is not null)
                await Gate.Task;
            var region = NextRegion;
            if (region is null)
            {
                RestoreCount++; // production restores the hidden windows before returning null
                return null;
            }

            return new RegionSelection(region, () => RestoreCount++);
        }
    }

    private sealed class FakeActionsApi : IWidgetActionsApiClient
    {
        public RefineResponseDto? RefineResult { get; set; } = new("", false, null);

        public List<(string Title, string? Body, IReadOnlyList<string>? Ids)> TodoCalls { get; } = [];
        public List<(string Text, string? Ticket)> WorklogCalls { get; } = [];
        public List<string> SpeakCalls { get; } = [];

        public ApiException? TodoError { get; set; }
        public ApiException? WorklogError { get; set; }

        public Task<IReadOnlyDictionary<string, int>> GetRequestCountsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, int>>(new Dictionary<string, int>());

        public Task<LlmStatusDto> GetLlmStatusAsync(CancellationToken ct = default) =>
            Task.FromResult(new LlmStatusDto("mock", "Mock provider",
                new LlmGitHubStatusDto(false, false, false, false, null, null)));

        public Task<RefineResponseDto> RefineAsync(
            string text, IReadOnlyList<string>? attachmentIds, CancellationToken ct = default) =>
            Task.FromResult(RefineResult ?? new RefineResponseDto(text, false, null));

        public Task CreateTodoAsync(
            string title, string? body, IReadOnlyList<string>? attachmentIds, CancellationToken ct = default)
        {
            TodoCalls.Add((title, body, attachmentIds));
            if (TodoError is not null)
                throw TodoError;
            return Task.CompletedTask;
        }

        public Task CreateWorklogAsync(string text, string? jiraTicket, CancellationToken ct = default)
        {
            WorklogCalls.Add((text, jiraTicket));
            if (WorklogError is not null)
                throw WorklogError;
            return Task.CompletedTask;
        }

        public Task SpeakAsync(string input, CancellationToken ct = default)
        {
            SpeakCalls.Add(input);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeChatApi(
        Func<CancellationToken, IAsyncEnumerable<ChatFrame>> stream) : IChatApiClient
    {
        /// <summary>Runs when a turn's stream is opened — the backend accepted the turn
        /// (drop-on-attempt consumption happens here in the tests).</summary>
        public Action? OnStreamStart { get; set; }

        public int StreamCalls { get; private set; }
        public ChatStreamRequestDto? LastRequest { get; private set; }

        public IAsyncEnumerable<ChatFrame> StreamChatAsync(
            ChatStreamRequestDto request, CancellationToken ct = default)
        {
            StreamCalls++;
            LastRequest = request;
            OnStreamStart?.Invoke();
            return stream(ct);
        }
    }

    private static class FakeChat
    {
        public static FakeChatApi Api(Func<CancellationToken, IAsyncEnumerable<ChatFrame>> stream) =>
            new FakeChatApi(stream);
    }

    private sealed class NoopWindowActions : IWindowActions
    {
        public void Minimize() { }
        public void ShowFromTray() { }
    }

    private sealed class NoopBrowserLauncher : IBrowserLauncher
    {
        public void Open(string url) { }
        public void OpenSticky(string url) { }
    }

    private sealed class RecordingBrowserLauncher : IBrowserLauncher
    {
        public List<string> Urls { get; } = [];
        public List<string> StickyUrls { get; } = [];

        public void Open(string url) => Urls.Add(url);
        public void OpenSticky(string url) => StickyUrls.Add(url);
    }

    private sealed class UnreachableStateApi : IStateApiClient
    {
        public Task<StateSnapshotDto> GetStateAsync(CancellationToken ct = default) =>
            throw new NotSupportedException("the widget tests do not poll /api/state");
    }

    private sealed class FakeClipboard(string? text) : IClipboardService
    {
        public Task<string?> GetTextAsync() => Task.FromResult(text);
    }

    /// <summary>Voice client that must never run in the non-voice widget paths (Wave 10).</summary>
    private sealed class UnusedVoiceApi : IVoiceApiClient
    {
        public Task<VoiceRecordStartDto> StartRecordingAsync(CancellationToken ct = default) =>
            throw new NotSupportedException("the non-voice widget paths never touch Talk");

        public Task<VoiceTranscriptDto> StopRecordingAsync(CancellationToken ct = default) =>
            throw new NotSupportedException("the non-voice widget paths never touch Talk");

        public Task<VoiceStateDto> GetStateAsync(CancellationToken ct = default) =>
            throw new NotSupportedException("the non-voice widget paths never touch Talk");

        public Task SetVoiceLanguageAsync(string language, CancellationToken ct = default) =>
            throw new NotSupportedException("the non-voice widget paths never touch the voice language");

        public Task SetVoiceNameAsync(string voice, CancellationToken ct = default) =>
            throw new NotSupportedException("the non-voice widget paths never touch the voice name");

        public Task<VoiceTranscriptDto> TranscribeAttachmentAsync(
            string attachmentId, CancellationToken ct = default) =>
            throw new NotSupportedException("the non-voice widget paths never transcribe");
    }
}
