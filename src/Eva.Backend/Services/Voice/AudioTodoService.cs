using System.Runtime.CompilerServices;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Audio;
using Eva.Backend.Services.State;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Voice;

/// <summary>
/// Immutable snapshot of the Audio→TODO feature state — folded into GET /api/state
/// (<c>audioTodo</c> block, §5.4) and pushed on every flip as the <c>audio-todo-state</c>
/// SSE event.
/// </summary>
/// <param name="Enabled">The §5.4 toggle (user intent).</param>
/// <param name="Capturing">Capture is ACTUALLY running (the loop is armed and consuming
/// chunks) — <c>AudioRecording</c> in the recording indicator mirrors exactly this.</param>
/// <param name="LastChunkAt">End of the most recently persisted transcript chunk
/// (null = none yet).</param>
/// <param name="SttAvailable">Outcome of the latest sidecar health probe / transcription
/// (null = never probed — the toggle has not run yet).</param>
/// <param name="Language">STT language in use — the STT default (voice:stt:defaultLanguage;
/// Wave 1 addendum: <c>auto</c> = engine detection unless configured to en/de, §10).</param>
public sealed record AudioTodoStateSnapshot(
    bool Enabled,
    bool Capturing,
    DateTimeOffset? LastChunkAt,
    bool? SttAvailable,
    string Language,
    bool IncludeSystemAudio = false,
    bool SystemAudioAvailable = false,
    string? CaptureError = null,
    string? SystemAudioError = null);

/// <summary>
/// The Audio→TODO pipeline driver (§5.4, Phase 5 Unit 2): the toggle arms a rolling
/// microphone capture; every <c>voicetodo:chunkSeconds</c> of accumulated audio is
/// trimmed of trailing silence and sent to the sidecar for STT; each non-empty
/// transcript is persisted vault-first (<c>voice/transcripts/YYYY-MM-DD.jsonl</c>, §6.7)
/// and mirrored into the FTS-indexed cache. The LLM todo-extraction pass lives in
/// <see cref="VoiceTodoExtractionService"/>.
///
/// Privacy &amp; lifecycle (§6.1/§9): audio is RAM-only — the partial chunk buffer is
/// dropped on toggle-off/shutdown without ever touching disk, and every flush clears
/// its buffer. The sidecar lazy-starts on the first enable (§6.5). The recording
/// indicator (<see cref="EvaStateService.AudioRecording"/>) is true ONLY while the
/// capture loop is actually running, and every flip is broadcast (SSE
/// <c>recording-state</c> + <c>audio-todo-state</c>).
///
/// Talk collision (v1, documented): the loop YIELDS while a Talk recording holds the
/// microphone; starting a Talk recording WHILE rolling capture runs surfaces the
/// provider's 409 ("already in progress") — the UI is expected to disable Talk while
/// Audio→TODO is on (open question for Unit 3).
///
/// E2E seam (§13, QA only): <c>voicetodo:e2e</c> replaces the mic with a fixture WAV
/// and optionally the STT answer — config-gated so production cannot trigger it.
/// </summary>
public sealed class AudioTodoService : BackgroundService
{
    /// <summary>STT capture format: 16 kHz mono PCM 16-bit (§6.5 sidecar norm).</summary>
    internal const int CaptureSampleRateHz = 16000;
    internal const int CaptureChannels = 1;
    internal const int CaptureBytesPerSample = 2;

    /// <summary>Bytes of accumulated audio that trigger one chunk flush (one chunk second).</summary>
    internal const int BytesPerSecond = CaptureSampleRateHz * CaptureChannels * CaptureBytesPerSample;

    /// <summary>A flush shorter than this (seconds of audio) is dropped — nothing was said.</summary>
    internal const double MinChunkSeconds = 0.25;

    /// <summary>Backoff before re-enumerating the capture provider after it ends/crashes.</summary>
    internal static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(2);

