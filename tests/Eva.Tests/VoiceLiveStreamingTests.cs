using System.Threading.Channels;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Audio;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Voice;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Tests;

/// <summary>
/// 2026-12-31: shared voice language (STT + TTS from ONE setting, per-language default
/// voice, runtime change) and the live-STT relay (blocks → fake sidecar socket →
/// partial/commit → final → Talk transcript; batch fallback when streaming is
/// unavailable). Fake sidecar + fake socket — no process, no network (§13).
/// </summary>
public sealed class VoiceLiveStreamingTests
{
    // -- shared language setting ---------------------------------------------------------

    [Theory]
    [InlineData("de", "de")]
    [InlineData(" EN ", "en")]
    [InlineData("auto", null)]
    [InlineData("fr", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Normalize_AcceptsOnlyEnAndDe(string? input, string? expected) =>
        Assert.Equal(expected, VoiceLanguageSetting.Normalize(input));

    [Fact]
    public void Bind_DefaultsToEnglish_AndReadsConfig()
    {
        Assert.Equal("en", VoiceLanguageSetting.Bind(new ConfigurationBuilder().Build()).Current);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["voice:language"] = "de" }).Build();
        Assert.Equal("de", VoiceLanguageSetting.Bind(config).Current);
    }

    [Fact]
    public void TryApply_IgnoresInvalid_AppliesValid()
    {
        var setting = new VoiceLanguageSetting("de");
        Assert.False(setting.TryApply("klingon"));
        Assert.Equal("de", setting.Current);
        Assert.True(setting.TryApply("en"));
        Assert.Equal("en", setting.Current);
    }

    [Theory]
    [InlineData(null, "tinyasr", "de", "de")]        // shared wins when nothing explicit
    [InlineData("en", "tinyasr", "de", "en")]        // explicit per-request wins
    [InlineData("auto", "tinyasr", "de", "de")]      // tinyasr has no auto -> shared language
    [InlineData("auto", "nemotron", "de", "auto")]   // nemotron keeps real detection
    [InlineData("auto", "whisper", "en", "auto")]
    [InlineData(" DE ", "nemotron", "en", "de")]
    public void ResolveStt_Rules(string? requested, string engine, string shared, string expected) =>
        Assert.Equal(expected, VoiceLanguageSetting.ResolveStt(
            requested, new VoiceSttOptions { Engine = engine }, new VoiceLanguageSetting(shared)));

    [Fact]
    public async Task Speak_UsesSharedLanguage_VoiceIsNinaUnlessChosen_ChangingLive()
    {
        var shared = new VoiceLanguageSetting("en");
        var voice = new VoiceNameSetting();
        var service = MakeService(new FakeSidecarStub(), shared, voiceName: voice);

        var en = await service.SpeakAsync("Hello", null, null, null, play: false);
        Assert.Equal(("nina", "en"), (en.Voice, en.Language));

        shared.TryApply("de"); // choosing Deutsch does NOT switch the voice
        var de = await service.SpeakAsync("Hallo", null, null, null, play: false);
        Assert.Equal(("nina", "de"), (de.Voice, de.Language));

        Assert.True(voice.TryApply("omar")); // explicit voice setting wins
        Assert.Equal("omar", (await service.SpeakAsync("Hallo", null, null, null, play: false)).Voice);
        Assert.Equal("omar", service.DefaultVoice);

        // an explicit per-request voice still wins over the setting
        var explicitOut = await service.SpeakAsync("Hallo", "jon", "de", null, play: false);
        Assert.Equal(("jon", "de"), (explicitOut.Voice, explicitOut.Language));

        Assert.True(voice.TryApply(""));  // blank = unset -> default again
        Assert.Equal("nina", service.DefaultVoice);
        Assert.False(voice.TryApply("darth"));
    }

    [Theory]
    [InlineData("Omar", "omar")]
    [InlineData(" nina ", "nina")]
    [InlineData("darth", null)]
    [InlineData("", null)]
    public void VoiceName_Normalize_AcceptsOnlyKnownVoices(string input, string? expected) =>
        Assert.Equal(expected, VoiceNameSetting.Normalize(input));

