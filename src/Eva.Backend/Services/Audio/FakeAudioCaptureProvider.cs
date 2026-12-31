using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Eva.Backend.Abstractions;

namespace Eva.Backend.Services.Audio;

/// <summary>
/// Test double for microphone capture (§13 MockProvider discipline): synthesizes a
/// 440 Hz sine WAV in RAM so tests and E2E runs never need a physical mic. Implements
/// both the start/stop recorder surface (<see cref="IMicrophoneCapture"/>, Talk) and
/// the §7 streaming surface (<see cref="IAudioCaptureProvider"/>).
/// </summary>
public sealed class FakeAudioCaptureProvider : IMicrophoneCapture, IAudioCaptureProvider
{
    /// <summary>Default synthetic duration — long enough for STT smoke tests.</summary>
    public static readonly TimeSpan DefaultSyntheticDuration = TimeSpan.FromSeconds(2);

    private readonly TimeSpan _syntheticDuration;
    private readonly int _sampleRateHz;
    private readonly int _channels;
    private FakeSession? _session;
    private MicrophoneCaptureResult? _lastResult;

    public FakeAudioCaptureProvider(
        TimeSpan? syntheticDuration = null,
        int sampleRateHz = 16000,
        int channels = 1)
    {
        _syntheticDuration = syntheticDuration ?? DefaultSyntheticDuration;
        _sampleRateHz = sampleRateHz;
        _channels = channels;
    }

    public bool SupportsSystemAudio => true; // synthetic: nothing is ever captured

    // -- IMicrophoneCapture ----------------------------------------------------------

    public bool IsRecording => _session is { } session && !session.Finished;

    public TimeSpan Elapsed => _session is { } session ? session.Started.Elapsed : TimeSpan.Zero;

    /// <summary>Synthetic level indicator — non-zero while "recording".</summary>
    public float PeakLevel => IsRecording ? 0.8f : 0f;

    public Task StartAsync(MicrophoneCaptureOptions? options = null, CancellationToken ct = default)
    {
        if (IsRecording)
            throw new MicrophoneConflictException("A fake recording is already in progress");

        _session = new FakeSession(
            options?.SampleRateHz ?? _sampleRateHz,
            options?.Channels ?? _channels,
            Stopwatch.StartNew()) { Sink = options?.PcmBlockSink };
        _lastResult = null;
        return Task.CompletedTask;
    }

    public Task<MicrophoneCaptureResult> StopAsync(CancellationToken ct = default)
    {
        var session = _session;
        if (session is null)
            return _lastResult is not null
                ? Task.FromResult(_lastResult)
                : throw new InvalidOperationException("No fake recording in progress");

        session.Finished = true;
        var pcm = SynthesizePcm(session.SampleRateHz, session.Channels, _syntheticDuration);
        // Live tap: the synthetic recording is delivered in ~160 ms blocks at stop so
        // the live-STT relay is exercisable without a real device (§13).
        if (session.Sink is { } sink)
        {
            var block = Math.Max(2, session.SampleRateHz * session.Channels * 2 * 160 / 1000) & ~1;
            for (var offset = 0; offset < pcm.Length; offset += block)
                sink(pcm.AsMemory(offset, Math.Min(block, pcm.Length - offset)).ToArray());
        }

        var wav = WavWriter.BuildWav(pcm, session.SampleRateHz, session.Channels);
        var result = new MicrophoneCaptureResult(
            wav, session.SampleRateHz, session.Channels, _syntheticDuration);

        _session = null;
        _lastResult = result;
        return Task.FromResult(result);
    }

    public ValueTask DisposeAsync()
    {
        _session = null;
        _lastResult = null;
        return ValueTask.CompletedTask;
    }

    // -- IAudioCaptureProvider (§7 streaming surface) ----------------------------------

    public async IAsyncEnumerable<AudioChunk> CaptureMicrophoneAsync(
        [EnumeratorCancellation] CancellationToken ct = default, MicrophoneCaptureOptions? options = null)
    {
        // The fake synthesizes a fixed session regardless of options (sample rate and
        // channels come from the constructor) — the parameter exists so the shared
        // pipeline can request a long-running rolling session uniformly.
        await StartAsync(null, ct).ConfigureAwait(false);
        var pcm = SynthesizePcm(_sampleRateHz, _channels, _syntheticDuration);
        var chunkCount = Math.Max(1, _channels * 2);
        var format = $"audio/x-pcm;rate={_sampleRateHz};channels={_channels};bits=16";

        // Yield the synthetic recording in a few chunks, then finalize. The finally is
        // load-bearing: a cancelled enumeration (ct.ThrowIfCancellationRequested below)
        // must still finalize the session — otherwise the fake stays "recording" forever
        // and the next mic owner gets a spurious 409 (AudioTodoService disarm races and
        // the Wave-2a bullseye/record loop cancellations hit this path).
        var finalized = false;
        try
        {
            for (var offset = 0; offset < pcm.Length; offset += pcm.Length / chunkCount)
            {
                ct.ThrowIfCancellationRequested();
                var length = Math.Min(pcm.Length / chunkCount, pcm.Length - offset);
                yield return new AudioChunk(pcm.AsMemory(offset, length), format);
            }

            _ = await StopAsync(CancellationToken.None).ConfigureAwait(false);
            finalized = true;
        }
        finally
        {
            if (!finalized)
                _ = await StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    // -- synthesis ---------------------------------------------------------------------

    /// <summary>440 Hz sine, PCM 16-bit — deterministic and non-silent.</summary>
    internal static byte[] SynthesizePcm(int sampleRateHz, int channels, TimeSpan duration)
    {
        var sampleCount = (int)(sampleRateHz * duration.TotalSeconds);
        var pcm = new byte[sampleCount * channels * 2];
        var twoPiFreqOverRate = 2.0 * Math.PI * 440.0 / sampleRateHz;

        for (var i = 0; i < sampleCount; i++)
        {
            var sample = (short)(Math.Sin(i * twoPiFreqOverRate) * 0.8 * short.MaxValue);
            for (var c = 0; c < channels; c++)
            {
                var offset = (i * channels + c) * 2;
                BitConverter.TryWriteBytes(pcm.AsSpan(offset, 2), sample);
            }
        }

        return pcm;
    }

    private sealed class FakeSession(int sampleRateHz, int channels, Stopwatch started)
    {
        public int SampleRateHz { get; } = sampleRateHz;
        public int Channels { get; } = channels;
        public Stopwatch Started { get; } = started;
        public volatile bool Finished;
        public Action<ReadOnlyMemory<byte>>? Sink { get; init; }
    }
}
