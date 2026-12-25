using Eva.Backend.Abstractions;
using Eva.Backend.Services.Audio;
using Eva.Backend.Services.Capture;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Voice;

namespace Eva.Backend.Services.Attachments;

/// <summary>One bullseye cache item (the GET /api/bullseye/cache row).</summary>
/// <param name="DurationSeconds">Cached audio length — audio items only (null for images).</param>
public sealed record BullseyeCacheItemDto(
    string Id,
    string Kind,
    DateTimeOffset CreatedAt,
    double AgeSeconds,
    long SizeBytes,
    double? DurationSeconds = null);

/// <summary>
/// ◎ Bullseye (§5.2/§5.4, CR 2026-12-25): ambient capture while ON — a rolling
/// microphone ring (<c>bullseye:audioRingMinutes</c>, default 10, 16 kHz mono PCM,
/// oldest samples dropped when full) plus a screenshot ring (every
/// <c>bullseye:screenshotSeconds</c>, default 10, capped at <c>bullseye:maxScreenshots</c>,
/// default 80, oldest dropped). BOTH rings are RAM-only (§6.1) — nothing is persisted
/// unless the user picks a cached item into the attachment list and acts on it.
///
/// Linux honesty: without a screen-capture implementation the screenshot loop degrades
/// visibly (the first failure is logged once; the audio ring keeps running) — the ring
/// simply never gets what capture is unavailable. Never fakes.
///
/// One microphone owner: 409 while a ● record is active (and vice versa —
/// <see cref="MicOwnerArbiter"/>); a Talk recording holding the provider also blocks
/// start, and starting Talk during a running bullseye gets the provider's 409.
/// </summary>
public sealed class BullseyeService : IDisposable
{
    private const int SampleRateHz = 16_000;
    private const int Channels = 1;

    /// <summary>Backoff before a crashed/ended enumeration is restarted (AudioTodoService pattern).</summary>
    private static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(2);

    /// <summary>Bounded drain budget for the two loops on stop.</summary>
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(3);

    private readonly AttachmentMediaSeam _seam;
    private readonly AttachmentStore _store;
    private readonly AttachmentOptions _options;
    private readonly CaptureOptions _captureOptions;
    private readonly MicOwnerArbiter _arbiter;
    private readonly EvaEventHub _events;
    private readonly SystemAudioOptIn? _optIn;
    private readonly ILogger<BullseyeService> _logger;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly PcmRing _audioRing;
    private readonly ScreenshotRing _screenshots;
    private readonly string _audioCacheId;
    private volatile bool _active;
    private volatile string? _systemAudioError;
    private volatile string? _screenshotError;
    private CancellationTokenSource? _cts;
    private Task? _audioTask;
    private Task? _screenshotTask;
    private bool _disposed;

    public BullseyeService(
        AttachmentMediaSeam seam,
        AttachmentStore store,
        AttachmentOptions options,
        CaptureOptions captureOptions,
        MicOwnerArbiter arbiter,
        EvaEventHub events,
        ILogger<BullseyeService> logger,
        SystemAudioOptIn? optIn = null)
    {
        _seam = seam;
        _store = store;
        _options = options;
        _captureOptions = captureOptions;
        _arbiter = arbiter;
        _events = events;
        _logger = logger;
        _optIn = optIn;
        _audioRing = new PcmRing(
            TimeSpan.FromMinutes(options.BullseyeAudioRingMinutes), SampleRateHz, Channels);
        _screenshots = new ScreenshotRing(options.BullseyeMaxScreenshots);
        _audioCacheId = Guid.NewGuid().ToString("N");
    }

    /// <summary>True while the bullseye is ON (the widget/tray indicator).</summary>
    public bool IsActive => _active;

    /// <summary>Stable id of the audio-ring cache item (the pick path resolves it).</summary>
    public string AudioCacheId => _audioCacheId;

    /// <summary>Starts the ambient capture. Idempotent (a second start is a no-op).</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_active)
                return;
            if (_arbiter.RecordingActive)
                throw new MicOwnerConflictException("a recording is in progress — one microphone owner at a time (§5.4)");
            if (_seam.Recorder.IsRecording)
                throw new MicOwnerConflictException("a Talk recording holds the microphone");
            if (!_arbiter.TryBeginBullseye())
                throw new MicOwnerConflictException("the microphone is owned by another capture session");

            _active = true;
            _systemAudioError = null;
            _screenshotError = null;

