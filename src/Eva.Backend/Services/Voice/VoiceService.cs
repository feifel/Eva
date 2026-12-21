using Eva.Backend.Abstractions;
using Microsoft.Extensions.Logging;

namespace Eva.Backend.Services.Voice;

/// <summary>Result of one Read-aloud synthesis (§5.3 template 1).</summary>
/// <param name="Spoken">True when the WAV was handed to a player; false when returned as bytes
/// (<c>play=false</c> — tests, or a later browser path).</param>
public sealed record SpeakOutcome(
    bool Spoken,
    string Voice,
    string Language,
    int SampleRateHz,
    double? DurationSeconds,
    byte[]? Wav);

/// <summary>
/// Voice orchestration (§6.5): the Talk flow (record → STT → transcript) and the
/// Read-aloud flow (TTS → playback). One recording at a time; audio lives in RAM
/// only — the WAV buffer is never written to disk (§6.1/§9), except the transient
/// Read-aloud temp file that the playback service deletes the moment the player exits.
///
/// The sidecar lazy-starts on first use (§6.5): nothing spawns until
/// <see cref="StopRecordingAsync"/> or <see cref="SpeakAsync"/> runs.
/// </summary>
public sealed class VoiceService
{
    /// <summary>Languages the sidecar contract accepts (§10: EN default, DE selectable).</summary>
    public static readonly IReadOnlyList<string> SupportedLanguages = ["en", "de"];

    /// <summary>Voices the sidecar exposes (§6.5; Libra-TTS's 8 fixed voices).</summary>
    public static readonly IReadOnlyList<string> KnownVoices =
        ["nina", "sofia", "aliya", "maya", "omar", "jon", "bob", "sam"];

    private readonly IMicrophoneCapture _capture;
    private readonly IVoiceSidecarHost _sidecar;
    private readonly VoiceSidecarClient _client;
    private readonly IAudioPlayback _playback;
    private readonly VoiceSidecarOptions _options;
    private readonly ILogger<VoiceService> _log;
    private readonly SemaphoreSlim _sessionGate = new(1, 1);

    /// <summary>
    /// A recording WE armed via <see cref="StartRecordingAsync"/> and have not stopped
    /// yet — the authority for the stop path, NOT <c>_capture.IsRecording</c>: after the
    /// provider's max-duration watchdog fires, IsRecording flips to false while the
    /// captured buffer is STILL retrievable (IMicrophoneCapture contract, §6.5). Gating
    /// the stop on IsRecording would 409 and throw away up to 2 minutes of audio.
    /// Mutated only under <see cref="_sessionGate"/>.
    /// </summary>
    private bool _recordingActive;

    /// <summary>
    /// STT language selected when the current recording was armed (m10, §6.5
    /// "configurable"); null → <see cref="DefaultLanguage"/>. Mutated only under
    /// <see cref="_sessionGate"/>.
    /// </summary>
    private string? _recordingLanguage;

    public VoiceService(
        IMicrophoneCapture capture,
        IVoiceSidecarHost sidecar,
        VoiceSidecarClient client,
        IAudioPlayback playback,
        VoiceSidecarOptions options,
        ILogger<VoiceService> logger)
    {
        _capture = capture;
        _sidecar = sidecar;
        _client = client;
        _playback = playback;
        _options = options;
        _log = logger;
    }

    // -- state (§5.1/§5.4 UI indicators) ------------------------------------------

    public bool IsRecording => _capture.IsRecording;

    public bool SidecarRunning => _sidecar.IsRunning;

    public TimeSpan Elapsed => _capture.Elapsed;

    public float PeakLevel => _capture.PeakLevel;

    public string DefaultVoice => _options.DefaultVoice;

    public string DefaultLanguage => _options.DefaultLanguage;

    // -- Talk flow (§5.2): record → STT → transcript -------------------------------

    /// <summary>
    /// Starts microphone capture. <paramref name="language"/> optionally selects the STT
    /// language for the upcoming transcription (m10, §6.5 "configurable"; null →
    /// <see cref="DefaultLanguage"/>) — validated against the sidecar's supported list.
    /// Throws <see cref="InvalidOperationException"/> when a recording is already in
    /// progress (the endpoint maps that to 409).
    /// </summary>
    public async Task StartRecordingAsync(string? language = null, CancellationToken ct = default)
    {
        ValidateLanguage(language); // §6.5: only languages the sidecar contract accepts
        await _sessionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_capture.IsRecording)
                throw new InvalidOperationException("A recording is already in progress");

