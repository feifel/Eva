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

    // -- Wave 10 (§5.2): 🎤 Talk — record → STT → transcript appended to the prompt ----------

    [Fact]
    public async Task Mic_Start_ArmsTheRecordingState_WithBackendElapsed()
    {
        Strings.Load("en");
        var voice = new FakeVoiceApi();
        var vm = Build(new FakeFlyout(), attachments: new FakeAttachmentApi(), voice: voice);
        Assert.Equal("🎤", vm.MicLabel); // idle glyph

        await vm.ToggleMicCommand.ExecuteAsync(null);

        Assert.True(vm.IsVoiceRecording);
        Assert.Equal(1, voice.StartCalls);
        Assert.StartsWith("Recording…", vm.HintText); // the cap hint comes from the backend contract
        Assert.Equal("0:00", vm.MicLabel); // live → backend-reported elapsed (never 🎤)

        voice.Recording = true;
        voice.Elapsed = 9.3;
        await vm.PollMicStateOnceAsync();
        Assert.Equal(9.3, vm.VoiceElapsedSeconds); // backend-reported, never a local stopwatch
        Assert.Equal("0:09", vm.MicLabel);
    }

    // -- live STT text (2026-12-31) -------------------------------------------------------

    [Fact]
    public async Task Mic_LiveText_CommittedStaysDraftIsReplaced_FinalLandsInPrompt()
    {
        Strings.Load("en");
        var voice = new FakeVoiceApi();
        voice.StopTranscripts.Enqueue(new VoiceTranscriptDto("Hallo Welt wie geht es", "de", 3.0));
        var vm = Build(new FakeFlyout(), attachments: new FakeAttachmentApi(), voice: voice);
        vm.PromptText = "existing note";

        await vm.ToggleMicCommand.ExecuteAsync(null);
        Assert.False(vm.HasLiveText); // nothing said yet -> the normal prompt stays visible

        voice.Recording = true;
        voice.LiveCommitted = "Hallo Welt";
        voice.LiveDraft = "wie ge";
        await vm.PollMicStateOnceAsync();
        Assert.True(vm.HasLiveText);
        Assert.Equal("existing note\n\nHallo Welt", vm.LiveCommittedDisplay); // normal weight
        Assert.Equal(" wie ge", vm.LiveDraftDisplay);                          // dim/italic run

        voice.LiveDraft = "wie geht es"; // the draft is REPLACED, never appended
        await vm.PollMicStateOnceAsync();
        Assert.Equal("Hallo Welt", vm.LiveCommitted);
        Assert.Equal(" wie geht es", vm.LiveDraftDisplay);

        voice.LiveCommitted = "Hallo Welt wie geht es"; // commit consumed the draft
        voice.LiveDraft = "";
        await vm.PollMicStateOnceAsync();
        Assert.Equal("", vm.LiveDraftDisplay);

        await vm.ToggleMicCommand.ExecuteAsync(null); // stop -> final text becomes the prompt
        Assert.False(vm.HasLiveText);
        Assert.Equal("", vm.LiveCommitted);
        Assert.Equal("existing note\n\nHallo Welt wie geht es", vm.PromptText);
    }

    [Fact]
    public async Task Mic_LiveText_ClearedWhenAFreshRecordingStarts()
    {
        Strings.Load("en");
        var voice = new FakeVoiceApi();
        var vm = Build(new FakeFlyout(), attachments: new FakeAttachmentApi(), voice: voice);
        vm.ApplyLiveText("stale", "leftover");

        await vm.ToggleMicCommand.ExecuteAsync(null);

        Assert.Equal("", vm.LiveCommitted);
        Assert.Equal("", vm.LiveDraft);
    }

    // -- shared voice language (2026-12-31) ------------------------------------------------

    [Fact]
    public async Task Settings_OpeningShowsTheBackendLanguage_SelectionIsPushed()
    {
        Strings.Load("en");
        var voice = new FakeVoiceApi { BackendLanguage = "de" };
        var vm = Build(new FakeFlyout(), attachments: new FakeAttachmentApi(), voice: voice);

        await vm.ToggleSettingsCommand.ExecuteAsync(null);
        Assert.True(vm.IsVoiceLanguageGerman);
        Assert.Empty(voice.LanguagePuts); // reading the backend value never writes it back

        vm.IsVoiceLanguageEnglish = true; // user picks English
        await Task.Delay(30);
        Assert.Equal(["en"], voice.LanguagePuts);
        Assert.True(vm.IsVoiceLanguageEnglish);
        Assert.False(vm.IsVoiceLanguageGerman);
    }

    [Fact]
    public async Task Settings_LanguagePushFailure_RollsBackToTheBackendTruth()
    {
        Strings.Load("en");
        var voice = new FakeVoiceApi { BackendLanguage = "de", LanguagePutFails = true };
        var vm = Build(new FakeFlyout(), attachments: new FakeAttachmentApi(), voice: voice);
        await vm.ToggleSettingsCommand.ExecuteAsync(null);

        await vm.SetVoiceLanguageAsync("en");

        Assert.Equal("de", vm.VoiceLanguage);
        Assert.False(string.IsNullOrWhiteSpace(vm.HintText));
    }

    [Fact]
    public async Task Settings_VoiceSelector_ListsKnownVoices_ShowsEffectiveVoice_PushesChoice()
    {
        Strings.Load("en");
        var voice = new FakeVoiceApi { BackendVoice = "nina" };
        var vm = Build(new FakeFlyout(), attachments: new FakeAttachmentApi(), voice: voice);

        await vm.ToggleSettingsCommand.ExecuteAsync(null);

        Assert.Equal(8, vm.VoiceOptions.Count);
        var nina = vm.VoiceOptions.Single(o => o.Id == "nina");
        var omar = vm.VoiceOptions.Single(o => o.Id == "omar");
        Assert.True(nina.IsSelected);
        Assert.Equal("Omar", omar.Label); // plain name — all voices speak both languages
        Assert.Empty(voice.VoicePuts);            // showing the backend value never writes it back

        omar.IsSelected = true; // user picks Omar
        await Task.Delay(30);
        Assert.Equal(["omar"], voice.VoicePuts);
        Assert.Equal("omar", vm.VoiceName);
        Assert.False(nina.IsSelected);

        // choosing Deutsch afterwards keeps the chosen voice
        await vm.SetVoiceLanguageAsync("de");
        Assert.Equal("omar", vm.VoiceName);
    }

    [Fact]
    public async Task Settings_VoicePushFailure_RollsBack()
    {
        Strings.Load("en");
        var voice = new FakeVoiceApi { BackendVoice = "nina", VoicePutFails = true };
        var vm = Build(new FakeFlyout(), attachments: new FakeAttachmentApi(), voice: voice);
        await vm.ToggleSettingsCommand.ExecuteAsync(null);

        await vm.SetVoiceNameAsync("omar");

        Assert.Equal("nina", vm.VoiceName);
        Assert.True(vm.VoiceOptions.Single(o => o.Id == "nina").IsSelected);
        Assert.False(string.IsNullOrWhiteSpace(vm.HintText));
    }

    [Fact]
    public void Settings_LanguageLabelsExistInBothLanguages()
    {
        foreach (var lang in new[] { "en", "de" })
        {
            Strings.Load(lang);
            var vm = Build(new FakeFlyout(), attachments: new FakeAttachmentApi());
            Assert.False(string.IsNullOrWhiteSpace(vm.VoiceLanguageLabel));
            Assert.NotEqual("settings.voiceLanguage", vm.VoiceLanguageLabel);
            Assert.NotEqual("settings.voiceLanguage.hint", vm.VoiceLanguageHint);
            Assert.NotEqual("settings.voice", vm.VoiceNameLabel);
            Assert.NotEqual("settings.voice.hint", vm.VoiceNameHint);
            Assert.NotEqual("action.speak", vm.ActionSpeakLabel);
        }
        Strings.Load("en");
    }

    [Fact]
    public async Task Mic_Stop_AppendsTheTranscriptToThePrompt_Editable()
    {
        Strings.Load("en");
        var voice = new FakeVoiceApi();
        voice.StopTranscripts.Enqueue(new VoiceTranscriptDto("hello from the mic", "en", 2.0));
        var vm = Build(new FakeFlyout(), attachments: new FakeAttachmentApi(), voice: voice);

        await vm.ToggleMicCommand.ExecuteAsync(null);
        await vm.ToggleMicCommand.ExecuteAsync(null); // second click stops + transcribes

        Assert.False(vm.IsVoiceRecording);
        Assert.Equal(1, voice.StopCalls);
        Assert.Equal("hello from the mic", vm.PromptText); // APPENDED (prompt was empty)
        Assert.Equal(Strings.Get("mic.transcribed"), vm.HintText);
    }

    [Fact]
    public async Task Mic_Stop_KeepsExistingPromptText_AppendSemantics()
    {
        Strings.Load("en");
        var voice = new FakeVoiceApi();
        voice.StopTranscripts.Enqueue(new VoiceTranscriptDto("mic words", "en", 1.0));
        var vm = Build(new FakeFlyout(), attachments: new FakeAttachmentApi(), voice: voice);
        vm.PromptText = "existing text";

        await vm.ToggleMicCommand.ExecuteAsync(null);
        await vm.ToggleMicCommand.ExecuteAsync(null);

        Assert.Equal("existing text\n\nmic words", vm.PromptText); // paragraph append, never clobber
    }

    [Fact]
    public async Task Mic_Start_Conflict409_ShowsTheHonestBusyHint()
    {
        Strings.Load("en");
        var voice = new FakeVoiceApi { StartStatus = 409 };
        var vm = Build(new FakeFlyout(), attachments: new FakeAttachmentApi(), voice: voice);

        await vm.ToggleMicCommand.ExecuteAsync(null);

        Assert.False(vm.IsVoiceRecording); // never a silent double-record
        Assert.Equal(Strings.Get("mic.conflict"), vm.HintText);
    }

    [Fact]
    public async Task Mic_Start_WhileRecordLive_DoesNotCallTheBackend()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi();
        var voice = new FakeVoiceApi();
        var vm = Build(new FakeFlyout(), attachments: attachments, voice: voice);
        await vm.ToggleRecordCommand.ExecuteAsync(null); // ● record is live → VM knows

        await vm.ToggleMicCommand.ExecuteAsync(null);

        // The ● session owns the shared mic — the local mirror answers instantly
        // (the backend would 409 anyway); no call, no state flip.
        Assert.Equal(0, voice.StartCalls);
        Assert.False(vm.IsVoiceRecording);
        Assert.Equal(Strings.Get("mic.conflict"), vm.HintText);
    }

    [Fact]
    public async Task Mic_ExternalEnd_RecoversTheTranscriptViaThePoll()
    {
        Strings.Load("en");
        var voice = new FakeVoiceApi();
        voice.StopTranscripts.Enqueue(new VoiceTranscriptDto("watchdog recovery", "en", 120.0));
        var vm = Build(new FakeFlyout(), attachments: new FakeAttachmentApi(), voice: voice);

        await vm.ToggleMicCommand.ExecuteAsync(null);
        voice.Recording = false; // the 120 s watchdog fired server-side — the poll must SEE it
        await vm.PollMicStateOnceAsync();
        await Task.Delay(60); // the recovery runs fire-and-forget on the UI invoke

        Assert.False(vm.IsVoiceRecording);
        Assert.Equal(1, voice.StopCalls); // the buffer is recovered, never dropped
        Assert.Equal("watchdog recovery", vm.PromptText);
    }

    [Fact]
    public async Task Mic_Stop_Conflict409_NoInventedTranscript()
    {
        Strings.Load("en");
        var voice = new FakeVoiceApi { StopStatus = 409 };
        var vm = Build(new FakeFlyout(), attachments: new FakeAttachmentApi(), voice: voice);

        await vm.ToggleMicCommand.ExecuteAsync(null);
        await vm.ToggleMicCommand.ExecuteAsync(null);

        Assert.Equal("", vm.PromptText); // nothing recoverable — never fabricate
        Assert.Equal(Strings.Get("mic.recordingEnded"), vm.HintText);
    }

    /// <summary>
    /// §6.5 honesty split (2026-12-25 live-report symptom 1): the backend flags a SILENT
    /// capture (muted/unplugged mic, wrong default device) — the widget must say "check
    /// your microphone", NOT the misleading "No speech detected" (which implies the STT
    /// heard audio but no speech).
    /// </summary>
    [Fact]
    public async Task Mic_Stop_SilentCapture_ShowsCheckMicrophoneHint_NotNoSpeech()
    {
        Strings.Load("en");
        var voice = new FakeVoiceApi();
        voice.StopTranscripts.Enqueue(new VoiceTranscriptDto("", "en", 5.0, Silent: true));
        var vm = Build(new FakeFlyout(), attachments: new FakeAttachmentApi(), voice: voice);

        await vm.ToggleMicCommand.ExecuteAsync(null);
        await vm.ToggleMicCommand.ExecuteAsync(null);

        Assert.Equal("", vm.PromptText); // nothing appended for a silent capture
        Assert.Equal(Strings.Get("mic.silence"), vm.HintText);
        Assert.NotEqual(Strings.Get("mic.transcribedEmpty"), vm.HintText);
        Assert.False(vm.IsTranscribing);
    }

    [Fact]
    public async Task Mic_Stop_GenericFailure_ReArmsTheRecordingStateForRetry()
    {
        // Review MINOR-1: a non-409 stop failure (network down / 5xx) must NOT leave
        // the widget idle while the backend may still record — mirror the ● flow's
        // StopRecordingAsync catch: restore the honest recording state + polling so
        // the user can retry (the poll then self-heals once the backend settles).
        Strings.Load("en");
        var voice = new FakeVoiceApi { StopStatus = 500 };
        var vm = Build(new FakeFlyout(), attachments: new FakeAttachmentApi(), voice: voice);

        await vm.ToggleMicCommand.ExecuteAsync(null);
        await vm.ToggleMicCommand.ExecuteAsync(null); // stop → generic 500

        Assert.True(vm.IsVoiceRecording); // re-armed — never idle-with-a-hot-mic
        Assert.Equal(1, voice.StopCalls); // exactly one stop attempt so far
        Assert.False(string.IsNullOrWhiteSpace(vm.HintText)); // the failure is surfaced

        // Self-heal proof: once the backend state settles, the re-armed poll runs the
        // shared stop path and the recording state clears (no orphan poll timer).
        voice.StopStatus = 0;
        await vm.PollMicStateOnceAsync();
        await Task.Delay(60);
        Assert.False(vm.IsVoiceRecording);
    }

    // -- Wave 10 (§5.2): ▾ "Speech to text" — on-demand STT of the audio attachments ----------

    [Fact]
    public async Task SpeechToText_NoAudioAttachment_HonestHint()
    {
        Strings.Load("en");
        var voice = new FakeVoiceApi();
        var vm = Build(new FakeFlyout(), attachments: new FakeAttachmentApi(), voice: voice);

        await vm.SpeechToTextCommand.ExecuteAsync(null);

        Assert.Empty(voice.TranscribedAttachmentIds); // no call without audio
        Assert.Equal(Strings.Get("action.speechToText.noAudio"), vm.HintText);
    }

    [Fact]
    public async Task SpeechToText_NonAudioAttachmentsIgnored_HonestHint()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi();
        attachments.Items.Add(new AttachmentDto("t1", "text", DateTimeOffset.UnixEpoch, 10, "clipboard"));
        attachments.Items.Add(new AttachmentDto("i1", "image", DateTimeOffset.UnixEpoch, 10, "screenshot"));
        var voice = new FakeVoiceApi();
        var vm = Build(new FakeFlyout(), attachments: attachments, voice: voice);
        await vm.RefreshAttachmentsAsync(); // server truth → the VM collection

        await vm.SpeechToTextCommand.ExecuteAsync(null);

        Assert.Empty(voice.TranscribedAttachmentIds);
        Assert.Equal(Strings.Get("action.speechToText.noAudio"), vm.HintText);
    }

    [Fact]
    public async Task SpeechToText_CanonicalOrder_AppendsAsParagraphs()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi();
        // Equal timestamps → the stable OrderBy(CreatedAt) keeps the list order.
        attachments.Items.Add(new AttachmentDto("a1", "audio", DateTimeOffset.UnixEpoch, 10, "record"));
        attachments.Items.Add(new AttachmentDto("a2", "audio", DateTimeOffset.UnixEpoch, 10, "record"));
        attachments.Items.Add(new AttachmentDto("a3", "audio", DateTimeOffset.UnixEpoch, 10, "record"));
        var voice = new FakeVoiceApi();
        voice.AttachmentTranscripts.Enqueue(new VoiceTranscriptDto("first", "en", 1.0));
        voice.AttachmentTranscripts.Enqueue(new VoiceTranscriptDto("second", "en", 1.0));
        voice.AttachmentTranscripts.Enqueue(new VoiceTranscriptDto("third", "en", 1.0));
        var vm = Build(new FakeFlyout(), attachments: attachments, voice: voice);
        await vm.RefreshAttachmentsAsync();

        await vm.SpeechToTextCommand.ExecuteAsync(null);

        Assert.Equal(["a1", "a2", "a3"], voice.TranscribedAttachmentIds);
        Assert.Equal("first\n\nsecond\n\nthird", vm.PromptText); // each a paragraph
        Assert.Equal(Strings.Get("action.speechToText.done"), vm.HintText);
    }

    [Fact]
    public async Task SpeechToText_OrdersByCreatedAt_NotCollectionOrder()
    {
        // Review MINOR-2: the collection order wobbles (AddAttachment inserts at 0;
        // the API list can arrive newest-first) — CreatedAt is the stable identity,
        // so the transcript paragraphs must follow CreatedAt, never list order.
        Strings.Load("en");
        var attachments = new FakeAttachmentApi();
        var baseTime = DateTimeOffset.UnixEpoch.AddHours(12);
        attachments.Items.Add(new AttachmentDto("a3", "audio", baseTime.AddMinutes(2), 10, "record"));
        attachments.Items.Add(new AttachmentDto("a2", "audio", baseTime.AddMinutes(1), 10, "record"));
        attachments.Items.Add(new AttachmentDto("a1", "audio", baseTime, 10, "record")); // list = newest-first
        var voice = new FakeVoiceApi();
        // FIFO pairs with the CALL order — enqueue in the expected CreatedAt call order
        // (a1 first); a list-order implementation would dequeue these mismatched.
        voice.AttachmentTranscripts.Enqueue(new VoiceTranscriptDto("first", "en", 1.0));
        voice.AttachmentTranscripts.Enqueue(new VoiceTranscriptDto("second", "en", 1.0));
        voice.AttachmentTranscripts.Enqueue(new VoiceTranscriptDto("third", "en", 1.0));
        var vm = Build(new FakeFlyout(), attachments: attachments, voice: voice);
        await vm.RefreshAttachmentsAsync();

        await vm.SpeechToTextCommand.ExecuteAsync(null);

        Assert.Equal(["a1", "a2", "a3"], voice.TranscribedAttachmentIds); // CreatedAt order
        Assert.Equal("first\n\nsecond\n\nthird", vm.PromptText);
    }

    [Fact]
    public async Task SpeechToText_KeepsExistingPromptText_AppendSemantics()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi();
        attachments.Items.Add(new AttachmentDto("a1", "audio", DateTimeOffset.UnixEpoch, 10, "record"));
        var voice = new FakeVoiceApi();
        voice.AttachmentTranscripts.Enqueue(new VoiceTranscriptDto("spoken words", "en", 1.0));
        var vm = Build(new FakeFlyout(), attachments: attachments, voice: voice);
        vm.PromptText = "before";
        await vm.RefreshAttachmentsAsync();

        await vm.SpeechToTextCommand.ExecuteAsync(null);

        Assert.Equal("before\n\nspoken words", vm.PromptText);
    }

    [Fact]
    public async Task SpeechToText_EmptyTranscript_HonestHint_NoPromptChange()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi();
        attachments.Items.Add(new AttachmentDto("a1", "audio", DateTimeOffset.UnixEpoch, 10, "record"));
        var voice = new FakeVoiceApi();
        voice.AttachmentTranscripts.Enqueue(new VoiceTranscriptDto("   ", "en", 1.0));
        var vm = Build(new FakeFlyout(), attachments: attachments, voice: voice);
        await vm.RefreshAttachmentsAsync();

        await vm.SpeechToTextCommand.ExecuteAsync(null);

        Assert.Equal("", vm.PromptText);
        Assert.Equal(Strings.Get("action.speechToText.empty"), vm.HintText);
    }

    /// <summary>
    /// §6.5 honesty split (2026-12-25 live-report symptom 3): every attached audio came
    /// from a SILENT capture — the hint must say "captured silence — check your
    /// microphone", never the misleading "No speech detected in the attachment(s)".
    /// </summary>
    [Fact]
    public async Task SpeechToText_AllSilentAttachments_ShowsTheSilenceHint()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi();
        attachments.Items.Add(new AttachmentDto("a1", "audio", DateTimeOffset.UnixEpoch, 10, "record"));
        attachments.Items.Add(new AttachmentDto("a2", "audio", DateTimeOffset.UnixEpoch.AddMinutes(1), 10, "cache-pick"));
        var voice = new FakeVoiceApi();
        voice.AttachmentTranscripts.Enqueue(new VoiceTranscriptDto("", "en", 2.0, Silent: true));
        voice.AttachmentTranscripts.Enqueue(new VoiceTranscriptDto("", "en", 3.0, Silent: true));
        var vm = Build(new FakeFlyout(), attachments: attachments, voice: voice);
        await vm.RefreshAttachmentsAsync();

        await vm.SpeechToTextCommand.ExecuteAsync(null);

        Assert.Equal(["a1", "a2"], voice.TranscribedAttachmentIds);
        Assert.Equal("", vm.PromptText);
        Assert.Equal(Strings.Get("action.speechToText.silence"), vm.HintText);
        Assert.NotEqual(Strings.Get("action.speechToText.empty"), vm.HintText);
    }

    /// <summary>
    /// Mixed batch: a silent attachment must not sink the audible ones — its transcript
    /// is skipped, the audible paragraph still lands, and the hint stays the success
    /// one (the common single-silent-attachment case can never produce paragraphs).
    /// </summary>
    [Fact]
    public async Task SpeechToText_MixedBatch_SilentSkipped_AudibleAppended()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi();
        attachments.Items.Add(new AttachmentDto("a1", "audio", DateTimeOffset.UnixEpoch, 10, "record"));
        attachments.Items.Add(new AttachmentDto("a2", "audio", DateTimeOffset.UnixEpoch.AddMinutes(1), 10, "record"));
        var voice = new FakeVoiceApi();
        voice.AttachmentTranscripts.Enqueue(new VoiceTranscriptDto("", "en", 2.0, Silent: true)); // a1 silent
        voice.AttachmentTranscripts.Enqueue(new VoiceTranscriptDto("audible words", "en", 3.0));    // a2 fine
        var vm = Build(new FakeFlyout(), attachments: attachments, voice: voice);
        await vm.RefreshAttachmentsAsync();

        await vm.SpeechToTextCommand.ExecuteAsync(null);

        Assert.Equal(["a1", "a2"], voice.TranscribedAttachmentIds);
        Assert.Equal("audible words", vm.PromptText);
        Assert.Equal(Strings.Get("action.speechToText.done"), vm.HintText);
    }

    [Fact]
    public async Task SpeechToText_FailedLeg_AbortsTheBatch_NoHalfPrompt()
    {
        Strings.Load("en");
        var attachments = new FakeAttachmentApi();
        attachments.Items.Add(new AttachmentDto("a1", "audio", DateTimeOffset.UnixEpoch, 10, "record"));
        attachments.Items.Add(new AttachmentDto("a2", "audio", DateTimeOffset.UnixEpoch, 10, "record"));
        var voice = new FakeVoiceApi { TranscribeStatus = 503 };
        var vm = Build(new FakeFlyout(), attachments: attachments, voice: voice);
        await vm.RefreshAttachmentsAsync();

        await vm.SpeechToTextCommand.ExecuteAsync(null);

        Assert.Equal("", vm.PromptText); // one honest state, no half-prompts
        Assert.Single(voice.TranscribedAttachmentIds); // stopped at the failed leg
        Assert.Contains("sidecar failed", vm.HintText); // the backend's message surfaces
        Assert.False(vm.IsTranscribing);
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
            // window controls renamed in the §5.1 redesign — Wave 13 (2027-01-02)
            // REVIVED "tooltip.minimize": the ✕ button minimizes to the taskbar
            // again (Teams-style), so the key is live once more and leaves this list.
            "toggle.maximized", "tooltip.close", "button.send",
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

    private static WidgetViewModel Build(
        FakeFlyout flyout,
        FakeAttachmentApi attachments,
        FakeVoiceApi? voice = null)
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
            new UnusedActionsApi(),
            voice ?? new FakeVoiceApi(),
            new CancelledRegionSelector());
        // Headless: apply async pushes synchronously (no Avalonia dispatcher running).
        vm.UiInvoke = static action => action();
        return vm;
    }

    /// <summary>Voice tests never touch the ✂ Partial flow — a selector that always
    /// cancels keeps the contract honest (null → no capture, windows already restored).</summary>
    private sealed class CancelledRegionSelector : IRegionSelector
    {
        public Task<RegionSelection?> SelectAsync() => Task.FromResult<RegionSelection?>(null);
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

        public Task<AttachmentDto> TakePartialScreenshotAsync(
            int x, int y, int width, int height, CancellationToken ct = default) =>
            throw new NotSupportedException(); // voice tests never touch the ✂ Partial flow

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

        public Task SpeakAsync(string input, CancellationToken ct = default) =>
            throw new NotSupportedException();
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

    private sealed class UnreachableStateApi : IStateApiClient
    {
        public Task<StateSnapshotDto> GetStateAsync(CancellationToken ct = default) =>
            throw new NotSupportedException("the recording tests do not poll /api/state");
    }

    private sealed class NullClipboard : IClipboardService
    {
        public Task<string?> GetTextAsync() => Task.FromResult<string?>(null);
    }

    /// <summary>
    /// Fake Talk/STT client (Wave 10): scriptable start/stop/transcribe outcomes so the
    /// VM tests drive the honest branches (409 conflicts, empty transcripts, multi-item
    /// attachment order) without a sidecar.
    /// </summary>
    private sealed class FakeVoiceApi : IVoiceApiClient
    {
        /// <summary>Queue of stop-recording transcripts (FIFO); default when empty.</summary>
        public Queue<VoiceTranscriptDto> StopTranscripts { get; } = [];

        /// <summary>Queue of attachment-transcription transcripts (FIFO), consumed in
        /// the order the VM calls TranscribeAttachmentAsync.</summary>
        public Queue<VoiceTranscriptDto> AttachmentTranscripts { get; } = [];

        public List<string> TranscribedAttachmentIds { get; } = [];

        public int StartCalls { get; private set; }
        public int StopCalls { get; private set; }

        public bool Recording { get; set; }
        public double Elapsed { get; set; }

        /// <summary>Status code the start call throws as (0 = success).</summary>
        public int StartStatus { get; set; }

        /// <summary>Status code the stop call throws as (0 = success).</summary>
        public int StopStatus { get; set; }

        /// <summary>Status code the attachment transcribe call throws as (0 = success).</summary>
        public int TranscribeStatus { get; set; }

        public Task<VoiceRecordStartDto> StartRecordingAsync(CancellationToken ct = default)
        {
            StartCalls++;
            if (StartStatus != 0)
                throw new ApiException(StartStatus, "mic owner conflict");
            Recording = true;
            return Task.FromResult(new VoiceRecordStartDto(true, 120, false));
        }

        public Task<VoiceTranscriptDto> StopRecordingAsync(CancellationToken ct = default)
        {
            StopCalls++;
            Recording = false;
            if (StopStatus != 0)
                throw new ApiException(StopStatus, "no recording in progress");
            var transcript = StopTranscripts.Count > 0
                ? StopTranscripts.Dequeue()
                : new VoiceTranscriptDto("fake talk transcript", "en", 1.0);
            return Task.FromResult(transcript);
        }

        /// <summary>Live STT text the backend would report while recording.</summary>
        public string LiveCommitted { get; set; } = "";
        public string LiveDraft { get; set; } = "";

        /// <summary>Shared voice language the backend reports / last PUT value.</summary>
        public string BackendLanguage { get; set; } = "en";
        public List<string> LanguagePuts { get; } = [];
        public bool LanguagePutFails { get; set; }

        public Task<VoiceStateDto> GetStateAsync(CancellationToken ct = default) =>
            Task.FromResult(new VoiceStateDto(Recording, false, Elapsed, 0, BackendVoice, BackendLanguage,
                LiveCommitted, LiveDraft, 1));

        public string BackendVoice { get; set; } = "nina";
        public List<string> VoicePuts { get; } = [];
        public bool VoicePutFails { get; set; }

        public Task SetVoiceNameAsync(string voice, CancellationToken ct = default)
        {
            if (VoicePutFails)
                throw new ApiException(400, "unsupported voiceName");
            VoicePuts.Add(voice);
            BackendVoice = voice;
            return Task.CompletedTask;
        }

        public Task SetVoiceLanguageAsync(string language, CancellationToken ct = default)
        {
            if (LanguagePutFails)
                throw new ApiException(503, "backend down");
            LanguagePuts.Add(language);
            BackendLanguage = language;
            return Task.CompletedTask;
        }

        public Task<VoiceTranscriptDto> TranscribeAttachmentAsync(
            string attachmentId, CancellationToken ct = default)
        {
            TranscribedAttachmentIds.Add(attachmentId);
            if (TranscribeStatus != 0)
                throw new ApiException(TranscribeStatus, "sidecar failed");
            var transcript = AttachmentTranscripts.Count > 0
                ? AttachmentTranscripts.Dequeue()
                : new VoiceTranscriptDto($"transcript of {attachmentId}", "en", 1.0);
            return Task.FromResult(transcript);
        }
    }
}