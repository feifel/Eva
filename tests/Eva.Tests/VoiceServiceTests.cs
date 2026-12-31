using System.Text;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Audio;
using Eva.Backend.Services.Voice;

namespace Eva.Tests;

/// <summary>
/// Talk-flow unit tests (§5.2): start/stop semantics, the 120 s cap wiring,
/// double-start/conflict errors, RAM-only audio, and Read-aloud orchestration
/// (`/api/voice/speak`) — fake sidecar + spy capture, no processes, no network.
/// </summary>
public sealed class VoiceServiceTests
{
    private static VoiceService MakeService(
        IMicrophoneCapture capture,
        FakeSidecarStub stub,
        IAudioPlayback? playback = null,
        VoiceSidecarOptions? options = null,
        VoiceSttOptions? sttOptions = null)
    {
        var host = new StubVoiceSidecarHost();
        var client = new VoiceSidecarClient(_ => Task.FromResult(StubVoiceSidecarHost.FixedUrl), stub);
        return new VoiceService(capture, host, client,
            playback ?? new NoAudioPlayback(),
            options ?? DefaultOptions(),
            sttOptions ?? new VoiceSttOptions { Engine = "nemotron" }, // legacy engine: keeps auto detection (no live relay)
            Microsoft.Extensions.Logging.Abstractions.NullLogger<VoiceService>.Instance);
    }

    private static VoiceSidecarOptions DefaultOptions() => new()
    {
        PythonPath = "/usr/bin/python3",
        AppPath = "/app.py",
    };

    // -- Talk flow ----------------------------------------------------------------

    [Fact]
    public async Task Start_Records_IsRecording_True()
    {
        var capture = new SpyMicrophoneCapture();
        var service = MakeService(capture, new FakeSidecarStub());

        Assert.False(service.IsRecording);
        await service.StartRecordingAsync();
        Assert.True(service.IsRecording);
        Assert.Equal(1, capture.StartCalls);
    }