            var cts = _cts = new CancellationTokenSource();
            _audioTask = Task.Run(() => RunAudioLoopAsync(cts.Token));
            _screenshotTask = Task.Run(() => RunScreenshotLoopAsync(cts.Token));
            PublishState();
            _logger.LogInformation(
                "◎ bullseye ON — audio ring {Minutes} min + screenshots every {Seconds}s (RAM-only, §6.1)",
                _options.BullseyeAudioRingMinutes, _options.BullseyeScreenshotSeconds);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Stops the ambient capture (idempotent). The rings KEEP their contents for
    /// pick-from-cache until the process exits or the next start tops them up — RAM-only
    /// either way (§6.1). The partial ring is never written anywhere.
    /// </summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_active)
                return;

            _active = false;
            var cts = _cts;
            var audio = _audioTask;
            var screenshots = _screenshotTask;
            _cts = null;
            _audioTask = null;
            _screenshotTask = null;
            cts?.Cancel();

            var loopsDrained = true;
            foreach (var task in new[] { audio, screenshots })
            {
                if (task is null)
                    continue;
                var deadline = DateTime.UtcNow + DrainTimeout;
                while (!task.IsCompleted && DateTime.UtcNow < deadline)
                    await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
                if (!task.IsCompleted)
                {
                    loopsDrained = false;
                    _logger.LogWarning("a bullseye loop outlived the {Seconds}s drain — it ends with the process",
                        DrainTimeout.TotalSeconds);
                }
            }

            // Review N3: dispose the captured CTS once the loops have finished — a
            // wedged loop leaves it to the process teardown (AudioTodoService m6
            // pattern: never dispose a CTS a running task could still touch).
            if (cts is not null && loopsDrained)
                cts.Dispose();

            _arbiter.EndBullseye();
            PublishState();
            _logger.LogInformation("◎ bullseye OFF — rings kept in RAM for pick-from-cache until the next start");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The cache listing (oldest first): the audio ring (if any) + the screenshots.</summary>
    public IReadOnlyList<BullseyeCacheItemDto> Cache()
    {
        var now = DateTimeOffset.UtcNow;
        var items = new List<BullseyeCacheItemDto>();

        // COPY-FREE stats (review M2): the cache listing is polled (Wave 4) — it must
        // never copy the ring. Snapshot() stays the pick-path copy (PcmRing.Pick below).
        var audio = _audioRing.Stats();
        if (audio.Bytes > 0)
        {
            items.Add(new BullseyeCacheItemDto(
                _audioCacheId, "audio", audio.OldestAt,
                Math.Max(0, (now - audio.OldestAt).TotalSeconds),
                audio.Bytes,
                Math.Round(audio.DurationSeconds, 1)));
        }

        foreach (var shot in _screenshots.Snapshot())
            items.Add(new BullseyeCacheItemDto(
                shot.Id, "image", shot.CreatedAt,
                Math.Max(0, (now - shot.CreatedAt).TotalSeconds),
                shot.SizeBytes));

        return items;
    }

    /// <summary>
    /// Picks a cached item into the attachment list. Audio: one contiguous SNAPSHOT of the
    /// ring (a bounded copy — the ring keeps writing, so a shared reference would mutate
    /// under the attachment). Screenshots: the PNG bytes are SHARED (immutable once
    /// produced — zero copy). The cache item itself stays (a pick is non-destructive).
    /// Throws <see cref="KeyNotFoundException"/> for an unknown id and
    /// <see cref="MicOwnerConflictException"/> when the audio ring is still empty.
    /// </summary>
    public AttachmentItem Pick(string id)
    {
        if (string.Equals(id, _audioCacheId, StringComparison.Ordinal))
        {
            var snapshot = _audioRing.Snapshot();
            if (!snapshot.HasData)
                throw new MicOwnerConflictException("the audio ring is empty — nothing cached yet");

            // The ring retains RAW 16 kHz mono s16 PCM (RAM efficiency); the pick now
            // makes TWO full copies (~38 MB at the default 10-min ring — ring snapshot
            // + the WAV payload; fine for a user-initiated pick, span-based building is
            // a deferred optimisation). The attachment is a COMPLETE WAV, exactly what
            // ● record files (PcmRing's contract: "consumers re-header it as WAV").
            // Without this wrap the cached bytes were headerless PCM and every
            // downstream consumer (▾ speech-to-text, chat, todo) rejected them —
            // live-tested 2026-12-25: the sidecar answered 400 "could not decode
            // audio (not a supported WAV/PCM file)".
            var wav = WavWriter.BuildWav(snapshot.Data, SampleRateHz, Channels);
            return _store.Add(AttachmentKind.Audio, wav, AttachmentSource.CachePick);
        }

        if (_screenshots.TryFind(id, out var shot))
            return _store.Add(AttachmentKind.Image, shot.Png, AttachmentSource.CachePick);

        throw new KeyNotFoundException($"cache item '{id}' not found");
    }

