using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Audio;
using Eva.Backend.Services.Voice;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Tests;

/// <summary>
/// §6.5 streaming TTS (CR 2026-12-25, Wave 1): the client's chunked-WAV framing,
/// the VoiceService sentence-pipelined orchestration ("play N while synthesizing
/// N+1"), cancellation semantics and the API's additive <c>stream</c> flag.
/// Fake sidecar (FakeSidecarStub + GatedChunkStreamContent) — no processes, no
/// network, no audio devices (§13 MockProvider discipline).
/// </summary>
[Collection("eva-api")]
public sealed class VoiceStreamingTests
{
    private static VoiceSidecarOptions Options() => new()
    {
        PythonPath = "/usr/bin/python3",
        AppPath = "/app.py",
    };

    private static VoiceService MakeService(FakeSidecarStub stub, IAudioPlayback playback) =>
        new(new UnusedMicrophoneCapture(), new StubVoiceSidecarHost(),
            new VoiceSidecarClient(_ => Task.FromResult(StubVoiceSidecarHost.FixedUrl), stub),
            playback, Options(), new VoiceSttOptions(), NullLogger<VoiceService>.Instance);

    /// <summary>VoiceService with an explicit pre-buffer cushion (ms) — drives the
    /// Wave 2 continuous-stream path deterministically.</summary>
    private static VoiceService MakeServiceWithPrebuffer(
        FakeSidecarStub stub, IAudioPlayback playback, int prebufferMs)
    {
        var options = new VoiceSidecarOptions
        {
            PythonPath = "/usr/bin/python3",
            AppPath = "/app.py",
            PlaybackPrebufferMs = prebufferMs,
        };
        return new VoiceService(new UnusedMicrophoneCapture(), new StubVoiceSidecarHost(),
            new VoiceSidecarClient(_ => Task.FromResult(StubVoiceSidecarHost.FixedUrl), stub),
            playback, options, new VoiceSttOptions(), NullLogger<VoiceService>.Instance);
    }

