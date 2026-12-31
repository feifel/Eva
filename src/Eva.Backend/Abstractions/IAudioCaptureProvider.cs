namespace Eva.Backend.Abstractions;

/// <summary>
/// Microphone + system-audio capture (§6.2, §6.5, §7). Windows: NAudio/WASAPI;
/// Linux: PipeWire (<c>pw-record</c>) with ALSA (<c>arecord</c>) fallback. Audio lives
/// in RAM only (§6.1/§9 — never persisted). <see cref="AudioChunk"/> is defined in
/// <c>IVoiceProvider.cs</c>.
/// </summary>
public interface IAudioCaptureProvider
{
    /// <summary>Whether <see cref="MicrophoneCaptureOptions.IncludeSystemAudio"/> works here.</summary>
    bool SupportsSystemAudio => false;

    /// <summary>
    /// Microphone capture (Talk button, Audio→TODO toggle). Yields raw PCM chunks until
    /// the stream ends (cancellation, the options' <see cref="MicrophoneCaptureOptions.MaxDuration"/>
    /// watchdog, or a capture-tool failure). <paramref name="options"/> tunes the session
    /// (sample rate/channels/cap/device); <c>null</c> → provider defaults. The Audio→TODO
    /// rolling capture passes <c>MaxDuration = null</c> so the session runs until the
    /// toggle turns off.
    /// </summary>
    IAsyncEnumerable<AudioChunk> CaptureMicrophoneAsync(
        CancellationToken ct = default, MicrophoneCaptureOptions? options = null);
}

/// <summary>Options for one microphone recording (Talk button, §5.2).</summary>
public sealed record MicrophoneCaptureOptions
{
    /// <summary>Sample rate in Hz — 16 kHz mono is the STT norm (§6.5).</summary>
    public int SampleRateHz { get; init; } = 16000;

    /// <summary>Channel count (mic capture is mono).</summary>
    public int Channels { get; init; } = 1;

    /// <summary>Hard per-recording cap (§5.2 Talk: max 120 s). <c>null</c> disables the cap.</summary>
    public TimeSpan? MaxDuration { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Optional device/source selector — implementation-specific
    /// (Linux: <c>pw-record</c> node target / <c>arecord</c> ALSA device). <c>null</c> = default source.
    /// </summary>
    public string? Device { get; init; }

    /// <summary>§5.4 opt-in: mix the default render device's loopback into the microphone.</summary>
    public bool IncludeSystemAudio { get; init; }

    /// <summary>System audio could not be captured; the stream continues with the microphone only.</summary>
    public Action<AudioCaptureException>? SystemAudioFailed { get; init; }

    /// <summary>System audio is back after a <see cref="SystemAudioFailed"/>.</summary>
    public Action? SystemAudioRestored { get; init; }

    /// <summary>
    /// Live tap (2026-12-31 live STT): invoked for every captured block of raw
    /// 16-bit LE mono PCM in the options' sample rate, in order, in addition to the
    /// normal buffering. Called on the capture thread — MUST be non-blocking and must
    /// copy the memory if it keeps it. Only the buffered Talk recorder
    /// (<see cref="IMicrophoneCapture"/>) honours it; the rolling stream has its own
    /// consumer. Audio stays in RAM (§6.1) — the tap adds no persistence.
    /// </summary>
    public Action<ReadOnlyMemory<byte>>? PcmBlockSink { get; init; }
}

public enum AudioErrorKind { Failed, NoDevice, AccessDenied, DeviceLost }

/// <summary>A capture device error with a cause the UI can name (§5.4 honest state).</summary>
public sealed class AudioCaptureException(AudioErrorKind kind, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public AudioErrorKind Kind { get; } = kind;

    public static AudioCaptureException From(Exception ex, bool lost = false)
    {
        var kind = (uint)ex.HResult switch
        {
            0x80070005 => AudioErrorKind.AccessDenied,
            0x80070490 => AudioErrorKind.NoDevice,
            0x88890004 => AudioErrorKind.DeviceLost,
            _ => ex is UnauthorizedAccessException ? AudioErrorKind.AccessDenied
                : lost ? AudioErrorKind.DeviceLost : AudioErrorKind.Failed,
        };
        var message = kind switch
        {
            AudioErrorKind.AccessDenied =>
                "microphone access is blocked — check Windows Settings › Privacy & security › Microphone",
            AudioErrorKind.NoDevice => "no audio device found",
            AudioErrorKind.DeviceLost => "the audio device was disconnected or changed",
            _ => "audio capture failed: " + ex.Message,
        };
        return new AudioCaptureException(kind, message, ex);
    }
}

/// <summary>
/// A finished recording as a complete WAV buffer (PCM 16-bit). RAM-only by contract:
/// consumers must not write it to disk (§6.1) unless the user explicitly persists it.
/// </summary>
public sealed record MicrophoneCaptureResult(
    byte[] Wav,
    int SampleRateHz,
    int Channels,
    TimeSpan Duration);

/// <summary>
/// Raised when a capture provider already owns an active microphone session (Talk,
/// Audio→TODO rolling capture, ● record or ◎ bullseye grabbed the provider between our
/// check and the start). N5 (Wave 2b review): a TYPED conflict replaces the previous
/// message sniffing ("...Contains("already")") at the API boundary — derives from
/// <see cref="InvalidOperationException"/> so every existing `InvalidOperationException
/// → 409` catch site (VoiceEndpoints etc.) keeps working unchanged.
/// </summary>
public sealed class MicrophoneConflictException(string message) : InvalidOperationException(message);

/// <summary>
/// Start/stop microphone recording yielding one RAM-only WAV (§5.2 Talk, §6.5):
/// click → <see cref="StartAsync"/> → VAD/second click/expiry → <see cref="StopAsync"/>
/// returns the assembled buffer. One recording at a time (the OS allows one capture
/// stream per provider anyway).
/// </summary>
public interface IMicrophoneCapture : IAsyncDisposable
{
    /// <summary>True while a recording is in progress.</summary>
    bool IsRecording { get; }

    /// <summary>Elapsed recording time (0 when not recording).</summary>
    TimeSpan Elapsed { get; }

    /// <summary>Peak input level (0..1) of the most recent audio window — level indicator (§5.1).</summary>
    float PeakLevel { get; }

    /// <summary>
    /// Starts capture. Throws <see cref="MicrophoneConflictException"/> if a recording
    /// (or another capture session) is already in progress on this provider.
    /// </summary>
    Task StartAsync(MicrophoneCaptureOptions? options = null, CancellationToken ct = default);

    /// <summary>
    /// Stops capture (idempotent) and returns the assembled WAV. When
    /// <see cref="MicrophoneCaptureOptions.MaxDuration"/> expires the recording stops
    /// on its own and this method still returns the captured buffer.
    /// </summary>
    Task<MicrophoneCaptureResult> StopAsync(CancellationToken ct = default);
}