    [Fact]
    public async Task ConfiguredVoice_BeatsPerLanguageDefault()
    {
        var service = MakeService(new FakeSidecarStub(), new VoiceLanguageSetting("de"),
            options: Options() with { ConfiguredVoice = "sofia" });
        Assert.Equal("sofia", (await service.SpeakAsync("Hallo", null, null, null, play: false)).Voice);
    }

    // -- live streaming ------------------------------------------------------------------

    [Fact]
    public async Task Talk_Live_StreamsBlocks_ExposesLiveText_AndReturnsFinal()
    {
        var socket = new FakeLiveSocket();
        var hub = new EvaEventHub();
        var events = hub.Subscribe();
        var stub = new FakeSidecarStub();
        var capture = new PushingCapture(blocks: 10, bytesPerBlock: 3200); // 10 x 100 ms
        var service = MakeService(stub, new VoiceLanguageSetting("de"), capture, socket, hub: hub);

        await service.StartRecordingAsync();
        capture.PushAll();
        await socket.WaitForBytesAsync(10 * 3200);

        // partial text is visible live (state) while still recording
        await WaitUntilAsync(() => service.LiveText.Version >= 1);
        Assert.True(service.LiveText.Draft.Length > 0 || service.LiveText.Committed.Length > 0);

        var result = await service.StopRecordingAsync();

        Assert.Equal("Hallo Welt", result.Text);
        Assert.Equal("de", result.Language);
        Assert.Equal(0, stub.RequestCount); // no batch upload happened
        Assert.Equal("de", socket.StartLanguage);
        Assert.True(socket.FinishSent);
        // frames were coalesced to >= 160 ms (5120 bytes) except the tail, always even-sized
        Assert.All(socket.AudioFrames.SkipLast(1), f => Assert.True(f >= LiveTranscriptionRelay.MinBlockBytes));
        Assert.All(socket.AudioFrames, f => Assert.Equal(0, f % 2));
        // SSE voice-partial events were published
        var sawPartial = false;
        while (events.Reader.TryRead(out var frame))
            sawPartial |= frame.Contains("voice-partial");
        Assert.True(sawPartial);
        Assert.Equal(LiveTranscriptSnapshot.Empty, service.LiveText);
    }

    [Fact]
    public async Task Talk_StreamingUnsupported_FallsBackToBatch()
    {
        var stub = new FakeSidecarStub();
        var capture = new PushingCapture(5, 3200);
        var service = MakeService(stub, new VoiceLanguageSetting("de"), capture,
            socketFactory: (_, _) => throw new VoiceSidecarException(501, "no streaming"));

        await service.StartRecordingAsync();
        capture.PushAll();
        var result = await service.StopRecordingAsync();

        Assert.Equal("fake sidecar transcript", result.Text); // batch path
        Assert.Equal(1, stub.RequestCount);
    }

    [Fact]
    public async Task Talk_LiveDroppedMidway_FallsBackToBatch()
    {
        var socket = new FakeLiveSocket { DropAfterBytes = 6400 };
        var stub = new FakeSidecarStub();
        var capture = new PushingCapture(20, 3200);
        var service = MakeService(stub, new VoiceLanguageSetting("de"), capture, socket);

        await service.StartRecordingAsync();
        capture.PushAll();
        var result = await service.StopRecordingAsync();

        Assert.Equal("fake sidecar transcript", result.Text);
        Assert.Equal(1, stub.RequestCount);
    }

    [Fact]
    public async Task Talk_IncompleteRelay_FallsBackToBatch()
    {
        // The capture delivers a WAV of 1 s but pushes only 10 % through the tap.
        var socket = new FakeLiveSocket();
        var stub = new FakeSidecarStub();
        var capture = new PushingCapture(1, 3200) { WavSeconds = 1.0 };
        var service = MakeService(stub, new VoiceLanguageSetting("de"), capture, socket);

        await service.StartRecordingAsync();
        capture.PushAll();
        var result = await service.StopRecordingAsync();

        Assert.Equal("fake sidecar transcript", result.Text);
    }