    /// <summary>A sidecar stub whose /v1/audio/speech streaming response emits
    /// <paramref name="chunkCount"/> complete WAV chunks, each released only on
    /// demand — the test controls when sentence N+1 becomes available.</summary>
    private static (FakeSidecarStub Stub, GatedChunkStreamContent Content) GatedStreamingStub(int chunkCount)
    {
        var stub = new FakeSidecarStub();
        var content = new GatedChunkStreamContent(
            Enumerable.Range(0, chunkCount).Select(_ => FakeSidecarStub.FakeWav).ToArray());
        stub.AsyncResponder = (request, _, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            response.Headers.TryAddWithoutValidation("X-Sample-Rate", "24000");
            response.Headers.TryAddWithoutValidation("X-Eva-Stream", "1");
            return Task.FromResult(response);
        };
        return (stub, content);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException($"timed out waiting for: {what}");
            await Task.Delay(25);
        }
    }

    // -- client: chunked-WAV framing ----------------------------------------------

    [Fact]
    public async Task Client_StreamsChunkedWavs_EmitsEachChunkInOrder()
    {
        var (stub, content) = GatedStreamingStub(3);
        var client = new VoiceSidecarClient(_ => Task.FromResult(StubVoiceSidecarHost.FixedUrl), stub);
        var received = new List<byte[]>();

        var call = client.SpeakStreamAsync("a. b. c.", "nina", "en", 1.0,
            (chunk, _) => { received.Add(chunk); return Task.CompletedTask; });

        content.Release(0);
        content.Release(1);
        content.Release(2);
        await call;

        Assert.Equal(3, received.Count);
        Assert.All(received, chunk => Assert.Equal(FakeSidecarStub.FakeWav, chunk));
        // the request really opted into streaming
        var request = Assert.Single(stub.Requests);
        Assert.True(request.Headers.TryGetValues("X-Eva-Stream", out var values));
        Assert.Equal("1", Assert.Single(values));
    }

    [Fact]
    public async Task Client_TruncatedStream_Throws502()
    {
        var stub = new FakeSidecarStub();
        var half = FakeSidecarStub.FakeWav.AsSpan(0, FakeSidecarStub.FakeWav.Length - 10).ToArray();
        stub.AsyncResponder = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new FixedContent(half),
        });
        var client = new VoiceSidecarClient(_ => Task.FromResult(StubVoiceSidecarHost.FixedUrl), stub);

        var ex = await Assert.ThrowsAsync<VoiceSidecarException>(() =>
            client.SpeakStreamAsync("hi", "nina", "en", 1.0, (_, _) => Task.CompletedTask));
        Assert.Equal(502, ex.StatusCode);
        Assert.Contains("mid-sentence", ex.Message);
    }

    [Fact]
    public async Task Client_NonWavStream_Throws502()
    {
        var stub = new FakeSidecarStub();
        stub.AsyncResponder = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new FixedContent("this is not a RIFF chunk"u8.ToArray()),
        });
        var client = new VoiceSidecarClient(_ => Task.FromResult(StubVoiceSidecarHost.FixedUrl), stub);

        var ex = await Assert.ThrowsAsync<VoiceSidecarException>(() =>
            client.SpeakStreamAsync("hi", "nina", "en", 1.0, (_, _) => Task.CompletedTask));
        Assert.Equal(502, ex.StatusCode);
    }

    // -- client: hostile/oversized riffSize (review follow-up m2) ---------------------

    [Fact]
    public void Client_MaxStreamChunkBytes_Is64MiB()
    {
        Assert.Equal(64 * 1024 * 1024, VoiceSidecarClient.MaxStreamChunkBytes);
    }

    /// <summary>A RIFF header claiming <paramref name="riffSize"/> bytes of payload
    /// (plus <paramref name="extra"/> trailing bytes, default 4 — enough for the
    /// 12-byte header-minimum check to reach the size validation).</summary>
    private static byte[] RiffHeader(int riffSize, int extra = 4)
    {
        var buf = new byte[12 + extra];
        buf[0] = (byte)'R'; buf[1] = (byte)'I'; buf[2] = (byte)'F'; buf[3] = (byte)'F';
        BitConverter.GetBytes(riffSize).CopyTo(buf, 4);
        buf[8] = (byte)'W'; buf[9] = (byte)'A'; buf[10] = (byte)'V'; buf[11] = (byte)'E';
        return buf;
    }

    [Theory]
    [InlineData(int.MaxValue)]                       // overflow: old total = riffSize+8 wrapped negative
    [InlineData(VoiceSidecarClient.MaxStreamChunkBytes)] // just over the cap → rejected before buffering
    public async Task Client_OversizedRiffSize_Throws502_Cleanly(int riffSize)
    {
        // m2: before the fix, riffSize > int.MaxValue−8 made `total = riffSize + 8`
        // wrap negative → ArgumentOutOfRangeException → raw 500; a large-but-valid
        // riffSize buffered unboundedly. Both must now fail as a clean 502.
        var stub = new FakeSidecarStub();
        stub.AsyncResponder = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new FixedContent(RiffHeader(riffSize)),
        });
        var client = new VoiceSidecarClient(_ => Task.FromResult(StubVoiceSidecarHost.FixedUrl), stub);

        var ex = await Assert.ThrowsAsync<VoiceSidecarException>(() =>
            client.SpeakStreamAsync("hi", "nina", "en", 1.0, (_, _) => Task.CompletedTask));
        Assert.Equal(502, ex.StatusCode);
        Assert.Contains("cap", ex.Message);
    }

    [Fact]
    public async Task Client_ErrorStatus_IsSurfaced()
    {
        var stub = new FakeSidecarStub();
        stub.AsyncResponder = (_, _, _) => Task.FromResult(
            FakeSidecarStub.Error(HttpStatusCode.ServiceUnavailable, "tts engine failed to load"));
        var client = new VoiceSidecarClient(_ => Task.FromResult(StubVoiceSidecarHost.FixedUrl), stub);

        var ex = await Assert.ThrowsAsync<VoiceSidecarException>(() =>
            client.SpeakStreamAsync("hi", "nina", "en", 1.0, (_, _) => Task.CompletedTask));
        Assert.Equal(503, ex.StatusCode);
        Assert.Contains("failed to load", ex.Message);
    }

    // -- VoiceService: sentence-pipelined orchestration -------------------------------

    [Fact]
    public async Task SpeakStream_PlayFalse_ConcatenatesSentencesIntoSingleWav()
    {
        var (stub, content) = GatedStreamingStub(3);
        var service = MakeService(stub, new SpyPlayback());

        var call = service.SpeakStreamAsync("a. b. c.", null, null, null, play: false);
        content.ReleaseAll();
        var outcome = await call;

        Assert.False(outcome.Spoken);
        Assert.NotNull(outcome.Wav);
        Assert.Equal(24000, outcome.SampleRateHz);
        Assert.Equal("RIFF", Encoding.UTF8.GetString(outcome.Wav!, 0, 4));
        // one WAV whose PCM is exactly the concatenation of the three sentence PCMs
        var expectedPcm = Enumerable.Range(0, 3)
            .SelectMany(_ => FakeSidecarStub.FakeWav.AsSpan(44).ToArray())
            .ToArray();
        Assert.Equal(expectedPcm, outcome.Wav!.AsSpan(44).ToArray());
        Assert.Equal(0.3, outcome.DurationSeconds!.Value, precision: 2); // 3 × 0.1 s
    }

    [Fact]
    public async Task SpeakStream_PlayTrue_PlaysEachChunk_SequencedWithWaitUntilIdle()
    {
        var (stub, content) = GatedStreamingStub(2);
        var playback = new SpyPlayback();
        var service = MakeService(stub, playback);

        var call = service.SpeakStreamAsync("a. b.", null, null, null, play: true);
        content.ReleaseAll();
        var outcome = await call;

        Assert.True(outcome.Spoken);
        Assert.Null(outcome.Wav);
        Assert.Equal(2, playback.Played.Count);
        Assert.Equal(FakeSidecarStub.FakeWav, playback.Played[0]);
        Assert.Equal(FakeSidecarStub.FakeWav, playback.Played[1]);
        // every play was gated by a WaitUntilIdle — players never overlap
        Assert.Equal(playback.Played.Count, playback.WaitCalls);
    }

    [Fact]
    public async Task SpeakStream_PlayTrue_FirstAudioBeforeFullSynthesis()
    {
        var (stub, content) = GatedStreamingStub(3);
        var playback = new SpyPlayback();
        var service = MakeService(stub, playback);

        var call = service.SpeakStreamAsync("a. b. c.", null, null, null, play: true);
        content.Release(0); // only sentence 1 is ready — the rest is "still synthesizing"

        // The first chunk reaches a player without waiting for the full text…
        await WaitUntilAsync(() => playback.Played.Count == 1, "first chunk to reach playback");
        Assert.False(call.IsCompleted); // …while sentences 2+3 have not arrived yet

        content.Release(1);
        content.Release(2);
        var outcome = await call;

        Assert.True(outcome.Spoken);
        Assert.Equal(3, playback.Played.Count);
    }

    [Fact]
    public async Task SpeakStream_PlayTrue_NoPlayer_Throws503()
    {
        var (stub, content) = GatedStreamingStub(1);
        var service = MakeService(stub, new NoAudioPlayback());

        var call = service.SpeakStreamAsync("a.", null, null, null, play: true);
        content.ReleaseAll();
        var ex = await Assert.ThrowsAsync<VoiceSidecarException>(() => call);
        Assert.Equal(503, ex.StatusCode);
    }

    [Fact]
    public async Task SpeakStream_Cancellation_StopsPlaybackAndAborts()
    {
        var (stub, content) = GatedStreamingStub(2);
        var playback = new SpyPlayback();
        var service = MakeService(stub, playback);
        using var cts = new CancellationTokenSource();

        var call = service.SpeakStreamAsync("a. b.", null, null, null, play: true, cts.Token);
        content.Release(0);
        await WaitUntilAsync(() => playback.Played.Count == 1, "first chunk to reach playback");

        cts.Cancel(); // "stop = stop playback + abort HTTP request"
        // TaskCanceledException (subclass of OperationCanceledException) is the
        // standard shape when an in-flight HTTP read is aborted — ThrowsAny keeps
        // the contract "cancel surfaces as an OCE-like", not a specific subtype.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.Equal(1, playback.StopAllCalls);
        Assert.Single(playback.Played); // chunk 2 was never played
    }

    [Fact]
    public async Task SpeakStream_TruncatedMidStream_StopsPlaybackAndThrows502()
    {
        // m4 (review follow-up): sentence 1 is a complete WAV, followed by 5 stray
        // bytes (< the 12-byte header minimum) → framing hits EOF with a pending
        // remainder → "ended mid-sentence" 502. The already-started player must be
        // STOPPED, not left running to completion (same global-stop semantics as
        // the cancel path).
        var truncated = FakeSidecarStub.FakeWav.Concat(new byte[5]).ToArray();
        var stub = new FakeSidecarStub();
        stub.AsyncResponder = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new FixedContent(truncated),
        });
        var playback = new SpyPlayback();
        var service = MakeService(stub, playback);

        var ex = await Assert.ThrowsAsync<VoiceSidecarException>(() =>
            service.SpeakStreamAsync("a. b.", null, null, null, play: true));
        Assert.Equal(502, ex.StatusCode);
        Assert.Contains("mid-sentence", ex.Message);
        Assert.Single(playback.Played);         // sentence 1 played…
        Assert.Equal(1, playback.StopAllCalls); // …and was stopped on the failure
    }

    // -- Wave 2: continuous-stream (gapless) path ---------------------------------

    [Fact]
    public async Task SpeakStream_Continuous_FeedsOnePlayerInOrder_NoLegacyPlayers()
    {
        // cushion 0 → the player starts on the first chunk and every payload is fed
        // into the SAME continuous player; the legacy per-sentence path stays untouched.
        var (stub, content) = GatedStreamingStub(3);
        var player = new RecordingStreamPlayer(24000);
        var playback = new SpyPlayback { StreamPlayer = player };
        var service = MakeServiceWithPrebuffer(stub, playback, prebufferMs: 0);

        var call = service.SpeakStreamAsync("a. b. c.", null, null, null, play: true);
        content.ReleaseAll();
        var outcome = await call;

        Assert.True(outcome.Spoken);
        Assert.Equal(3, player.Writes.Count);              // one write per sentence
        Assert.Equal(1, player.OpenCount);                 // exactly ONE player opened
        // each write is the PCM payload (RIFF header stripped) of a FakeWav, in order
        var expectedPcm = FakeSidecarStub.FakeWav.AsSpan(44).ToArray();
        Assert.All(player.Writes, w => Assert.Equal(expectedPcm, w));
        Assert.Equal(1, player.CompleteCalls);             // drained once at the end
        Assert.Equal(1, player.DisposeCalls);
        Assert.Empty(playback.Played);                     // legacy PlayAsync never used
        Assert.Equal(0, playback.WaitCalls);
    }

    [Fact]
    public async Task SpeakStream_Continuous_PrebufferHoldsPlayerUntilCushionMet()
    {
        // cushion 36000 B (750 ms @ 24 kHz); 3 chunks × 4800 B = 14400 B never reaches
        // it mid-stream → the player must NOT start until the end-of-stream flush.
        var (stub, content) = GatedStreamingStub(3);
        var player = new RecordingStreamPlayer(24000);
        var playback = new SpyPlayback { StreamPlayer = player };
        var service = MakeServiceWithPrebuffer(stub, playback, prebufferMs: 750);

        var call = service.SpeakStreamAsync("a. b. c.", null, null, null, play: true);
        content.ReleaseAll();
        var outcome = await call;

        Assert.True(outcome.Spoken);
        Assert.Single(player.Writes);                      // one flush of ALL buffered PCM
        Assert.Equal(14400, player.Writes[0].Length);      // 3 × 4800 B, header-stripped
        Assert.Equal(1, player.CompleteCalls);
    }

    [Fact]
    public async Task SpeakStream_Continuous_ShortStreamStillStartsAndCompletes()
    {
        // A single sentence far below the cushion: still played (flushed at the end).
        var (stub, content) = GatedStreamingStub(1);
        var player = new RecordingStreamPlayer(24000);
        var playback = new SpyPlayback { StreamPlayer = player };
        var service = MakeServiceWithPrebuffer(stub, playback, prebufferMs: 750);

        var call = service.SpeakStreamAsync("hi.", null, null, null, play: true);
        content.ReleaseAll();
        var outcome = await call;

        Assert.True(outcome.Spoken);
        Assert.Single(player.Writes);
        Assert.Equal(FakeSidecarStub.FakeWav.Length - 44, player.Writes[0].Length);
        Assert.Equal(1, player.CompleteCalls);
    }

    [Fact]
    public async Task SpeakStream_Continuous_WriteFailure_StopsPlaybackAndThrows()
    {
        // m4 + m2 (review): a device failure mid-stream must stop playback
        // (StopAll) AND surface as the typed 503 — endpoints map that to the
        // §6.5 error object, never an unhandled 500.
        var (stub, content) = GatedStreamingStub(2);
        var player = new RecordingStreamPlayer(24000)
        {
            FailOnWrite = new IOException("device lost"),
        };
        var playback = new SpyPlayback { StreamPlayer = player };
        var service = MakeServiceWithPrebuffer(stub, playback, prebufferMs: 0);

        var call = service.SpeakStreamAsync("a. b.", null, null, null, play: true);
        content.ReleaseAll();
        var ex = await Assert.ThrowsAsync<VoiceSidecarException>(() => call);
        Assert.Equal(503, ex.StatusCode);
        Assert.Contains("device lost", ex.Message);   // inner failure stays visible
        Assert.Equal(1, playback.StopAllCalls);
        Assert.Equal(1, player.DisposeCalls);          // finally disposes the player
    }

    [Fact]
    public async Task SpeakStream_Continuous_Cancellation_StopsPlayback()
    {
        var (stub, content) = GatedStreamingStub(2);
        var player = new RecordingStreamPlayer(24000);
        var playback = new SpyPlayback { StreamPlayer = player };
        var service = MakeServiceWithPrebuffer(stub, playback, prebufferMs: 0);
        using var cts = new CancellationTokenSource();

        var call = service.SpeakStreamAsync("a. b.", null, null, null, play: true, cts.Token);
        content.Release(0);
        await WaitUntilAsync(() => player.Writes.Count == 1, "first chunk fed to player");

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.Equal(1, playback.StopAllCalls);
        Assert.Equal(1, player.DisposeCalls);
    }

    [Fact]
    public void SplitCanonicalWavChunk_ParsesRateAndPcm()
    {
        var (rate, pcm) = VoiceService.SplitCanonicalWavChunk(FakeSidecarStub.FakeWav);
        Assert.Equal(24000, rate);
        Assert.Equal(FakeSidecarStub.FakeWav.Length - 44, pcm.Length);
    }

    [Fact]
    public void SplitCanonicalWavChunk_Malformed_Throws502()
    {
        var bad = new byte[100]; // no RIFF/WAVE magic, no "data" chunk
        var ex = Assert.Throws<VoiceSidecarException>(
            () => VoiceService.SplitCanonicalWavChunk(bad));
        Assert.Equal(502, ex.StatusCode);
    }

    // -- API: additive stream flag -------------------------------------------------------

    [Fact]
    public async Task Api_SpeakStreamFlag_PlayFalse_ReturnsConcatenatedWav()
    {
        using var factory = new EvaApiFactory();
        using var client = factory.CreateClient();

        // The stub's default streaming answer: two complete WAV chunks, released
        // immediately → the endpoint must return ONE concatenated WAV.
        var response = await client.PostAsJsonAsync("/api/voice/speak", new
        {
            input = "Hello. World.",
            play = false,
            stream = true,
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("audio/wav", response.Content.Headers.ContentType!.MediaType);
        var wav = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal("RIFF", Encoding.UTF8.GetString(wav, 0, 4));
        // 2 × 0.1 s of tone ≈ 0.2 s
        Assert.Equal(0.2, VoiceService.EstimateWavDurationSeconds(wav), precision: 1);
    }

    // -- doubles --------------------------------------------------------------------------

    private sealed class SpyPlayback : IAudioPlayback
    {
        public List<byte[]> Played { get; } = [];
        public int WaitCalls { get; private set; }
        public int StopAllCalls { get; private set; }

        /// <summary>When set, <see cref="OpenStream"/> returns this continuous player
        /// (the streaming path uses it); null (default) → the legacy per-sentence path.</summary>
        public IAudioStreamPlayer? StreamPlayer { get; set; }

        public Task<bool> PlayAsync(byte[] wav, CancellationToken ct = default)
        {
            Played.Add(wav);
            return Task.FromResult(true);
        }

        public Task WaitUntilIdleAsync(CancellationToken ct = default)
        {
            WaitCalls++;
            return Task.CompletedTask;
        }

        public IAudioStreamPlayer? OpenStream(int sampleRateHz) => StreamPlayer;

        public ValueTask StopAllAsync()
        {
            StopAllCalls++;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Records everything fed into a continuous stream player so the
    /// Wave-2 gapless path can be asserted without a real audio device.</summary>
    private sealed class RecordingStreamPlayer : IAudioStreamPlayer
    {
        public List<byte[]> Writes { get; } = [];
        public int CompleteCalls { get; private set; }
        public int CancelCalls { get; private set; }
        public int DisposeCalls { get; private set; }
        public int OpenCount { get; private set; }

        /// <summary>Optional: throw from WriteAsync to simulate a device failure.</summary>
        public Exception? FailOnWrite { get; set; }

        public RecordingStreamPlayer(int sampleRateHz)
        {
            SampleRateHz = sampleRateHz;
            OpenCount = 1;
        }

        public int SampleRateHz { get; }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct = default)
        {
            if (FailOnWrite is not null)
                throw FailOnWrite;
            Writes.Add(pcm.ToArray());
            return ValueTask.CompletedTask;
        }

        public Task CompleteAsync(CancellationToken ct = default)
        {
            CompleteCalls++;
            return Task.CompletedTask;
        }

        public void Cancel() => CancelCalls++;

        public ValueTask DisposeAsync()
        {
            DisposeCalls++;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Streaming tests never touch the mic — any inert capture will do.</summary>
    private sealed class UnusedMicrophoneCapture : IMicrophoneCapture
    {
        public bool IsRecording => false;
        public TimeSpan Elapsed => TimeSpan.Zero;
        public float PeakLevel => 0f;
        public Task StartAsync(MicrophoneCaptureOptions? options = null, CancellationToken ct = default) =>
            throw new InvalidOperationException("not used");
        public Task<MicrophoneCaptureResult> StopAsync(CancellationToken ct = default) =>
            throw new InvalidOperationException("not used");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FixedContent(byte[] data) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = data.Length;
            return true;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            await stream.WriteAsync(data);
    }
}
