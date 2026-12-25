using Eva.Backend.Abstractions;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Voice;

namespace Eva.Backend.Services.Attachments;

/// <summary>A record/bullseye start that conflicts with the current microphone owner (→ HTTP 409).</summary>
public sealed class MicOwnerConflictException(string message) : Exception(message);

/// <summary>
/// ● Record (§5.2/§5.4, CR 2026-12-25): audio-only microphone recording; on stop the
/// clip becomes an AUDIO ATTACHMENT in the RAM-only list — nothing is persisted (§6.1:
/// the capture providers stream through pipes/RAM, no temp files exist to delete, and
/// the finished WAV is shared straight into the store). One microphone owner at a time:
/// 409 while a recording or the bullseye is active, or while a Talk recording holds the
/// provider; Talk started DURING a recording gets the provider's 409 the same way.
/// <c>recordings:maxSeconds</c> (default 900) is a hard cap — a watchdog auto-stops and
/// files the clip when it elapses.
/// </summary>
public sealed class RecordingService : IDisposable
{
    /// <summary>Mic capture norm for recordings: 16 kHz mono PCM 16-bit (§6.5 STT norm).</summary>
    private const int SampleRateHz = 16_000;
    private const int Channels = 1;

    /// <summary>Backstop for the finalize drain — the providers terminate their own children in ~1 s.</summary>
    private static readonly TimeSpan StopDrainBudget = TimeSpan.FromSeconds(10);

    private readonly AttachmentMediaSeam _seam;
    private readonly AttachmentStore _store;
    private readonly AttachmentOptions _options;
    private readonly MicOwnerArbiter _arbiter;
    private readonly EvaEventHub _events;
    private readonly SystemAudioOptIn? _optIn;
    private readonly ILogger<RecordingService> _logger;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _stateLock = new();
    private volatile bool _recording;
    private DateTimeOffset _startedAt = DateTimeOffset.MinValue;
    private CancellationTokenSource? _watchdogCts;
    private Task? _watchdogTask;
    private bool _disposed;

    public RecordingService(
        AttachmentMediaSeam seam,
        AttachmentStore store,
        AttachmentOptions options,
        MicOwnerArbiter arbiter,
        EvaEventHub events,
        ILogger<RecordingService> logger,
        SystemAudioOptIn? optIn = null)
    {
        _seam = seam;
        _store = store;
        _options = options;
        _arbiter = arbiter;
        _events = events;
        _logger = logger;
        _optIn = optIn;
    }

    /// <summary>True while a ● record session is live (the widget red ●).</summary>
    public bool IsRecording { get { lock (_stateLock) return _recording; } }

    /// <summary>Elapsed recording time (zero when not recording).</summary>
    public TimeSpan Elapsed
    {
        get
        {
            lock (_stateLock)
                return _recording ? DateTimeOffset.UtcNow - _startedAt : TimeSpan.Zero;
        }
    }

    /// <summary>Hard cap in seconds (config-bound, echoed by the state endpoints).</summary>
    public int MaxSeconds => _options.RecordMaxSeconds;

    /// <summary>
    /// Starts a recording. Throws <see cref="MicOwnerConflictException"/> when another
    /// owner holds the mic (record / bullseye / Talk — documented in <see cref="MicOwnerArbiter"/>);
    /// provider failures surface as <see cref="AudioCaptureException"/> or
    /// <see cref="InvalidOperationException"/> (the endpoints map them to 503/409).
    /// </summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsRecording)
                throw new MicOwnerConflictException("a recording is already in progress");
            if (_arbiter.BullseyeActive)
                throw new MicOwnerConflictException("the bullseye is active — one microphone owner at a time (§5.4)");
            if (_seam.Recorder.IsRecording)
                throw new MicOwnerConflictException("a Talk recording holds the microphone");
            if (!_arbiter.TryBeginRecording())
                throw new MicOwnerConflictException("the microphone is owned by another capture session");