    /// <summary>Yield interval while a Talk recording holds the microphone.</summary>
    internal static readonly TimeSpan TalkYieldDelay = TimeSpan.FromSeconds(2);

    /// <summary>Bounded drain budget for the capture loop on toggle-off/shutdown.</summary>
    internal static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(3);

    private readonly IAudioCaptureProvider _capture;
    private readonly IMicrophoneCapture _microphone;
    private readonly VoiceSidecarClient _client;
    private readonly VoiceSidecarOptions _voiceOptions;
    private readonly VoiceSttOptions _sttOptions;
    private readonly VoiceTodoOptions _options;
    private readonly TranscriptVaultService _transcripts;
    private readonly EvaStateService _state;
    private readonly EvaEventHub _events;
    private readonly ILogger<AudioTodoService> _logger;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _enabled;
    private volatile bool _capturing;

    // Chunk-state pair — nullable value types can't be volatile, so reads/writes are
    // serialized by the same lightweight lock (EvaEventHub pattern).
    private readonly Lock _chunkStateLock = new();
    private DateTimeOffset? _lastChunkAt;
    private bool? _sttAvailable;

    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;

    public AudioTodoService(
        IAudioCaptureProvider capture,
        IMicrophoneCapture microphone,
        VoiceSidecarClient client,
        VoiceSidecarOptions voiceOptions,
        VoiceSttOptions sttOptions,
        VoiceTodoOptions options,
        TranscriptVaultService transcripts,
        EvaStateService state,
        EvaEventHub events,
        ILogger<AudioTodoService>? logger = null,
        SystemAudioOptIn? optIn = null,
        VoiceLanguageSetting? languageSetting = null)
    {
        _languageSetting = languageSetting;
        _optIn = optIn;
        _includeSystemAudio = capture.SupportsSystemAudio && optIn?.Load() == true;
        _capture = capture;
        _microphone = microphone;
        _client = client;
        _voiceOptions = voiceOptions;
        _sttOptions = sttOptions;
        _options = options;
        _transcripts = transcripts;
        _state = state;
        _events = events;
        _logger = logger ?? NullLogger<AudioTodoService>.Instance;
    }

    private readonly VoiceLanguageSetting? _languageSetting;
    private readonly SystemAudioOptIn? _optIn;
    private volatile bool _includeSystemAudio;
    private volatile string? _captureError;
    private volatile string? _systemAudioError;

    public bool SystemAudioAvailable => _capture.SupportsSystemAudio;

