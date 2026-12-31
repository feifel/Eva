using Eva.Backend.Abstractions;
using Eva.Backend.Services.Audio;
using Eva.Backend.Services.State;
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
    /// <summary>Languages the sidecar contract accepts for TTS (§10: EN/DE selectable;
    /// §6.5 Wave-4 decision 2026-12-25: the DEFAULT is <c>de</c> — user-verified that DE
    /// conditioning pronounces English text correctly, so no auto/detection exists).
    /// "auto" is an STT-only concept — TTS always speaks a concrete language.</summary>
    public static readonly IReadOnlyList<string> SupportedLanguages = ["en", "de"];

    /// <summary>
    /// STT languages the sidecar contract accepts (§10: EN default, DE selectable).
    /// Wave 1 (2026-12-25): <c>auto</c> — the engine detects the language itself
    /// (Nemotron's language-ID prompt; faster-whisper's native detection) and the
    /// sidecar response then reports the DETECTED code instead of "auto".
    /// </summary>
    public static readonly IReadOnlyList<string> SupportedSttLanguages = ["en", "de", "auto"];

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
    /// "configurable"); null → <see cref="SttDefaultLanguage"/>. Mutated only
    /// under <see cref="_sessionGate"/>.
    /// </summary>
    private string? _recordingLanguage;

    private readonly VoiceSttOptions _sttOptions;
    private readonly VoiceLanguageSetting? _languageSetting;
    private readonly VoiceNameSetting? _voiceName;
    private readonly EvaEventHub? _events;

    /// <summary>Live-STT relay of the CURRENT recording (null = batch only). Mutated
    /// only under <see cref="_sessionGate"/>; read lock-free for the live-text state.</summary>
    private volatile LiveTranscriptionRelay? _relay;

    public VoiceService(
        IMicrophoneCapture capture,
        IVoiceSidecarHost sidecar,
        VoiceSidecarClient client,
        IAudioPlayback playback,
        VoiceSidecarOptions options,
        VoiceSttOptions sttOptions,
        ILogger<VoiceService> logger,
        VoiceLanguageSetting? languageSetting = null,
        EvaEventHub? events = null,
        VoiceNameSetting? voiceName = null)
    {
        _voiceName = voiceName;
        _languageSetting = languageSetting;
        _events = events;
        _capture = capture;
        _sidecar = sidecar;
        _client = client;
        _playback = playback;
        _options = options;
        _sttOptions = sttOptions;
        _log = logger;
    }

    // -- state (§5.1/§5.4 UI indicators) ------------------------------------------

    public bool IsRecording => _recordingActive && _capture.IsRecording;

    public bool SidecarRunning => _sidecar.IsRunning;

    public TimeSpan Elapsed => _recordingActive ? _capture.Elapsed : TimeSpan.Zero;

    public float PeakLevel => _recordingActive ? _capture.PeakLevel : 0f;

    /// <summary>Default TTS voice for the CURRENT shared language (an explicitly
    /// configured <c>voice:sidecar:defaultVoice</c> wins).</summary>
    public string DefaultVoice => ResolveVoice(null, DefaultLanguage);

    /// <summary>The shared app-wide voice language (<c>voice:language</c> / settings
    /// <c>voiceLanguage</c>) — what TTS speaks when a request names no language.</summary>
    public string DefaultLanguage => _languageSetting?.Current ?? _options.DefaultLanguage;

    /// <summary>Explicit request voice wins; else the user setting (voiceName); else the configured
    /// voice:sidecar:defaultVoice; else nina (never language-dependent). Without a shared setting wired in
    /// (unit-test constructions) the legacy single default applies.</summary>
    internal string ResolveVoice(string? requested, string language)
    {
        if (!string.IsNullOrWhiteSpace(requested))
            return requested.Trim();
        if (_languageSetting is null)
            return _options.DefaultVoice;
        return _voiceName?.Current ?? _options.ConfiguredVoice ?? VoiceLanguageSetting.DefaultVoice;
    }

    /// <summary>Live transcript of the running recording (empty when none/batch).</summary>
    public LiveTranscriptSnapshot LiveText => _relay?.Current ?? LiveTranscriptSnapshot.Empty;

    /// <summary>The STT language for a request: explicit wins, else the shared setting.
    /// <c>auto</c> has no meaning for tinyasr (ONE concrete language per recognition) —
    /// it resolves to the shared language there; other engines keep engine detection.</summary>
    public string ResolveSttLanguage(string? requested) =>
        VoiceLanguageSetting.ResolveStt(requested, _sttOptions, _languageSetting);

    /// <summary>
    /// STT default language (Wave 1 addendum, 2026-12-25): <c>auto</c> unless
    /// configured to <c>en</c>/<c>de</c> (<c>voice:stt:defaultLanguage</c>).
    /// With <c>auto</c> the engine detects the language and the sidecar
    /// response reports the DETECTED code. TTS keeps the concrete
    /// <see cref="DefaultLanguage"/> (en/de only — "auto" is not speakable).
    /// </summary>
    public string SttDefaultLanguage => _languageSetting?.Current ?? _sttOptions.DefaultLanguage;

    // -- Talk flow (§5.2): record → STT → transcript -------------------------------

    /// <summary>
    /// Starts microphone capture. <paramref name="language"/> optionally selects the STT
    /// language for the upcoming transcription (m10, §6.5 "configurable"; null →
    /// <see cref="SttDefaultLanguage"/> — Wave 1 addendum: <c>auto</c> detection by
    /// default, NOT the shared TTS default) — validated against the sidecar's
    /// supported list.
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

            // A stale relay (recording that expired on its own and was never stopped).
            if (_relay is { } stale)
            {
                _relay = null;
                await stale.DisposeAsync().ConfigureAwait(false);
            }

            // The language is fixed for the whole recording (also for the live pack).
            var sttLanguage = ResolveSttLanguage(language);
            // tinyasr recognises ONE concrete language: reject at START (400 via
            // ArgumentException), not after the user has finished speaking.
            if (_sttOptions.Engine == "tinyasr" && !VoiceLanguageSetting.Supported.Contains(sttLanguage))
                throw new ArgumentException(
                    $"STT engine tinyasr needs a concrete language (en|de), got '{sttLanguage}'");
            LiveTranscriptionRelay? relay = null;
            if (_sttOptions.Streaming && _sttOptions.Engine == "tinyasr" && sttLanguage != "auto")
                relay = new LiveTranscriptionRelay(_client, sttLanguage, _log, s => PublishLive(s));

            // 120 s hard cap per recording (§5.2 Talk); the capture provider enforces it.
            try
            {
                await _capture.StartAsync(new MicrophoneCaptureOptions
                {
                    SampleRateHz = 16000,
                    Channels = 1,
                    MaxDuration = VoiceSidecarOptions.RecordCap,
                    PcmBlockSink = relay is null ? null : relay.Enqueue,
                }, ct).ConfigureAwait(false);
            }
            catch
            {
                if (relay is not null)
                    await relay.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            relay?.Start();
            _relay = relay;
            _recordingActive = true;
            _recordingLanguage = sttLanguage;
            _log.LogInformation("voice recording started (cap {Cap}s, language {Language})",
                VoiceSidecarOptions.RecordCap.TotalSeconds, _recordingLanguage ?? SttDefaultLanguage);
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
        LiveTranscriptionRelay? relay = null;
        try
        {
            relay = _relay;
            _relay = null;
            if (!_recordingActive)
                throw new InvalidOperationException("No recording in progress");
            _recordingActive = false;
            // Wave 1 addendum (2026-12-25): no per-recording pick → the STT
            // default (auto — engine detection), NOT the shared TTS default.
            language = _recordingLanguage ?? ResolveSttLanguage(null); // m10: per-recording selection
            _recordingLanguage = null;
            result = await _capture.StopAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            if (relay is not null)
                await relay.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            _sessionGate.Release();
        }

        // Capture stopped — the sidecar call may be cancelled by the caller without
        // orphaning anything: the process host owns it (idle auto-stop / kill-by-PID).
        try
        {
            // Honesty upgrade (2026-12-25 live-test report): a SILENT capture (muted or
            // unplugged mic, wrong default device) must not surface as the misleading
            // "No speech detected" — measure the energy FIRST. Silence skips the STT call
            // entirely (the model would only confirm what the measurement already shows)
            // and answers with <see cref="TranscriptionResult.Silent"/> so the UI can say
            // "captured silence — check your microphone". §6.1: the analysis runs on the
            // RAM buffer; nothing is written anywhere.
            var analysis = WavSilence.Analyze(result.Wav);
            if (analysis.IsSilent)
            {
                _log.LogWarning(
                    "captured silence ({Duration:n1}s, RMS {Rms:n1} dBFS, peak {Peak:n1} dBFS, threshold {Threshold:n0}) — " +
                    "check the microphone (muted/unplugged/wrong default device?); skipping STT (§6.5 honesty)",
                    result.Duration.TotalSeconds, analysis.RmsDbfs, analysis.PeakDbfs,
                    WavSilence.SilenceRmsDbfsThreshold);
                if (relay is not null)
                    await relay.DisposeAsync().ConfigureAwait(false);
                relay = null;
                PublishLive(LiveTranscriptSnapshot.Empty, force: true);
                return new TranscriptionResult(
                    string.Empty, language, result.Duration.TotalSeconds, Silent: true);
            }

            // Live path (2026-12-31): the engine has been transcribing while we
            // recorded - stop only flushes it (finish -> final, typically < 0.5 s).
            // Anything unusable (engine without streaming, socket drop, audio not
            // fully relayed) falls through to the batch upload of the buffered WAV.
            if (relay is not null)
            {
                try
                {
                    var live = await relay.CompleteAsync(Math.Max(0, result.Wav.Length - Eva.Backend.Services.Audio.WavWriter.HeaderSize), ct)
                        .ConfigureAwait(false);
                    if (live is not null)
                    {
                        _log.LogInformation(
                            "live-transcribed {Duration:n1}s of audio -> {Length} chars (stop->final path)",
                            result.Duration.TotalSeconds, live.Text.Length);
                        return new TranscriptionResult(live.Text, live.Language,
                            result.Duration.TotalSeconds);
                    }
                    _log.LogInformation("live STT unusable ({Reason}) - batch transcription",
                        relay.Failure ?? "incomplete audio");
                }
                finally
                {
                    await relay.DisposeAsync().ConfigureAwait(false);
                    PublishLive(LiveTranscriptSnapshot.Empty, force: true);
                }
            }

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

    /// <summary>Min spacing of live SSE frames (the state endpoint always has the latest).</summary>
    internal static readonly TimeSpan LivePublishInterval = TimeSpan.FromMilliseconds(200);

    private long _lastLivePublishTicks;

    /// <summary>Throttled to >= 200 ms between frames; the final/empty snapshot
    /// (<paramref name="force"/>) always goes out.</summary>
    private void PublishLive(LiveTranscriptSnapshot snapshot, bool force = false)
    {
        if (_events is null)
            return;
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastLivePublishTicks);
        if (!force && now - last < LivePublishInterval.TotalMilliseconds)
            return;
        Interlocked.Exchange(ref _lastLivePublishTicks, now);
        _events.Publish(new ServerEvent("voice-partial", new
        {
            committed = snapshot.Committed,
            draft = snapshot.Draft,
            version = snapshot.Version,
        }, DateTimeOffset.UtcNow));
    }

    // -- STT passthrough for uploads (POST /api/voice/transcribe) ----------------------

    /// <summary>
    /// Transcribes an uploaded WAV (RAM-only). Lazy-starts the sidecar on first use
    /// through the client's base-URL resolver (§6.5). NOTE: no silence gate here — the
    /// upload surface is an API/test seam where the CALLER chose the file (a silent
    /// upload is the caller's data, and the QA harness drives it with fixtures); the
    /// widget-facing paths (<see cref="StopRecordingAsync"/> and
    /// <see cref="TranscribeAudioAsync"/>) carry the honesty gate.
    /// </summary>
    public Task<TranscriptionResult> TranscribeAsync(
        ReadOnlyMemory<byte> wav, string language, CancellationToken ct = default) =>
        _client.TranscribeAsync(wav.ToArray(), ResolveSttLanguage(language), ct);

    /// <summary>
    /// On-demand STT of RAM-only audio (the ▾ "Speech to text" attachment seam):
    /// the same honesty gate as the Talk stop path — a silent attachment
    /// surfaces as <see cref="TranscriptionResult.Silent"/> (no sidecar call)
    /// instead of a misleading empty transcript. <paramref name="language"/>
    /// null/blank → <see cref="SttDefaultLanguage"/> (Wave 1 addendum: auto by
    /// default — NOT the shared TTS default).
    /// </summary>
    public async Task<TranscriptionResult> TranscribeAudioAsync(
        byte[] wav, string? language, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wav);
        var resolvedLanguage = ResolveSttLanguage(language);

        var analysis = WavSilence.Analyze(wav);
        if (analysis.IsSilent)
        {
            _log.LogWarning(
                "attachment audio is silence (RMS {Rms:n1} dBFS, peak {Peak:n1} dBFS, threshold {Threshold:n0}) — " +
                "the capture that produced it was silent; skipping STT (§6.5 honesty)",
                analysis.RmsDbfs, analysis.PeakDbfs, WavSilence.SilenceRmsDbfsThreshold);
            return new TranscriptionResult(
                string.Empty, resolvedLanguage, EstimateWavDurationSeconds(wav), Silent: true);
        }

        return await _client.TranscribeAsync(wav, resolvedLanguage, ct).ConfigureAwait(false);
    }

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
        var resolvedLanguage = string.IsNullOrWhiteSpace(language) ? DefaultLanguage : language.Trim();
        var resolvedVoice = ResolveVoice(voice, resolvedLanguage);

        var speech = await _client.SpeakAsync(input, resolvedVoice, resolvedLanguage,
            speed ?? 1.0, ct).ConfigureAwait(false);

        if (!play)
            return new SpeakOutcome(false, resolvedVoice, resolvedLanguage,
                speech.SampleRateHz, EstimateWavDurationSeconds(speech.Wav), speech.Wav);

        bool played;
        try
        {
            played = await _playback.PlayAsync(speech.Wav, ct).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new VoiceSidecarException(500, $"failed to stage audio for playback: {ex.Message}");
        }

        if (!played)
            throw new VoiceSidecarException(503,
                "no audio output available (player or output device) — cannot play the spoken text");

        return new SpeakOutcome(true, resolvedVoice, resolvedLanguage,
            speech.SampleRateHz, EstimateWavDurationSeconds(speech.Wav), null);
    }

    /// <summary>
    /// Streaming Read-aloud (§6.5 CR 2026-12-25, Wave 2 rework + Wave 3
    /// frame-level blocks): the sidecar streams ONE COMPLETE WAV chunk per
    /// ≥320 ms audio block (chunked transfer-encoding) while later frames are
    /// still being synthesized — this backend is chunk-agnostic and just feeds
    /// whatever the sidecar sends.
    ///
    /// Wave 2 (gapless): when a continuous stream player is available
    /// (<see cref="IAudioPlayback.OpenStream"/>, e.g. <c>pw-cat</c> on Linux), the
    /// PCM is fed into ONE long-lived player — pre-buffered by
    /// <see cref="VoiceSidecarOptions.PlaybackPrebufferMs"/> so the device never
    /// starves — removing the per-spawn/teardown boundary pause of the old
    /// <see cref="IAudioPlayback.PlayAsync"/> + WaitUntilIdle sequence. When no
    /// continuous player exists it falls back to the legacy per-chunk path
    /// (sequenced, no overlap). Libra-TTS is single-instance, so synthesis is
    /// strictly sequential either way.
    ///
    /// With <paramref name="play"/> false the chunk PCM payloads are
    /// concatenated into ONE WAV — the existing passthrough contract shape
    /// (tests / later browser path).
    ///
    /// Cancellation: the caller's token aborts the HTTP request AND stops the
    /// playback this call started ("stop = stop playback + abort HTTP request").
    /// m4 (review follow-up): any OTHER failure (mid-stream truncation, sidecar
    /// death, no-player) also stops playback before rethrowing — audio never
    /// outlives a failed read-aloud.
    /// Note: <see cref="IAudioPlayback.StopAllAsync"/> kills ALL tracked players —
    /// Read-aloud is the only playback consumer in the app, so a cancelled or
    /// failed streaming read also ends any other in-flight read-aloud (by design).
    /// </summary>
    public async Task<SpeakOutcome> SpeakStreamAsync(
        string input, string? voice, string? language, double? speed, bool play, CancellationToken ct = default)
    {
        var resolvedLanguage = string.IsNullOrWhiteSpace(language) ? DefaultLanguage : language.Trim();
        var resolvedVoice = ResolveVoice(voice, resolvedLanguage);

        var sampleRateHz = 0;
        long pcmBytes = 0;
        // play=false: collect the sentence PCM payloads (canonical header stripped)
        // and rebuild ONE WAV at the end.
        var pcm = play ? null : new MemoryStream();

        // Wave 2 (gapless): one continuous stream player, opened lazily on the first
        // chunk. `useLegacy` (OpenStream returned null) keeps the old per-sentence
        // PlayAsync + WaitUntilIdle sequence; otherwise PCM is pre-buffered and fed
        // into the single long-lived player (no per-sentence process boundary).
        IAudioStreamPlayer? stream = null;
        var streamTried = false;
        var useLegacy = false;
        var streamStarted = false;
        var preBuffer = new MemoryStream();

        // m2 (Wave-2 review): a mid-stream device failure (broken pipe, player
        // killed externally) must surface as the typed §6.5 503 error object —
        // endpoints map that to their standard error shape, never an unhandled
        // 500. Cancellation (OperationCanceledException) is NOT wrapped: it
        // keeps its existing stop-and-rethrow semantics.
        async Task WriteContinuousAsync(ReadOnlyMemory<byte> data)
        {
            try
            {
                await stream!.WriteAsync(data, ct).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                throw new VoiceSidecarException(503,
                    $"continuous playback device failed: {ex.Message}", ex);
            }
        }

        try
        {
            await _client.SpeakStreamAsync(input, resolvedVoice, resolvedLanguage, speed ?? 1.0,
                async (chunk, chunkCt) =>
                {
                    var (rate, payload) = SplitCanonicalWavChunk(chunk);
                    if (sampleRateHz == 0)
                        sampleRateHz = rate;
                    else if (rate != sampleRateHz)
                        throw new VoiceSidecarException(502,
                            "voice sidecar stream changed sample rate mid-sentence");
                    pcmBytes += payload.Length;

                    if (!play)
                    {
                        pcm!.Write(payload);
                        return;
                    }

                    if (!streamTried)
                    {
                        streamTried = true;
                        stream = _playback.OpenStream(rate);
                        useLegacy = stream is null;
                    }

                    if (useLegacy)
                    {
                        // Legacy per-sentence path: play N while synthesizing N+1 —
                        // wait for the previous player to finish, then start this one.
                        await _playback.WaitUntilIdleAsync(ct).ConfigureAwait(false);
                        var played = await _playback.PlayAsync(chunk, chunkCt).ConfigureAwait(false);
                        if (!played)
                            throw new VoiceSidecarException(503,
                                "no audio output available (player or output device) — cannot play the spoken text");
                        return;
                    }

                    // Continuous path: buffer until the pre-buffer cushion is full,
                    // then start the single player and feed it every payload in order.
                    preBuffer.Write(payload, 0, payload.Length);
                    var cushion = (long)rate * WavWriter.BytesPerSample * _options.PlaybackPrebufferMs / 1000;
                    if (!streamStarted)
                    {
                        if (preBuffer.Length >= cushion)
                        {
                            await WriteContinuousAsync(
                                preBuffer.GetBuffer().AsMemory(0, (int)preBuffer.Length));
                            streamStarted = true;
                            preBuffer.SetLength(0);
                        }
                        // else: keep buffering (also covers a stream shorter than the cushion)
                    }
                    else
                    {
                        await WriteContinuousAsync(payload);
                    }
                }, ct).ConfigureAwait(false);

            if (play && stream is not null)
            {
                // Flush anything still buffered (stream shorter than the cushion),
                // then let the player drain and exit.
                if (!streamStarted && preBuffer.Length > 0)
                {
                    await WriteContinuousAsync(
                        preBuffer.GetBuffer().AsMemory(0, (int)preBuffer.Length));
                    streamStarted = true;
                }
                try
                {
                    await stream.CompleteAsync(ct).ConfigureAwait(false);
                }
                catch (IOException ex)
                {
                    // m2: a device that dies mid-drain is the same failure class
                    // as a mid-stream write failure — typed 503, never a raw 500.
                    throw new VoiceSidecarException(503,
                        $"continuous playback device failed while draining: {ex.Message}", ex);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await _playback.StopAllAsync().ConfigureAwait(false); // stop = stop playback
            throw;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // m4 (review follow-up): a mid-stream failure (502 truncation, sidecar
            // death, no-player 503, sample-rate change) must not leave audio
            // playing — same documented global-stop semantics as the cancel path.
            await _playback.StopAllAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            // Release the continuous player (its process handle on Linux). CompleteAsync
            // already stopped it on success; StopAllAsync cancelled it on failure. This
            // only disposes the object — idempotent, never throws.
            if (stream is not null)
                await stream.DisposeAsync().ConfigureAwait(false);
        }

        if (sampleRateHz == 0)
            throw new VoiceSidecarException(502, "voice sidecar streamed no audio");
        var durationSeconds = (double)pcmBytes / (sampleRateHz * WavWriter.BytesPerSample);

        if (!play)
            return new SpeakOutcome(false, resolvedVoice, resolvedLanguage, sampleRateHz,
                durationSeconds, WavWriter.BuildWav(pcm!.ToArray(), sampleRateHz, 1));

        return new SpeakOutcome(true, resolvedVoice, resolvedLanguage, sampleRateHz,
            durationSeconds, null);
    }

    /// <summary>
    /// Splits a canonical WAV chunk (RIFF + fmt 16 B + data — the layout both
    /// Python's <c>wave</c> and <see cref="WavWriter"/> emit) into its sample
    /// rate and PCM payload. Strict: anything else is a contract violation.
    /// </summary>
    internal static (int SampleRateHz, byte[] Pcm) SplitCanonicalWavChunk(byte[] chunk)
    {
        if (chunk.Length < 44 ||
            chunk[0] != (byte)'R' || chunk[1] != (byte)'I' || chunk[2] != (byte)'F' || chunk[3] != (byte)'F' ||
            chunk[8] != (byte)'W' || chunk[9] != (byte)'A' || chunk[10] != (byte)'V' || chunk[11] != (byte)'E')
            throw new VoiceSidecarException(502,
                "malformed WAV chunk from voice sidecar (missing RIFF/WAVE header)");
        var riffSize = BitConverter.ToInt32(chunk, 4);
        var dataSize = BitConverter.ToInt32(chunk, 40);
        if (riffSize + 8 != chunk.Length || dataSize < 0 || 44 + dataSize != chunk.Length ||
            chunk[36] != (byte)'d' || chunk[37] != (byte)'a' || chunk[38] != (byte)'t' || chunk[39] != (byte)'a')
            throw new VoiceSidecarException(502,
                "malformed WAV chunk from voice sidecar (inconsistent sizes)");
        var sampleRate = BitConverter.ToInt32(chunk, 24);
        if (sampleRate <= 0)
            throw new VoiceSidecarException(502,
                "malformed WAV chunk from voice sidecar (sample rate)");
        var pcm = new byte[dataSize];
        Buffer.BlockCopy(chunk, 44, pcm, 0, dataSize);
        return (sampleRate, pcm);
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
        // STT validation (§6.5): "auto" accepted since Wave 1 — the sidecar
        // detects the language and reports the detected code in the response.
        if (language is not null && !SupportedSttLanguages.Contains(language.Trim(), StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"unsupported language '{language}'; supported: {string.Join(", ", SupportedSttLanguages)}");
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