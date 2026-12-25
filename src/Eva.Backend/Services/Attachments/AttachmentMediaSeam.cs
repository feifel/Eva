using System.Runtime.CompilerServices;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Audio;
using Eva.Backend.Services.Capture;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Attachments;

/// <summary>
/// The microphone + screen sources the record/bullseye flows drive. In production this
/// wraps the DI-registered <see cref="IAudioCaptureProvider"/>/<see cref="IMicrophoneCapture"/>
/// (the SAME shared instances Talk and Audio→TODO use — the OS gives one capture stream,
/// so contention surfaces through the providers) and the DI <see cref="IScreenCaptureProvider"/>.
///
/// With <c>attachments:e2e:enabled</c> (DEFAULT OFF, §13) it swaps in a fixture-WAV audio
/// source and the deterministic synthetic screen provider — the SAME code paths the
/// production providers run (start/stop, streaming enumeration), so the QA harness drives
/// record→stop→attachment and bullseye→cache without hardware. The seam is isolated: it
/// never replaces the DI registrations, so Talk/Audio→TODO keep their own sources.
/// </summary>
public sealed record AttachmentMediaSeam(
    IAudioCaptureProvider Mic,
    IMicrophoneCapture Recorder,
    IScreenCaptureProvider Screen,
    bool E2E)
{
    public static AttachmentMediaSeam Create(
        AttachmentOptions options,
        IAudioCaptureProvider mic,
        IMicrophoneCapture recorder,
        IScreenCaptureProvider screen,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.E2E.Enabled)
            return new AttachmentMediaSeam(mic, recorder, screen, E2E: false);

        logger.LogWarning(
            "attachments:e2e is ON — record/bullseye use the fixture audio source and synthetic screenshots (test seam, not for real use, §13)");
        var e2e = new E2eAudioCaptureProvider(options.E2E.FixtureWavPath, logger);
        return new AttachmentMediaSeam(e2e, e2e, new SyntheticScreenCaptureProvider(), E2E: true);
    }
}

/// <summary>
/// The E2E fixture microphone (§13, config-gated): replays a fixture WAV in place of the
/// physical mic — 16 kHz mono s16. <see cref="FixtureWavPath"/> unset or unreadable →
/// a deterministic synthetic 440 Hz tone (the FakeAudioCaptureProvider discipline), so
/// the harness never depends on a missing fixture. Implements BOTH capture surfaces:
/// start/stop (● record → one WAV) and streaming enumeration (◎ bullseye ring).
/// </summary>
public sealed class E2eAudioCaptureProvider : IMicrophoneCapture, IAudioCaptureProvider
{
    /// <summary>Fallback duration when no fixture is configured/readable.</summary>
    public static readonly TimeSpan SyntheticDuration = TimeSpan.FromSeconds(2);

    /// <summary>Pacing between streamed fixture slices (mirrors the Audio→TODO fixture loop).</summary>
    private static readonly TimeSpan SlicePacing = TimeSpan.FromMilliseconds(50);

    private readonly string? _fixturePath;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();

    private byte[]? _fixturePcm;
    private bool _fixtureAttempted;
    private int _sampleRateHz = 16_000;
    private int _channels = 1;
    private bool _recording;

    public E2eAudioCaptureProvider(string? fixtureWavPath, ILogger? logger = null)
    {
        _fixturePath = string.IsNullOrWhiteSpace(fixtureWavPath) ? null : fixtureWavPath.Trim();
        _logger = logger ?? NullLogger.Instance;
    }

    public bool SupportsSystemAudio => false; // synthetic: nothing is ever captured

    // -- IMicrophoneCapture (● record) ---------------------------------------------------

    public bool IsRecording { get { lock (_gate) return _recording; } }

    public TimeSpan Elapsed => TimeSpan.Zero; // synthetic — no wall-clock session to report

    public float PeakLevel => IsRecording ? 0.8f : 0f;