    /// <summary>Stores the opt-in. A running capture restarts so it applies at once; the
    /// partial chunk is dropped. One gate hold: a concurrent "off" cannot be undone.</summary>
    public async Task<AudioTodoStateSnapshot> SetIncludeSystemAudioAsync(bool include, CancellationToken ct = default)
    {
        if (include && !SystemAudioAvailable)
            throw new NotSupportedException("system audio capture is not available on this platform yet");

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var changed = _includeSystemAudio != include;
            if (!include)
                _includeSystemAudio = false; // revoking applies even if persisting fails
            var restart = changed && _enabled;
            try
            {
                _optIn?.Save(include);
                _includeSystemAudio = include;
            }
            finally
            {
                if (restart)
                {
                    await StopLoopAsync().ConfigureAwait(false); // not cancellable from here on
                    _systemAudioError = null;
                    StartLoop();
                    SyncRecordingIndicator();
                }

                PublishState();
            }

            return Snapshot();
        }
        finally
        {
            _gate.Release();
        }
    }

    // -- state ----------------------------------------------------------------------------

    /// <summary>The §5.4 toggle (user intent).</summary>
    public bool Enabled => _enabled;

    /// <summary>Capture is actually running (the loop is armed).</summary>
    public bool Capturing => _capturing;

    /// <summary>End of the most recently persisted transcript chunk.</summary>
    public DateTimeOffset? LastChunkAt { get { lock (_chunkStateLock) return _lastChunkAt; } }

    /// <summary>Latest STT health outcome (null = never probed).</summary>
    public bool? SttAvailable { get { lock (_chunkStateLock) return _sttAvailable; } }

    /// <summary>
    /// STT language in use — the shared voice language (2026-12-31; legacy
    /// <c>voice:stt:defaultLanguage</c> only without a shared setting). With <c>auto</c>
    /// (nemotron/whisper only), a chunk's persisted language is the language
    /// the sidecar DETECTED (its response language), falling back to this.
    /// </summary>
    public string Language => VoiceLanguageSetting.ResolveStt(null, _sttOptions, _languageSetting);

    /// <summary>Current snapshot (GET /api/state audioTodo block + toggle responses).</summary>
    public AudioTodoStateSnapshot Snapshot()
    {
        lock (_chunkStateLock)
            return new AudioTodoStateSnapshot(_enabled, _capturing, _lastChunkAt, _sttAvailable, Language,
                _includeSystemAudio, SystemAudioAvailable, _captureError, _systemAudioError);
    }

    // -- toggle (§5.4) -------------------------------------------------------------------------

    /// <summary>
    /// Arms/disarms the rolling capture. Enable lazy-probes the sidecar health (which
    /// lazy-starts it, §6.5) and starts the capture loop; disable cancels the loop and
    /// drains it with a bounded wait — the partial chunk buffer is dropped RAM-only
    /// (§6.1/§9). Every state change flips <see cref="EvaStateService.AudioRecording"/>
    /// and publishes <c>recording-state</c> + <c>audio-todo-state</c>.
    /// </summary>
    public async Task<AudioTodoStateSnapshot> SetEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_enabled == enabled)
                return Snapshot();

            if (enabled)
            {
                // Health probe first: the resolver lazy-starts the sidecar on first use
                // (§6.5). A failed probe does NOT block capture — chunks flush with
                // sttAvailable=false until the sidecar recovers. A cancelled probe leaves
                // the feature off.
                var stt = await ProbeSttAsync(ct).ConfigureAwait(false);
                lock (_chunkStateLock)
                    _sttAvailable = stt;
                _captureError = null;
                _systemAudioError = null;
                _enabled = true;
                StartLoop();
                _logger.LogInformation(
                    "Audio→TODO enabled (chunk {ChunkSeconds}s, STT language {Language}, sttAvailable {Stt})",
                    _options.ChunkSeconds, Language, stt);
            }
            else
            {
                _enabled = false;
                await StopLoopAsync().ConfigureAwait(false);
                _captureError = null;
                _systemAudioError = null;
                _logger.LogInformation("Audio→TODO disabled — capture stopped, partial chunk discarded");
            }

            SyncRecordingIndicator();
            PublishState();
            return Snapshot();
        }
        finally
        {
            _gate.Release();
        }
    }

    private void StartLoop()
    {
        var cts = _loopCts = new CancellationTokenSource();
        _capturing = true;
        _loopTask = Task.Run(() => RunCaptureLoopAsync(cts.Token));
    }

    private async Task StopLoopAsync()
    {
        _capturing = false;
        var cts = _loopCts;
        var task = _loopTask;
        _loopCts = null;
        _loopTask = null;
        cts?.Cancel();
        if (task is not null)
        {
            // Bounded drain — the loop's exit drops the partial chunk (RAM-only).
            var deadline = DateTime.UtcNow + DrainTimeout;
            while (!task.IsCompleted && DateTime.UtcNow < deadline)
                await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
            if (!task.IsCompleted)
                _logger.LogWarning(
                    "capture loop outlived the {Seconds}s drain — a wedged call may outlive the toggle; torn down at shutdown",
                    DrainTimeout.TotalSeconds);
        }
        // m6 (code review phase 5): dispose the CTS once drained. If the loop
        // is wedged past the deadline, defer disposal (disposing a token while
        // registrations are in flight is unsafe) — the process teardown owns it.
        if (cts is not null && (task is null || task.IsCompleted))
            cts.Dispose();
        _capturing = false; // a late first chunk must not leave the indicator on
    }

    /// <summary>
    /// The recording indicator mirrors the capture loop EXACTLY (§5.4: true only while
    /// capture is actually running) — flips are broadcast as <c>recording-state</c>.
    /// </summary>
    private void SyncRecordingIndicator()
    {
        if (_state.AudioRecording == _capturing)
            return;
        _state.SetAudioRecording(_capturing);
        _events.Publish(new ServerEvent(
            "recording-state",
            new { screenRecording = _state.ScreenRecording, audioRecording = _state.AudioRecording },
            DateTimeOffset.UtcNow));
    }

    private void PublishState()
    {
        DateTimeOffset? lastChunkAt;
        bool? sttAvailable;
        lock (_chunkStateLock)
        {
            lastChunkAt = _lastChunkAt;
            sttAvailable = _sttAvailable;
        }
        _events.Publish(new ServerEvent(
            "audio-todo-state",
            new
            {
                enabled = _enabled,
                capturing = _capturing,
                lastChunkAt,
                sttAvailable,
                language = Language,
                includeSystemAudio = _includeSystemAudio,
                systemAudioAvailable = SystemAudioAvailable,
                captureError = _captureError,
                systemAudioError = _systemAudioError,
            },
            DateTimeOffset.UtcNow));
    }

    private async Task<bool> ProbeSttAsync(CancellationToken ct)
    {
        try
        {
            await _client.GetHealthAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "voice sidecar health probe failed — capture continues, chunks will fail until it recovers");
            return false;
        }
    }

    // -- hosted lifecycle -------------------------------------------------------------------------

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // E2E seam (§13, QA only): AutoStart arms the feature at startup. The delay
        // knob (QA-only) lets the harness run its boot-sensitive assertions — the §6.5
        // lazy-sidecar proof and the worklog sync's batched-commit boundary — against a
        // DORMANT AudioTodo before capture arms. The stop knob (QA-only) releases the
        // microphone again after N seconds (the widget disables the Talk chip while
        // capture runs — shared mic). Production never reaches this path (the master
        // gate E2E.Enabled is false in every production config).
        if (_options.E2E.Enabled && _options.E2E.AutoStart)
        {
            try
            {
                if (_options.E2E.AutoStartDelaySeconds > 0)
                    await Task.Delay(TimeSpan.FromSeconds(_options.E2E.AutoStartDelaySeconds), stoppingToken)
                        .ConfigureAwait(false);
                await SetEnabledAsync(true, stoppingToken).ConfigureAwait(false);

                if (_options.E2E.AutoStopAfterSeconds > 0)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(_options.E2E.AutoStopAfterSeconds), stoppingToken)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // shutting down — the drain below owns the teardown
                    }
                    if (!stoppingToken.IsCancellationRequested)
                        await SetEnabledAsync(false, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // shutting down already
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "E2E AutoStart failed");
            }
        }

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // host shutdown — drain below
        }
        finally
        {
            // Graceful shutdown: stop capture cleanly, drop the partial chunk (RAM-only).
            try
            {
                await SetEnabledAsync(false, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Audio→TODO shutdown drain failed");
            }
        }
    }

    // -- capture loop --------------------------------------------------------------------------------

    /// <summary>
    /// The rolling capture loop: enumerate the microphone (or the E2E fixture), accumulate
    /// raw PCM, flush one chunk per <c>chunkSeconds</c> boundary. The loop restarts the
    /// enumeration after it ends on its own (fake providers finish immediately; real
    /// providers end on crash/watchdog) with a short backoff — the accumulated buffer
    /// carries across restarts, so chunks stay ~<c>chunkSeconds</c> long. Yields while a
    /// Talk recording holds the microphone (v1 collision policy, documented).
    /// </summary>
    private async Task RunCaptureLoopAsync(CancellationToken ct)
    {
        // RAM-only accumulator (§6.1/§9): raw PCM, never written to disk.
        var pcm = new MemoryStream();
        var chunkStartedAt = (DateTimeOffset?)null;
        var targetBytes = _options.ChunkSeconds * BytesPerSecond;

        while (!ct.IsCancellationRequested && _enabled)
        {
            // Talk collision: yield while the Talk recorder holds the provider.
            if (_microphone.IsRecording)
            {
                _logger.LogDebug("Audio→TODO yielding — a Talk recording holds the microphone");
                try { await Task.Delay(TalkYieldDelay, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            try
            {
                await foreach (var chunk in GetChunkSourceAsync(ct))
                {
                    if (!_capturing && !ct.IsCancellationRequested)
                        SetCapturing(true, error: null); // the device is back
                    chunkStartedAt ??= DateTimeOffset.UtcNow;
                    pcm.Write(chunk.Data.Span);

                    if (pcm.Length >= targetBytes)
                    {
                        await FlushAsync(pcm.GetBuffer().AsSpan(0, (int)pcm.Length).ToArray(),
                            chunkStartedAt.Value, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
                        pcm.SetLength(0); // RAM-only: the flushed chunk is gone (§9)
                        chunkStartedAt = null;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break; // toggle-off / shutdown — the finally-equivalent below drops the buffer
            }
            catch (AudioCaptureException ex) when (!ct.IsCancellationRequested)
            {
                // Honest state: the indicator goes off until audio flows again.
                if (_captureError != Code(ex))
                    _logger.LogWarning("audio capture unavailable ({Kind}): {Message}", ex.Kind, ex.Message);
                SetCapturing(false, Code(ex));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "rolling capture enumeration ended unexpectedly — restarting in {Delay}", RestartDelay);
                if (!ct.IsCancellationRequested)
                    SetCapturing(false, "failed");
            }

            if (ct.IsCancellationRequested || !_enabled)
                break;

            try { await Task.Delay(RestartDelay, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }

        // Toggle-off/shutdown exit: the partial chunk never leaves RAM (cleared with the
        // stream's last reference — §6.1: audio is never persisted).
        pcm.SetLength(0);
    }

    private void SetCapturing(bool capturing, string? error)
    {
        var changed = _capturing != capturing || _captureError != error;
        _capturing = capturing;
        _captureError = error;
        if (!changed)
            return;
        SyncRecordingIndicator();
        PublishState();
    }

    private static string Code(AudioCaptureException ex) => ex.Kind switch
    {
        AudioErrorKind.NoDevice => "noDevice",
        AudioErrorKind.AccessDenied => "accessDenied",
        AudioErrorKind.DeviceLost => "deviceLost",
        _ => "failed",
    };

    /// <summary>
    /// The chunk source: the E2E fixture when the seam is enabled (QA only — §13),
    /// otherwise the live microphone with a long-running session (no max-duration cap).
    /// </summary>
    private async IAsyncEnumerable<AudioChunk> GetChunkSourceAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (_options.E2E.Enabled && !string.IsNullOrWhiteSpace(_options.E2E.FixtureWavPath))
        {
            await foreach (var chunk in FixtureChunksAsync(_options.E2E.FixtureWavPath!, ct))
                yield return chunk;
            yield break;
        }

        // A fresh session reopens the loopback: forget the previous session's failure.
        if (_systemAudioError is not null)
        {
            _systemAudioError = null;
            PublishState();
        }

        await foreach (var chunk in _capture.CaptureMicrophoneAsync(ct, new MicrophoneCaptureOptions
        {
            SampleRateHz = CaptureSampleRateHz,
            Channels = CaptureChannels,
            MaxDuration = null, // rolling session: runs until the toggle turns off
            IncludeSystemAudio = _includeSystemAudio,
            SystemAudioFailed = ex =>
            {
                if (ct.IsCancellationRequested)
                    return;
                _systemAudioError = Code(ex);
                PublishState();
            },
            SystemAudioRestored = () =>
            {
                if (ct.IsCancellationRequested)
                    return;
                _systemAudioError = null;
                PublishState();
            },
        }))
            yield return chunk;
    }

    /// <summary>
    /// E2E fixture source (§13, config-gated): reads the fixture WAV, yields its PCM in
    /// 1-second slices with a small pacing delay, and repeats until cancelled — the
    /// SAME accumulate→flush→STT→persist path as live capture, so the QA pipeline is
    /// byte-for-byte the production pipeline.
    /// </summary>
    private async IAsyncEnumerable<AudioChunk> FixtureChunksAsync(
        string path, [EnumeratorCancellation] CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            byte[] wav;
            try
            {
                wav = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "E2E fixture WAV unreadable: '{Path}' — retrying in 5s", path);
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { yield break; }
                continue;
            }

            // Strip the canonical 44-byte RIFF header when present (WavWriter layout).
            var pcm = IsCanonicalWav(wav) ? wav[44..] : wav;
            if (pcm.Length == 0)
            {
                _logger.LogWarning("E2E fixture '{Path}' carries no PCM data — retrying in 5s", path);
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { yield break; }
                continue;
            }

            var format = $"audio/x-pcm;rate={CaptureSampleRateHz};channels={CaptureChannels};bits=16";
            var sliceBytes = CaptureSampleRateHz * CaptureChannels * CaptureBytesPerSample; // 1 s
            for (var offset = 0; offset < pcm.Length; offset += sliceBytes)
            {
                var length = Math.Min(sliceBytes, pcm.Length - offset);
                yield return new AudioChunk(pcm.AsMemory(offset, length), format);
                try { await Task.Delay(TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { yield break; }
            }
            // Repeat the fixture — rolling capture keeps recording until the toggle turns off.
        }
    }

    private static bool IsCanonicalWav(byte[] wav) =>
        wav.Length >= 44 &&
        wav[0] == (byte)'R' && wav[1] == (byte)'I' && wav[2] == (byte)'F' && wav[3] == (byte)'F' &&
        wav[8] == (byte)'W' && wav[9] == (byte)'A' && wav[10] == (byte)'V' && wav[11] == (byte)'E';

    // -- chunk flush (STT + transcript persistence) --------------------------------------------------

    /// <summary>
    /// One chunk boundary: trim trailing silence, transcribe (or answer from the E2E
    /// override), persist the transcript vault-first and announce it. Failures drop the
    /// chunk RAM-only and clear <c>sttAvailable</c> — the loop keeps capturing.
    /// </summary>
    private async Task FlushAsync(
        byte[] pcm, DateTimeOffset startedAt, DateTimeOffset endedAt, CancellationToken ct)
    {
        var audio = TrimTrailingSilence(pcm, CaptureSampleRateHz, CaptureChannels);
        if (audio.Length < (int)(MinChunkSeconds * BytesPerSecond))
        {
            _logger.LogDebug("chunk below the {MinSeconds}s floor after silence trim — dropped",
                MinChunkSeconds);
            return;
        }

        string text;
        string language;
        if (!string.IsNullOrWhiteSpace(_options.E2E.TranscriptOverride))
        {
            // E2E determinism (§13): the STT answer is injected — QA asserts exact text.
            text = _options.E2E.TranscriptOverride!;
            language = Language;
        }
        else
        {
            var wav = WavWriter.BuildWav(audio, CaptureSampleRateHz, CaptureChannels);
            TranscriptionResult result;
            try
            {
                result = await _client
                    .TranscribeAsync(wav, Language, ct)
                    .ConfigureAwait(false);
                lock (_chunkStateLock)
                    _sttAvailable = true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                lock (_chunkStateLock)
                    _sttAvailable = false;
                _logger.LogWarning(ex,
                    "chunk STT failed ({Bytes} bytes) — chunk dropped RAM-only, capture continues",
                    audio.Length);
                return;
            }
            text = result.Text;
            language = string.IsNullOrWhiteSpace(result.Language) ? Language : result.Language;
        }

        text = text.Trim();
        if (text.Length == 0)
        {
            _logger.LogDebug("chunk transcribed to empty text — nothing persisted");
            return;
        }

        var transcript = new VoiceTranscript(
            Guid.NewGuid().ToString("N"), startedAt, endedAt, language, text);

        // Vault first, cache after (§6.7) — batched commits (the sync/shutdown boundaries).
        await _transcripts.AppendAsync(transcript, ct).ConfigureAwait(false);

        lock (_chunkStateLock)
            _lastChunkAt = endedAt;
        _events.Publish(new ServerEvent(
            "voice-transcript",
            new
            {
                id = transcript.Id,
                text = transcript.Text,
                language = transcript.Language,
                startedAt = transcript.StartedAt,
                endedAt = transcript.EndedAt,
            },
            DateTimeOffset.UtcNow));
        PublishState();

        _logger.LogInformation(
            "transcript {Id} persisted ({Chars} chars, {Language}) — chunk window {Start:HH:mm:ss}→{End:HH:mm:ss}",
            transcript.Id, text.Length, language, startedAt, endedAt);
    }

    /// <summary>
    /// Trims trailing silence from raw PCM 16-bit audio: 50 ms RMS windows from the tail,
    /// cut while a window stays below <see cref="SilenceRmsThreshold"/> (≈ -56 dBFS);
    /// at least <see cref="MinKeptSeconds"/> of audio is kept so a short utterance that
    /// merely ENDS quietly is never eaten. Pure-silence buffers trim to zero (the flush
    /// floor then drops them — no pointless STT calls). Internal for tests.
    /// </summary>
    internal static byte[] TrimTrailingSilence(
        byte[] pcm, int sampleRateHz, int channels = CaptureChannels)
    {
        var bytesPerSampleFrame = channels * CaptureBytesPerSample;
        var windowBytes = Math.Max(bytesPerSampleFrame,
            (int)(sampleRateHz * bytesPerSampleFrame * SilenceWindowSeconds));
        if (pcm.Length <= windowBytes)
            return pcm;

        var minKeptBytes = (int)(MinKeptSeconds * sampleRateHz * bytesPerSampleFrame);
        var trimPoint = pcm.Length;
        while (trimPoint - windowBytes >= minKeptBytes &&
               WindowRms(pcm, trimPoint - windowBytes, windowBytes) < SilenceRmsThreshold)
            trimPoint -= windowBytes;

        var kept = trimPoint == pcm.Length ? pcm : pcm[..trimPoint];

        // The min-kept floor protects a short utterance that ENDS quietly — but if the
        // ENTIRE kept head is itself below the silence threshold (a pure-silence chunk),
        // nothing was said: return empty so the flush floor drops it without an STT call.
        return WindowRms(kept, 0, kept.Length) < SilenceRmsThreshold ? [] : kept;
    }

    /// <summary>RMS of one PCM 16-bit window, normalized to 0..1.</summary>
    private static double WindowRms(byte[] pcm, int offset, int length)
    {
        var sumSquares = 0.0;
        var samples = length / CaptureBytesPerSample;
        for (var i = 0; i < samples; i++)
        {
            var sample = pcm[offset + i * CaptureBytesPerSample] | (pcm[offset + i * CaptureBytesPerSample + 1] << 8);
            var normalized = sample / 32768.0;
            sumSquares += normalized * normalized;
        }
        return samples == 0 ? 0.0 : Math.Sqrt(sumSquares / samples);
    }

    /// <summary>RMS window length for the trailing-silence scan (seconds).</summary>
    internal const double SilenceWindowSeconds = 0.05;

    /// <summary>Silence threshold (normalized RMS ≈ -56 dBFS).</summary>
    internal const double SilenceRmsThreshold = 0.0015;

    /// <summary>Audio kept even when the tail scan would cut more (seconds).</summary>
    internal const double MinKeptSeconds = 0.4;
}