    // -- loops (never-throw) --------------------------------------------------------------------

    /// <summary>
    /// The rolling microphone loop: enumerate the fixture/live provider, accumulate into
    /// the ring. Enumeration ends on crash/watchdog (or immediately for fakes) — restart
    /// with a short backoff, like the Audio→TODO loop. System-audio failures degrade
    /// honestly (<c>systemAudioError</c> in the state event); the ring keeps microphone audio.
    /// </summary>
    private async Task RunAudioLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await foreach (var chunk in _seam.Mic.CaptureMicrophoneAsync(ct, new MicrophoneCaptureOptions
                {
                    SampleRateHz = SampleRateHz,
                    Channels = Channels,
                    MaxDuration = null, // rolling session: runs until the toggle turns off
                    IncludeSystemAudio = _optIn?.Load() ?? false,
                    SystemAudioFailed = ex => _systemAudioError = Code(ex),
                    SystemAudioRestored = () => _systemAudioError = null,
                }).ConfigureAwait(false))
                {
                    _audioRing.Add(chunk.Data, DateTimeOffset.UtcNow);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("bullseye audio enumeration ended ({Reason}) — restarting in {Delay}s",
                    ex.Message, RestartDelay.TotalSeconds);
            }

            if (ct.IsCancellationRequested)
                break;
            try { await Task.Delay(RestartDelay, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// The screenshot loop: one capture immediately, then every
    /// <c>bullseye:screenshotSeconds</c>. On a platform without capture (Linux today) the
    /// first NotSupportedException is logged ONCE and the loop keeps ticking — honest
    /// degradation, never fakes; the audio ring is unaffected.
    /// </summary>
    private async Task RunScreenshotLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_options.BullseyeScreenshotSeconds));
        try
        {
            do
            {
                await CaptureOneScreenshotAsync(ct).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // stop / shutdown
        }
    }

    private async Task CaptureOneScreenshotAsync(CancellationToken ct)
    {
        try
        {
            var shot = await _seam.Screen.CaptureScreenAsync(_captureOptions.AllMonitors, ct: ct).ConfigureAwait(false);
            _screenshots.Push(Guid.NewGuid().ToString("N"), shot.PngBytes, DateTimeOffset.UtcNow);
            if (_screenshotError is not null)
            {
                _screenshotError = null;
                PublishState();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Throttle: log each distinct failure once — a platform without capture would
            // otherwise spam the log every screenshot tick.
            if (!string.Equals(_screenshotError, ex.Message, StringComparison.Ordinal))
            {
                _screenshotError = ex.Message;
                _logger.LogWarning("bullseye screenshots unavailable ({Reason}) — the audio ring keeps running", ex.Message);
                PublishState();
            }
        }
    }

    private static string Code(AudioCaptureException ex) => ex.Kind switch
    {
        AudioErrorKind.NoDevice => "noDevice",
        AudioErrorKind.AccessDenied => "accessDenied",
        AudioErrorKind.DeviceLost => "deviceLost",
        _ => "failed",
    };

    private void PublishState()
    {
        _events.Publish(new ServerEvent("bullseye-state", new
        {
            active = IsActive,
            audioRingMinutes = _options.BullseyeAudioRingMinutes,
            screenshotSeconds = _options.BullseyeScreenshotSeconds,
            maxScreenshots = _options.BullseyeMaxScreenshots,
            cachedScreenshots = _screenshots.Count,
            systemAudioError = _systemAudioError,
            screenshotError = _screenshotError,
        }, DateTimeOffset.UtcNow));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        // Best-effort teardown: cancel the loops and release the mic ownership. The rings
        // die with the process — RAM-only by construction (§6.1).
        _cts?.Cancel();
        try { _arbiter.EndBullseye(); } catch (ObjectDisposedException) { }
        _gate.Dispose();
    }
}