    [Theory]
    [InlineData("nemotron")]
    [InlineData("whisper")]
    public async Task Talk_NonStreamingEngine_NeverOpensASocket(string engine)
    {
        var opened = 0;
        var capture = new PushingCapture(3, 3200);
        var service = MakeService(new FakeSidecarStub(), new VoiceLanguageSetting("de"), capture,
            stt: new VoiceSttOptions { Engine = engine },
            socketFactory: (_, _) => { opened++; throw new VoiceSidecarException(501, "n/a"); });

        await service.StartRecordingAsync();
        Assert.Null(capture.Options!.PcmBlockSink);
        capture.PushAll();
        await service.StopRecordingAsync();
        Assert.Equal(0, opened);
    }

    [Fact]
    public async Task Talk_StreamingDisabled_UsesBatchOnly()
    {
        var capture = new PushingCapture(3, 3200);
        var service = MakeService(new FakeSidecarStub(), new VoiceLanguageSetting("de"), capture,
            stt: new VoiceSttOptions { Streaming = false });
        await service.StartRecordingAsync();
        Assert.Null(capture.Options!.PcmBlockSink);
        await service.StopRecordingAsync();
    }

    [Fact]
    public async Task Talk_PerRecordingLanguage_WinsAndIsSentToTheSidecar()
    {
        var socket = new FakeLiveSocket();
        var capture = new PushingCapture(4, 3200);
        var service = MakeService(new FakeSidecarStub(), new VoiceLanguageSetting("de"), capture, socket);
        await service.StartRecordingAsync("en");
        capture.PushAll();
        var result = await service.StopRecordingAsync();
        Assert.Equal("en", socket.StartLanguage);
        Assert.Equal("en", result.Language);
    }

    // -- review fixes (2026-12-31) ---------------------------------------------------------