            // 120 s hard cap per recording (§5.2 Talk); the capture provider enforces it.
            await _capture.StartAsync(new MicrophoneCaptureOptions
            {
                SampleRateHz = 16000,
                Channels = 1,
                MaxDuration = VoiceSidecarOptions.RecordCap,
            }, ct).ConfigureAwait(false);
            _recordingActive = true;
            _recordingLanguage = string.IsNullOrWhiteSpace(language) ? null : language.Trim();
            _log.LogInformation("voice recording started (cap {Cap}s, language {Language})",
                VoiceSidecarOptions.RecordCap.TotalSeconds, _recordingLanguage ?? DefaultLanguage);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    /// <summary>
    /// Stops capture and transcribes the assembled WAV through the sidecar (lazy-starts
    /// it on first use). The WAV stays in RAM — never persisted (§6.1/§9). Throws
    /// <see cref="InvalidOperationException"/> when nothing is recording.
    ///
    /// The stop path is gated on OUR <c>_recordingActive</c> flag, never on
    /// <c>_capture.IsRecording</c>: after the provider's max-duration watchdog fires,
    /// IsRecording flips to false while the captured buffer is STILL retrievable
    /// (IMicrophoneCapture contract) — a pre-check would 409 and throw away up to 2 min
    /// of audio. The provider's own exception produces the 409 when there is truly
    /// nothing to stop.
    /// </summary>
    public async Task<TranscriptionResult> StopRecordingAsync(CancellationToken ct = default)
    {
        await _sessionGate.WaitAsync(ct).ConfigureAwait(false);
        MicrophoneCaptureResult result;
        string language;
        try
        {
            if (!_recordingActive)
                throw new InvalidOperationException("No recording in progress");
            _recordingActive = false;
            language = _recordingLanguage ?? DefaultLanguage; // m10: per-recording selection
            _recordingLanguage = null;
            result = await _capture.StopAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _sessionGate.Release();
        }

        // Capture stopped — the sidecar call may be cancelled by the caller without
        // orphaning anything: the process host owns it (idle auto-stop / kill-by-PID).
        try
        {
            var transcript = await _client
                .TranscribeAsync(result.Wav, language, ct)
                .ConfigureAwait(false);
            _log.LogInformation("transcribed {Duration:n1}s of audio → {Length} chars",
                result.Duration.TotalSeconds, transcript.Text.Length);
            return transcript;
        }
        finally
        {
            // RAM-only: drop the buffer reference as soon as we're done (§9).
            Array.Clear(result.Wav, 0, result.Wav.Length);
        }
    }

    // -- STT passthrough for uploads (POST /api/voice/transcribe) ----------------------

    /// <summary>
    /// Transcribes an uploaded WAV (RAM-only). Lazy-starts the sidecar on first use
    /// through the client's base-URL resolver (§6.5).
    /// </summary>
    public Task<TranscriptionResult> TranscribeAsync(
        ReadOnlyMemory<byte> wav, string language, CancellationToken ct = default) =>
        _client.TranscribeAsync(wav.ToArray(), language, ct);

    // -- Read-aloud flow (§5.3 template 1): TTS → playback --------------------------