    [Fact]
    public async Task Start_AlreadyRecording_Throws_ForConflictMapping()
    {
        var capture = new SpyMicrophoneCapture();
        var service = MakeService(capture, new FakeSidecarStub());

        await service.StartRecordingAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartRecordingAsync());
    }

    [Fact]
    public async Task Talk_NeverIncludesSystemAudio()
    {
        var capture = new SpyMicrophoneCapture();
        await MakeService(capture, new FakeSidecarStub()).StartRecordingAsync();

        Assert.False(capture.LastOptions!.IncludeSystemAudio);
    }

    [Fact]
    public async Task Start_Passes120sCapAnd16kMonoOptions()
    {
        var capture = new SpyMicrophoneCapture();
        var service = MakeService(capture, new FakeSidecarStub());

        await service.StartRecordingAsync();

        Assert.NotNull(capture.LastOptions);
        Assert.Equal(TimeSpan.FromSeconds(120), capture.LastOptions!.MaxDuration); // §5.2 cap
        Assert.Equal(16000, capture.LastOptions.SampleRateHz);
        Assert.Equal(1, capture.LastOptions.Channels);
    }

    [Fact]
    public async Task Stop_WithoutStart_Throws()
    {
        var capture = new SpyMicrophoneCapture();
        var service = MakeService(capture, new FakeSidecarStub());

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StopRecordingAsync());
    }

    [Fact]
    public async Task Stop_TranscribesViaSidecar_ReturnsContractResult()
    {
        var capture = new SpyMicrophoneCapture();
        var stub = new FakeSidecarStub();
        var service = MakeService(capture, stub);

        await service.StartRecordingAsync();
        var result = await service.StopRecordingAsync();

        Assert.Equal("fake sidecar transcript", result.Text);
        Assert.Equal("auto", result.Language); // STT default (Wave 1 addendum): engine detection
        Assert.Equal(1.23, result.DurationSeconds);
        Assert.False(result.Silent); // an audible capture is never flagged
        Assert.False(service.IsRecording);

        // The captured WAV actually reached the sidecar (multipart body contains it).
        var body = Assert.Single(stub.RequestBodies);
        Assert.Contains(capture.LastWav!, body);
    }

    // -- §6.5 honesty upgrade (2026-12-25 live-test report): silent captures --------------

    /// <summary>
    /// The live-report failure: the mic was fine, the DEFAULT SOURCE was a dead device —
    /// every capture was silence and the widget said the misleading "No speech detected".
    /// The energy gate must flag the silence and skip the STT call entirely.
    /// </summary>
    [Fact]
    public async Task Stop_SilentCapture_ReportsSilence_NeverCallsTheSidecar()
    {
        var capture = new SpyMicrophoneCapture(silent: true);
        var stub = new FakeSidecarStub();
        var service = MakeService(capture, stub);

        await service.StartRecordingAsync();
        var result = await service.StopRecordingAsync();

        Assert.True(result.Silent);
        Assert.Equal(string.Empty, result.Text);
        Assert.Equal(0, stub.RequestCount); // STT skipped — the measurement WAS the answer
        Assert.False(service.IsRecording);
    }

    [Fact]
    public async Task TranscribeAudio_SilentWav_ReportsSilence_NeverCallsTheSidecar()
    {
        var stub = new FakeSidecarStub();
        var service = MakeService(new SpyMicrophoneCapture(), stub);
        var silentWav = FakeSidecarStub.BuildToneWav(16000, 0.5, amplitude: 0.0);

        var result = await service.TranscribeAudioAsync(silentWav, "de");

        Assert.True(result.Silent);
        Assert.Equal(string.Empty, result.Text);
        Assert.Equal("de", result.Language); // the requested language still echoes
        Assert.Equal(0, stub.RequestCount);
    }

    [Fact]
    public async Task TranscribeAudio_AudibleWav_UsesTheSidecar()
    {
        var stub = new FakeSidecarStub();
        var service = MakeService(new SpyMicrophoneCapture(), stub);
        var audibleWav = FakeSidecarStub.BuildToneWav(16000, 0.5); // 0.3-amplitude tone

        var result = await service.TranscribeAudioAsync(audibleWav, null);

        Assert.False(result.Silent);
        Assert.Equal("fake sidecar transcript", result.Text);
        Assert.Equal("auto", result.Language); // null → the STT default (auto detection)
        Assert.Equal(1, stub.RequestCount);
    }

    [Fact]
    public async Task Stop_UsesSttDefaultLanguage_WhenConfigured()
    {
        var capture = new SpyMicrophoneCapture();
        var stub = new FakeSidecarStub();
        // voice:stt:defaultLanguage=de → Talk without a per-recording pick uses it.
        var service = MakeService(capture, stub,
            sttOptions: new VoiceSttOptions { DefaultLanguage = "de" });

        await service.StartRecordingAsync();
        var result = await service.StopRecordingAsync();

        // The stub echoes the language it received — proof of what reached the sidecar.
        Assert.Equal("de", result.Language);
    }

    [Fact]
    public async Task Stop_SharedTtsDefault_DoesNotLeakIntoStt()
    {
        var capture = new SpyMicrophoneCapture();
        var stub = new FakeSidecarStub();
        // The shared (TTS) default is "de" but the STT default is auto: Talk
        // must send "auto" — the two defaults are independent since Wave 1.
        var service = MakeService(capture, stub,
            options: DefaultOptions() with { DefaultLanguage = "de" });

        await service.StartRecordingAsync();
        var result = await service.StopRecordingAsync();

        Assert.Equal("auto", result.Language); // not "de" — no TTS-default leak
    }

    [Fact]
    public void SttDefaultLanguage_DefaultsToAuto_AndIsIndependentOfTtsDefault()
    {
        var service = MakeService(new SpyMicrophoneCapture(), new FakeSidecarStub());
        Assert.Equal("auto", service.SttDefaultLanguage);
        Assert.Equal("de", service.DefaultLanguage); // TTS default: Wave-4 (2026-12-25, §16)
    }

    /// <summary>
    /// m10 (§6.5 "configurable"): the language picked at record/start is the language
    /// the transcription uses — not the config default.
    /// </summary>
    [Fact]
    public async Task Start_WithPerRecordingLanguage_StopForwardsItToSidecar()
    {
        var capture = new SpyMicrophoneCapture();
        var stub = new FakeSidecarStub();
        var service = MakeService(capture, stub, options: DefaultOptions() with { DefaultLanguage = "en" });

        await service.StartRecordingAsync("de");
        var result = await service.StopRecordingAsync();

        Assert.Equal("de", result.Language); // the stub echoes the requested language
        var body = Encoding.UTF8.GetString(Assert.Single(stub.RequestBodies));
        Assert.Contains("de", body);
    }

    [Fact]
    public async Task Start_UnsupportedLanguage_Throws_BeforeArmingCapture()
    {
        var capture = new SpyMicrophoneCapture();
        var service = MakeService(capture, new FakeSidecarStub());

        await Assert.ThrowsAsync<ArgumentException>(() => service.StartRecordingAsync("fr"));
        Assert.Equal(0, capture.StartCalls); // validation runs before the capture starts
    }

    // -- watchdog data-loss regression (review round M1) --------------------------------

    /// <summary>
    /// M1: after the provider's 120 s watchdog fires, <c>IsRecording</c> flips to false
    /// but the captured buffer is STILL retrievable (IMicrophoneCapture contract,
    /// IAudioCaptureProvider.cs). Stopping must not pre-check IsRecording (409 + data
    /// loss) — the service tracks its own armed-state flag instead.
    /// </summary>
    [Fact]
    public async Task Stop_AfterWatchdogFired_StillReturnsBuffer_StopCalledOnce()
    {
        var capture = new WatchdogStateMicrophoneCapture();
        var stub = new FakeSidecarStub();
        var service = MakeService(capture, stub);

        await service.StartRecordingAsync();
        capture.FireWatchdog(); // mirrors ExternalMicrophoneCapture post-watchdog state
        Assert.False(capture.IsRecording); // …but the buffer is still there

        var result = await service.StopRecordingAsync(); // must NOT throw / 409

        Assert.Equal("fake sidecar transcript", result.Text);
        Assert.Equal(1, capture.StopCalls); // exactly one provider stop
        Assert.Equal(1, capture.StartCalls);
    }

    // -- Read-aloud (/api/voice/speak) ----------------------------------------------

    [Fact]
    public async Task Speak_PlayFalse_ReturnsWavBytesWithoutPlayback()
    {
        var capture = new SpyMicrophoneCapture();
        var stub = new FakeSidecarStub();
        var service = MakeService(capture, stub);

        var outcome = await service.SpeakAsync("Hello Eva.", null, null, null, play: false);

        Assert.False(outcome.Spoken);
        Assert.Equal(FakeSidecarStub.FakeWav, outcome.Wav);
        Assert.Equal("nina", outcome.Voice);   // default voice (§6.5)
        Assert.Equal("de", outcome.Language);  // default language (Wave-4, 2026-12-25, §16)
        Assert.Equal(24000, outcome.SampleRateHz);
        Assert.True(outcome.DurationSeconds is > 0); // 0.1 s tone ≈ 0.1
    }

    [Fact]
    public async Task Speak_PlayTrue_NoPlayer_AvailableThrows503_AndCleansTempFile()
    {
        var capture = new SpyMicrophoneCapture();
        var service = MakeService(capture, new FakeSidecarStub()); // NoAudioPlayback → null player

        var before = Directory.GetFiles(Path.GetTempPath(), "eva-speak-*.wav");
        await Assert.ThrowsAsync<VoiceSidecarException>(
            () => service.SpeakAsync("Hello.", null, null, null, play: true));
        var after = Directory.GetFiles(Path.GetTempPath(), "eva-speak-*.wav");

        Assert.Equal(before.Length, after.Length); // temp WAV deleted on the failure path
    }

    [Fact]
    public async Task Speak_ExplicitVoiceLanguageAreForwarded()
    {
        var capture = new SpyMicrophoneCapture();
        var stub = new FakeSidecarStub();
        var service = MakeService(capture, stub);

        var outcome = await service.SpeakAsync("Guten Tag.", "omar", "de", 1.0, play: false);

        Assert.Equal("omar", outcome.Voice);
        Assert.Equal("de", outcome.Language);
    }

    // -- validation (§6.5 contract parity) ------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ValidateSpeakInput_EmptyInput_Throws(string? input) =>
        Assert.Throws<ArgumentException>(() => VoiceService.ValidateSpeakInput(input!, null, null, null));

    [Theory]
    [InlineData("nina")]
    [InlineData("omar")]
    [InlineData("BOB")] // case-insensitive
    public void ValidateSpeakInput_KnownVoices_Pass(string voice) =>
        VoiceService.ValidateSpeakInput("hi", voice, null, null);

    [Fact]
    public void ValidateSpeakInput_UnknownVoice_Throws() =>
        Assert.Throws<ArgumentException>(() => VoiceService.ValidateSpeakInput("hi", "nope", null, null));

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("auto")] // Wave 1: STT language detection (Nemotron language-ID)
    public void ValidateLanguage_Supported_Pass(string language) =>
        VoiceService.ValidateLanguage(language);

    [Fact]
    public void ValidateLanguage_Unsupported_Throws() =>
        Assert.Throws<ArgumentException>(() => VoiceService.ValidateLanguage("fr"));

    [Fact]
    public void ValidateSpeakInput_RejectsAuto_TtsSpeaksConcreteLanguagesOnly() =>
        // "auto" is an STT-only concept — TTS always voices a concrete language.
        Assert.Throws<ArgumentException>(() =>
            VoiceService.ValidateSpeakInput("hi", null, "auto", null));

    [Theory]
    [InlineData(0.5)]
    [InlineData(1.0)]
    [InlineData(2.0)]
    public void ValidateSpeakInput_SpeedRange_Passes(double speed) =>
        VoiceService.ValidateSpeakInput("hi", null, null, speed);

    [Theory]
    [InlineData(0.4)]
    [InlineData(2.1)]
    public void ValidateSpeakInput_SpeedOutOfRange_Throws(double speed) =>
        Assert.Throws<ArgumentException>(() => VoiceService.ValidateSpeakInput("hi", null, null, speed));

    // -- WAV duration helper ----------------------------------------------------------

    [Fact]
    public void EstimateWavDuration_ParsesHeader()
    {
        var wav = WavWriter.BuildWav(new byte[24000 * 2], 24000, 1); // 1 s @ 24 kHz mono 16-bit
        Assert.Equal(1.0, VoiceService.EstimateWavDurationSeconds(wav), precision: 3);
    }

    /// <summary>
    /// IMicrophoneCapture fake in the POST-watchdog state: IsRecording false, yet
    /// StopAsync still hands back the assembled buffer (the contract the real
    /// ExternalMicrophoneCapture keeps after its max-duration watchdog fired).
    /// </summary>
    private sealed class WatchdogStateMicrophoneCapture : IMicrophoneCapture
    {
        public int StartCalls { get; private set; }
        public int StopCalls { get; private set; }

        private bool _started;
        private bool _watchdogFired;

        public bool IsRecording => _started && !_watchdogFired;
        public TimeSpan Elapsed => TimeSpan.Zero;
        public float PeakLevel => 0f;

        /// <summary>Mirrors what the provider does when MaxDuration expires.</summary>
        public void FireWatchdog() => _watchdogFired = true;

        public Task StartAsync(MicrophoneCaptureOptions? options = null, CancellationToken ct = default)
        {
            if (IsRecording) throw new InvalidOperationException("already recording");
            _started = true;
            _watchdogFired = false;
            StartCalls++;
            return Task.CompletedTask;
        }

        public Task<MicrophoneCaptureResult> StopAsync(CancellationToken ct = default)
        {
            StopCalls++;
            if (!_started) throw new InvalidOperationException("not recording");
            _started = false;
            var wav = FakeSidecarStub.BuildToneWav(16000, 1.0);
            return Task.FromResult(new MicrophoneCaptureResult(wav, 16000, 1, TimeSpan.FromSeconds(1.0)));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>IMicrophoneCapture spy: records options, returns a canned WAV.</summary>
    private sealed class SpyMicrophoneCapture : IMicrophoneCapture
    {
        private readonly bool _silent;

        public SpyMicrophoneCapture(bool silent = false) => _silent = silent;

        public MicrophoneCaptureOptions? LastOptions { get; private set; }

        /// <summary>Snapshot taken at stop time — VoiceService clears the live buffer
        /// after transcription (§9 RAM-only hygiene), so assertions need the original
        /// bytes, not the (zeroed) array instance it returned.</summary>
        public byte[]? LastWav { get; private set; }
        public int StartCalls { get; private set; }
        private bool _recording;

        public bool IsRecording => _recording;
        public TimeSpan Elapsed => TimeSpan.Zero;
        public float PeakLevel => _recording ? 0.5f : 0f;

        public Task StartAsync(MicrophoneCaptureOptions? options = null, CancellationToken ct = default)
        {
            if (_recording) throw new InvalidOperationException("already recording");
            LastOptions = options;
            StartCalls++;
            _recording = true;
            return Task.CompletedTask;
        }

        public Task<MicrophoneCaptureResult> StopAsync(CancellationToken ct = default)
        {
            if (!_recording) throw new InvalidOperationException("not recording");
            _recording = false;
            // silent → a digital-silence WAV (the muted-mic live-report shape);
            // audible → the 0.3-amplitude tone (non-silent by the §6.5 gate).
            var wav = FakeSidecarStub.BuildToneWav(16000, 0.5, _silent ? 0.0 : 0.3);
            LastWav = (byte[])wav.Clone(); // keep the original — the caller clears its buffer
            return Task.FromResult(new MicrophoneCaptureResult(wav, 16000, 1, TimeSpan.FromSeconds(0.5)));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}