    [Fact]
    public async Task Talk_OpenHangs_FallsBackToBatchPromptly_NotAfterTheFinalTimeout()
    {
        var old = LiveTranscriptionRelay.OpenTimeout;
        LiveTranscriptionRelay.OpenTimeout = TimeSpan.FromMilliseconds(300);
        try
        {
            var stub = new FakeSidecarStub();
            var capture = new PushingCapture(5, 3200);
            var service = MakeService(stub, new VoiceLanguageSetting("de"), capture,
                socketFactory: async (_, ct) =>
                {
                    await Task.Delay(Timeout.Infinite, ct); // stuck connect / model download
                    return new FakeLiveSocket();
                });
            await service.StartRecordingAsync();
            capture.PushAll();
            await Task.Delay(600); // the open budget expires while still recording

            var watch = System.Diagnostics.Stopwatch.StartNew();
            var result = await service.StopRecordingAsync();

            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"stop took {watch.Elapsed}");
            Assert.Equal("fake sidecar transcript", result.Text);
            Assert.Equal(1, stub.RequestCount);
        }
        finally { LiveTranscriptionRelay.OpenTimeout = old; }
    }

    [Fact]
    public async Task Relay_CallerCancellation_Propagates_NotDisguisedAsTimeout()
    {
        var client = new VoiceSidecarClient(_ => Task.FromResult(new Uri("http://127.0.0.1:1")),
            new FakeSidecarStub(), liveSocketFactory: async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return new FakeLiveSocket();
            });
        await using var relay = new LiveTranscriptionRelay(client, "de", NullLogger.Instance);
        relay.Start();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => relay.CompleteAsync(0, cts.Token));
    }

    [Fact]
    public async Task Start_UnsupportedLanguage_IsRejectedBeforeCaptureStarts()
    {
        var capture = new PushingCapture(1, 3200);
        var service = MakeService(new FakeSidecarStub(), new VoiceLanguageSetting("de"), capture);
        await Assert.ThrowsAsync<ArgumentException>(() => service.StartRecordingAsync("fr"));
        Assert.False(capture.IsRecording);
    }

    [Fact]
    public async Task Relay_Versions_AreMonotonicAcrossRelays()
    {
        async Task<long> RunAsync()
        {
            var socket = new FakeLiveSocket();
            var client = new VoiceSidecarClient(_ => Task.FromResult(new Uri("http://127.0.0.1:1")),
                new FakeSidecarStub(), liveSocketFactory: (_, _) => Task.FromResult<ILiveSttSocket>(socket));
            await using var relay = new LiveTranscriptionRelay(client, "de", NullLogger.Instance);
            relay.Start();
            relay.Enqueue(new byte[6400]);
            await relay.CompleteAsync(6400, CancellationToken.None);
            return relay.Current.Version;
        }
        var first = await RunAsync();
        var second = await RunAsync();
        Assert.True(first > 0 && second > first);
    }

    [Fact]
    public async Task LiveSse_IsThrottled_FinalAlwaysPublished()
    {
        var hub = new EvaEventHub();
        var events = hub.Subscribe();
        var socket = new FakeLiveSocket();
        var capture = new PushingCapture(20, 6400);
        var service = MakeService(new FakeSidecarStub(), new VoiceLanguageSetting("de"), capture, socket, hub: hub);
        await service.StartRecordingAsync();
        capture.PushAll();
        await socket.WaitForBytesAsync(20 * 6400);
        await service.StopRecordingAsync();

        var frames = new List<string>();
        while (events.Reader.TryRead(out var f))
            if (f.Contains("voice-partial")) frames.Add(f);
        Assert.InRange(frames.Count, 1, 4); // <= 1 per 200 ms + the forced final/empty one
        Assert.Contains("\"committed\":\"\"", frames[^1]); // the empty snapshot closes the run
    }

    // -- relay unit ----------------------------------------------------------------------

    [Fact]
    public async Task Relay_OddByteBlocks_NeverSplitSamples()
    {
        var socket = new FakeLiveSocket();
        var client = new VoiceSidecarClient(_ => Task.FromResult(new Uri("http://127.0.0.1:1")),
            new FakeSidecarStub(), liveSocketFactory: (_, _) => Task.FromResult<ILiveSttSocket>(socket));
        await using var relay = new LiveTranscriptionRelay(client, "de", NullLogger.Instance);
        relay.Start();
        for (var i = 0; i < 5; i++)
            relay.Enqueue(new byte[3201]); // odd sizes (pipe reads can tear a sample)
        var result = await relay.CompleteAsync(5 * 3201 - 1, CancellationToken.None);
        Assert.NotNull(result);
        Assert.All(socket.AudioFrames, f => Assert.Equal(0, f % 2));
    }

    // -- fixtures ------------------------------------------------------------------------

    private static VoiceSidecarOptions Options() => new() { PythonPath = "/usr/bin/python3", AppPath = "/app.py" };

    private static VoiceService MakeService(
        FakeSidecarStub stub, VoiceLanguageSetting shared, PushingCapture? capture = null,
        FakeLiveSocket? socket = null,
        Func<Uri, CancellationToken, Task<ILiveSttSocket>>? socketFactory = null,
        EvaEventHub? hub = null, VoiceSidecarOptions? options = null, VoiceSttOptions? stt = null,
        VoiceNameSetting? voiceName = null)
    {
        socketFactory ??= (_, _) => Task.FromResult<ILiveSttSocket>(socket ?? new FakeLiveSocket());
        var client = new VoiceSidecarClient(
            _ => Task.FromResult(StubVoiceSidecarHost.FixedUrl), stub, liveSocketFactory: socketFactory);
        return new VoiceService(capture ?? new PushingCapture(1, 3200), new StubVoiceSidecarHost(), client,
            new NoAudioPlayback(), options ?? Options(), stt ?? new VoiceSttOptions(),
            NullLogger<VoiceService>.Instance, shared, hub, voiceName);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.True(condition(), "condition not reached in time");
    }

    /// <summary>Capture whose tap is fed by the test (a real mic would call it from its thread).</summary>
    private sealed class PushingCapture(int blocks, int bytesPerBlock) : IMicrophoneCapture
    {
        public MicrophoneCaptureOptions? Options { get; private set; }
        public double? WavSeconds { get; init; }
        private bool _recording;

        public bool IsRecording => _recording;
        public TimeSpan Elapsed => TimeSpan.Zero;
        public float PeakLevel => 0.5f;

        public Task StartAsync(MicrophoneCaptureOptions? options = null, CancellationToken ct = default)
        {
            Options = options;
            _recording = true;
            return Task.CompletedTask;
        }

        public void PushAll()
        {
            for (var i = 0; i < blocks; i++)
                Options?.PcmBlockSink?.Invoke(new byte[bytesPerBlock]);
        }

        public Task<MicrophoneCaptureResult> StopAsync(CancellationToken ct = default)
        {
            _recording = false;
            var seconds = WavSeconds ?? blocks * bytesPerBlock / 32000.0;
            var wav = FakeSidecarStub.BuildToneWav(16000, Math.Max(seconds, 0.1));
            return Task.FromResult(new MicrophoneCaptureResult(wav, 16000, 1, TimeSpan.FromSeconds(seconds)));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

}

/// <summary>In-memory live STT socket: scripted partial/commit/final replies.</summary>
internal sealed class FakeLiveSocket : ILiveSttSocket
{
    private readonly Channel<string?> _replies = Channel.CreateUnbounded<string?>();
    private long _bytes;
    private int _frames;

    public string? StartLanguage { get; private set; }
    public bool FinishSent { get; private set; }
    public List<int> AudioFrames { get; } = [];
    /// <summary>Close the socket (no further replies) once this many bytes arrived.</summary>
    public long? DropAfterBytes { get; init; }

    public Task SendTextAsync(string json, CancellationToken ct)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        switch (doc.RootElement.GetProperty("type").GetString())
        {
            case "start":
                StartLanguage = doc.RootElement.GetProperty("language").GetString();
                Reply("{\"type\":\"ready\",\"engine\":\"fake\",\"language\":\"" + StartLanguage + "\"}");
                break;
            case "finish":
                FinishSent = true;
                var seconds = Interlocked.Read(ref _bytes) / 32000.0;
                Reply("{\"type\":\"final\",\"text\":\"Hallo Welt\",\"language\":\"" + StartLanguage
                      + "\",\"duration_s\":" + seconds.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}");
                _replies.Writer.TryComplete();
                break;
        }
        return Task.CompletedTask;
    }

    public Task SendBinaryAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct)
    {
        lock (AudioFrames)
            AudioFrames.Add(pcm.Length);
        var total = Interlocked.Add(ref _bytes, pcm.Length);
        if (DropAfterBytes is { } drop && total >= drop)
        {
            _replies.Writer.TryComplete(); // sidecar vanished
            return Task.CompletedTask;
        }
        switch (Interlocked.Increment(ref _frames))
        {
            case 1: Reply("{\"type\":\"partial\",\"committed\":\"\",\"draft\":\"Hallo\"}"); break;
            case 2: Reply("{\"type\":\"commit\",\"committed\":\"Hallo\",\"draft\":\"\"}"); break;
            default: Reply("{\"type\":\"partial\",\"committed\":\"Hallo\",\"draft\":\"Welt\"}"); break;
        }
        return Task.CompletedTask;
    }

    public async Task<string?> ReceiveTextAsync(CancellationToken ct)
    {
        try { return await _replies.Reader.ReadAsync(ct); }
        catch (ChannelClosedException) { return null; }
    }

    public async Task WaitForBytesAsync(long expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Interlocked.Read(ref _bytes) < expected && DateTime.UtcNow < deadline)
            await Task.Delay(10);
    }

    private void Reply(string json) => _replies.Writer.TryWrite(json);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