    /// <summary>
    /// Synthesizes <paramref name="input"/> through the sidecar (lazy-starts it on first
    /// use). With <paramref name="play"/> false the WAV bytes are returned untouched
    /// (tests / later browser path); otherwise they go to a transient temp file that the
    /// tracked player deletes on exit.
    /// </summary>
    public async Task<SpeakOutcome> SpeakAsync(
        string input, string? voice, string? language, double? speed, bool play, CancellationToken ct = default)
    {
        var resolvedVoice = string.IsNullOrWhiteSpace(voice) ? _options.DefaultVoice : voice.Trim();
        var resolvedLanguage = string.IsNullOrWhiteSpace(language) ? _options.DefaultLanguage : language.Trim();

        var speech = await _client.SpeakAsync(input, resolvedVoice, resolvedLanguage,
            speed ?? 1.0, ct).ConfigureAwait(false);

        if (!play)
            return new SpeakOutcome(false, resolvedVoice, resolvedLanguage,
                speech.SampleRateHz, EstimateWavDurationSeconds(speech.Wav), speech.Wav);

        // Transient temp file — deleted by the playback service when the player exits (§9).
        string tempPath;
        try
        {
            tempPath = await WriteTransientWavAsync(speech.Wav, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new VoiceSidecarException(500, $"failed to stage audio for playback: {ex.Message}");
        }

        var process = await _playback.PlayTrackedAsync(tempPath, ct).ConfigureAwait(false);
        if (process is null)
        {
            TryDelete(tempPath);
            throw new VoiceSidecarException(503,
                "no audio playback tool found (pw-play or paplay) — cannot play the spoken text");
        }

        return new SpeakOutcome(true, resolvedVoice, resolvedLanguage,
            speech.SampleRateHz, EstimateWavDurationSeconds(speech.Wav), null);
    }

    /// <summary>Validates speak inputs the same way the sidecar does (§6.5 contract).</summary>
    public static void ValidateSpeakInput(string input, string? voice, string? language, double? speed)
    {
        if (string.IsNullOrWhiteSpace(input))
            throw new ArgumentException("input text is required");
        if (voice is not null && !KnownVoices.Contains(voice.Trim(), StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"unsupported voice '{voice}'; supported: {string.Join(", ", KnownVoices)}");
        if (language is not null && !SupportedLanguages.Contains(language.Trim(), StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"unsupported language '{language}'; supported: {string.Join(", ", SupportedLanguages)}");
        if (speed is < 0.5 or > 2.0)
            throw new ArgumentException("speed must be between 0.5 and 2.0");
        // NOTE: speed is validated + forwarded but NOT applied — Libra-TTS has no rate
        // parameter (open question 2, sidecar report). Documented limitation.
    }

    public static void ValidateLanguage(string? language)
    {
        if (language is not null && !SupportedLanguages.Contains(language.Trim(), StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"unsupported language '{language}'; supported: {string.Join(", ", SupportedLanguages)}");
    }

    /// <summary>WAV duration from the header (fmt + data chunks); best effort for responses.</summary>
    public static double EstimateWavDurationSeconds(byte[] wav)
    {
        // Parse the canonical RIFF layout: "fmt " chunk carries channels/rate/bits,
        // then we locate the "data" chunk and divide its size by the byte rate.
        int channels = 1, bitsPerSample = 16;
        double sampleRate = 0;
        for (var i = 12; i + 8 <= wav.Length; i++)
        {
            if (wav[i] == (byte)'f' && wav[i + 1] == (byte)'m' && wav[i + 2] == (byte)'t' && wav[i + 3] == (byte)' ')
            {
                if (i + 8 + 16 <= wav.Length)
                {
                    channels = Math.Max(1, wav[i + 10] | (wav[i + 11] << 8));
                    sampleRate = wav[i + 12] | (wav[i + 13] << 8) | (wav[i + 14] << 16) | (wav[i + 15] << 24);
                    bitsPerSample = wav[i + 22] | (wav[i + 23] << 8);
                }
            }
            else if (wav[i] == (byte)'d' && wav[i + 1] == (byte)'a' && wav[i + 2] == (byte)'t' && wav[i + 3] == (byte)'a')
            {
                if (sampleRate <= 0 || bitsPerSample <= 0)
                    return 0.0;
                var size = wav[i + 4] | (wav[i + 5] << 8) | (wav[i + 6] << 16) | (wav[i + 7] << 24);
                var bytesPerSample = channels * bitsPerSample / 8;
                return bytesPerSample > 0 ? size / (sampleRate * bytesPerSample) : 0.0;
            }
        }
        return 0.0;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { /* best effort */ }
    }

    /// <summary>
    /// m4 (review round): stages the synthesized WAV into a transient temp file with
    /// OWNER-ONLY permissions (0600 on Unix; Windows relies on the temp dir's default
    /// user-scoped DACL) — §9: transient audio must not be world-readable. The playback
    /// service deletes the file when its player exits.
    /// </summary>
    internal static async Task<string> WriteTransientWavAsync(byte[] wav, CancellationToken ct = default)
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"eva-speak-{Guid.NewGuid():N}.wav");
        try
        {
            await using var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            await stream.WriteAsync(wav, ct).ConfigureAwait(false);
            return tempPath;
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }
}