            try
            {
                // MaxDuration is the provider-side watchdog (belt AND braces — the service
                // watchdog below is authoritative for the auto-stop + file). System-audio
                // loopback rides the §5.4 opt-in file when the provider supports it.
                await _seam.Recorder.StartAsync(new MicrophoneCaptureOptions
                {
                    SampleRateHz = SampleRateHz,
                    Channels = Channels,
                    MaxDuration = TimeSpan.FromSeconds(_options.RecordMaxSeconds),
                    IncludeSystemAudio = _optIn?.Load() ?? false,
                    SystemAudioFailed = ex => _logger.LogWarning(
                        "system-audio loopback unavailable for the recording ({Kind}): {Message}", ex.Kind, ex.Message),
                }, ct).ConfigureAwait(false);
            }
            catch
            {
                _arbiter.EndRecording();
                throw;
            }

            lock (_stateLock)
            {
                _recording = true;
                _startedAt = DateTimeOffset.UtcNow;
            }
            PublishState();
            StartWatchdog();
            _logger.LogInformation("● record started (cap {MaxSeconds}s, RAM-only §6.1)", _options.RecordMaxSeconds);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Stops the recording and files the clip as an audio attachment. Idempotence is
    /// strict: a second stop (or a stop racing the cap watchdog) throws
    /// <see cref="MicOwnerConflictException"/> — exactly one path files the attachment.
    /// </summary>
    public Task<AttachmentItem> StopAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // The finalize itself runs without the request token: a disconnected client must
        // not leave the microphone open — the drain is bounded by StopDrainBudget below.
        return StopCoreAsync(CancellationToken.None).WaitAsync(StopDrainBudget, ct);
    }

    private async Task<AttachmentItem> StopCoreAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!IsRecording)
                throw new MicOwnerConflictException("no recording is in progress");

            lock (_stateLock)
            {
                _recording = false;
            }
            var startedAt = _startedAt;
            _startedAt = DateTimeOffset.MinValue;
            StopWatchdog();

            MicrophoneCaptureResult result;
            try
            {
                result = await _seam.Recorder.StopAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _arbiter.EndRecording();
                PublishState();
            }

            // The provider built a fresh RAM buffer — shared straight into the store, no copy.
            var item = _store.Add(AttachmentKind.Audio, result.Wav, AttachmentSource.Record);
            _logger.LogInformation(
                "● record stopped ({Duration:0.#}s) → attachment {Id} ({Bytes} bytes, RAM-only — never persisted, §6.1)",
                (DateTimeOffset.UtcNow - startedAt).TotalSeconds, item.Id, item.SizeBytes);
            return item;
        }
        finally
        {
            _gate.Release();
        }
    }

    // -- cap watchdog ----------------------------------------------------------------------

    private void StartWatchdog()
    {
        var cts = new CancellationTokenSource();
        _watchdogCts = cts;
        _watchdogTask = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(_options.RecordMaxSeconds), cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return; // stopped early by the user
            }

            _logger.LogInformation("● record reached the {MaxSeconds}s cap — auto-stopping and filing (§5.4)", _options.RecordMaxSeconds);
            try
            {
                await StopCoreAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (MicOwnerConflictException)
            {
                // the user stopped it a moment ago — exactly-once filing holds
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "cap auto-stop failed — the recording stays open until the next stop attempt");
            }
        });
    }

    private void StopWatchdog()
    {
        var cts = _watchdogCts;
        var task = _watchdogTask; // review N1: capture the ref BEFORE nulling the field
        _watchdogCts = null;
        _watchdogTask = null;
        cts?.Cancel();
        // Disposal follows the AudioTodoService m6 pattern: if the watchdog outlived the
        // deadline (wedged), the process teardown owns it — never dispose a CTS whose
        // task might still be running.
        if (cts is not null && (task is null || task.IsCompleted))
            cts.Dispose();
    }

    // -- state broadcast ---------------------------------------------------------------------

    private void PublishState()
    {
        TimeSpan elapsed;
        bool recording;
        lock (_stateLock)
        {
            recording = _recording;
            elapsed = recording ? DateTimeOffset.UtcNow - _startedAt : TimeSpan.Zero;
        }

        _events.Publish(new ServerEvent("recordings-state", new
        {
            recording,
            elapsedSeconds = Math.Round(elapsed.TotalSeconds, 1),
            maxSeconds = _options.RecordMaxSeconds,
        }, DateTimeOffset.UtcNow));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        StopWatchdog();
        _gate.Dispose();
    }
}