    public Task StartAsync(MicrophoneCaptureOptions? options = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_recording)
                throw new MicrophoneConflictException("A fixture recording is already in progress");
            _sampleRateHz = options?.SampleRateHz is > 0 and <= 96_000 ? options.SampleRateHz : 16_000;
            _channels = options?.Channels is > 0 and <= 2 ? options.Channels : 1;
            _recording = true;
        }

        return Task.CompletedTask;
    }

    public Task<MicrophoneCaptureResult> StopAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_recording)
                throw new InvalidOperationException("No fixture recording in progress");
            _recording = false;
        }

        var pcm = FixturePcm();
        var wav = WavWriter.BuildWav(pcm, _sampleRateHz, _channels);
        var duration = TimeSpan.FromSeconds((double)pcm.Length / (_sampleRateHz * _channels * 2));
        return Task.FromResult(new MicrophoneCaptureResult(wav, _sampleRateHz, _channels, duration));
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
            _recording = false;
        return ValueTask.CompletedTask;
    }

    // -- IAudioCaptureProvider (◎ bullseye rolling stream) ---------------------------------

    public async IAsyncEnumerable<AudioChunk> CaptureMicrophoneAsync(
        [EnumeratorCancellation] CancellationToken ct = default, MicrophoneCaptureOptions? options = null)
    {
        var rate = options?.SampleRateHz is > 0 and <= 96_000 ? options.SampleRateHz : 16_000;
        var channels = options?.Channels is > 0 and <= 2 ? options.Channels : 1;
        var pcm = FixturePcm();
        var format = $"audio/x-pcm;rate={rate};channels={channels};bits=16";
        var sliceBytes = rate * channels * 2; // one second

        // Repeat the fixture until cancelled — the ring accumulates like live capture.
        while (!ct.IsCancellationRequested)
        {
            for (var offset = 0; offset < pcm.Length; offset += sliceBytes)
            {
                ct.ThrowIfCancellationRequested();
                var length = Math.Min(sliceBytes, pcm.Length - offset);
                yield return new AudioChunk(pcm.AsMemory(offset, length), format);
                try { await Task.Delay(SlicePacing, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { yield break; }
            }
        }
    }

    /// <summary>
    /// The fixture PCM (cached after the first read): the fixture WAV minus its canonical
    /// 44-byte RIFF header when present; synthetic 440 Hz tone when unset/unreadable.
    /// N7 (Wave 2b review): double-checked locking — the fast path takes the lock only
    /// to read the cached value; the file read + synthesis run OUTSIDE the lock so a
    /// slow/unreadable fixture can never block StartAsync/StopAsync or the ring loop
    /// behind this gate. A racing second reader may synthesize redundantly (harmless —
    /// the first store wins).
    /// </summary>
    private byte[] FixturePcm()
    {
        lock (_gate)
        {
            if (_fixtureAttempted)
                return _fixturePcm!;
        }

        var pcm = BuildFixturePcm();

        lock (_gate)
        {
            if (!_fixtureAttempted)
            {
                _fixtureAttempted = true;
                _fixturePcm = pcm;
            }
            return _fixturePcm!;
        }
    }

    private byte[] BuildFixturePcm()
    {
        if (_fixturePath is not null)
        {
            try
            {
                var wav = File.ReadAllBytes(_fixturePath);
                var raw = IsCanonicalWav(wav) ? wav[44..] : wav;
                if (raw.Length > 0)
                {
                    _logger.LogInformation("E2E fixture WAV loaded: '{Path}' ({Bytes} PCM bytes)", _fixturePath, raw.Length);
                    return raw;
                }

                _logger.LogWarning("E2E fixture '{Path}' carries no PCM data — falling back to a synthetic tone", _fixturePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                _logger.LogWarning(ex, "E2E fixture WAV unreadable: '{Path}' — falling back to a synthetic tone", _fixturePath);
            }
        }
        else
        {
            _logger.LogInformation("attachments:e2e without a fixture path — using a synthetic 440 Hz tone (§13)");
        }

        return FakeAudioCaptureProvider.SynthesizePcm(16_000, 1, SyntheticDuration);
    }

    private static bool IsCanonicalWav(byte[] wav) =>
        wav.Length >= 44 &&
        wav[0] == (byte)'R' && wav[1] == (byte)'I' && wav[2] == (byte)'F' && wav[3] == (byte)'F' &&
        wav[8] == (byte)'W' && wav[9] == (byte)'A' && wav[10] == (byte)'V' && wav[11] == (byte)'E';
}
