using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace Eva.Backend.Services.Voice;

/// <summary>Live transcript text while a recording is running (2026-12-31).</summary>
/// <param name="Committed">Final words so far (append-only).</param>
/// <param name="Draft">The engine's current guess for the not-yet-final tail — REPLACED on every update.</param>
/// <param name="Version">Increments on every change (clients de-duplicate on it).</param>
public sealed record LiveTranscriptSnapshot(string Committed, string Draft, long Version)
{
    public static readonly LiveTranscriptSnapshot Empty = new("", "", 0);
}

/// <summary>Outcome of a finished relay.</summary>
public sealed record LiveTranscriptResult(string Text, string Language, double DurationSeconds);

/// <summary>
/// Relays the microphone's PCM blocks to the sidecar's live STT WebSocket WHILE the
/// recording runs and keeps the latest partial/commit text (§6.5, 2026-12-31).
///
/// Threading: <see cref="Enqueue"/> is called on the capture thread and never blocks
/// (it copies into an unbounded channel — a 120 s recording is ≈ 4 MB, §5.2 cap).
/// One background pump opens the session (lazy sidecar start + possible first-run model
/// download can take seconds — the audio simply queues meanwhile), coalesces the backlog
/// into ≥160 ms blocks, and a second task reads events. Everything is RAM-only (§6.1).
///
/// Failure model: ANY problem (unsupported engine, load/download failure, socket drop)
/// flips <see cref="Failed"/>; <see cref="CompleteAsync"/> then returns <c>null</c> and
/// the caller falls back to the batch endpoint with the buffered WAV — the Talk flow
/// never loses a recording because live streaming broke.
/// </summary>
public sealed class LiveTranscriptionRelay : IAsyncDisposable
{
    /// <summary>~160 ms of 16 kHz mono s16le — the intended send cadence.</summary>
    internal const int MinBlockBytes = 5120;

    /// <summary>Max bytes per WebSocket frame (1 s) — the server slices at 1 s anyway.</summary>
    internal const int MaxFrameBytes = 32000;

    /// <summary>How long after the stop we wait for the engine's flush (finish → final).</summary>
    internal static readonly TimeSpan FinalTimeout = TimeSpan.FromSeconds(20);

    /// <summary>Budget for OPENING the session (lazy sidecar start, first-run model
    /// download, stuck connect). On expiry the relay fails at once so stop falls back to
    /// the batch path immediately. Settable for tests.</summary>
    internal static TimeSpan OpenTimeout { get; set; } = TimeSpan.FromSeconds(20);

    private readonly VoiceSidecarClient _client;
    private readonly ILogger _log;
    private readonly Action<LiveTranscriptSnapshot>? _onUpdate;
    private readonly Channel<byte[]> _blocks = Channel.CreateUnbounded<byte[]>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private Task? _pump;
    private LiveTranscriptSnapshot _snapshot = LiveTranscriptSnapshot.Empty;
    private LiveSttEvent? _final;
    /// <summary>Service-wide monotonic counter: versions never repeat across relays/recordings.</summary>
    private static long s_version;

    private long _bytesEnqueued;
    private long _bytesSent;
    private volatile bool _failed;
    private string? _failure;

    public LiveTranscriptionRelay(
        VoiceSidecarClient client, string language, ILogger log,
        Action<LiveTranscriptSnapshot>? onUpdate = null)
    {
        _client = client;
        Language = language;
        _log = log;
        _onUpdate = onUpdate;
    }

    public string Language { get; }

    public bool Failed => _failed;

    public string? Failure => _failure;

    public LiveTranscriptSnapshot Current
    {
        get { lock (_gate) return _snapshot; }
    }

    internal long BytesEnqueued => Interlocked.Read(ref _bytesEnqueued);

    internal long BytesSent => Interlocked.Read(ref _bytesSent);

    public void Start() => _pump = Task.Run(() => PumpAsync(_cts.Token));

    /// <summary>Capture-thread entry: copy + enqueue, never block, never throw.</summary>
    public void Enqueue(ReadOnlyMemory<byte> pcm)
    {
        if (pcm.IsEmpty)
            return;
        Interlocked.Add(ref _bytesEnqueued, pcm.Length);
        _blocks.Writer.TryWrite(pcm.ToArray());
    }

    /// <summary>
    /// Ends the audio and returns the engine's final text, or <c>null</c> when live
    /// streaming cannot be trusted (failed, or fewer than 90 % of the recorded PCM bytes
    /// reached the engine) — the caller then runs the batch fallback.
    /// </summary>
    public async Task<LiveTranscriptResult?> CompleteAsync(long expectedPcmBytes, CancellationToken ct)
    {
        _blocks.Writer.TryComplete();
        if (_pump is null)
            return null;

        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(FinalTimeout);
            try
            {
                await _pump.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _cts.Cancel();
                // The CALLER cancelled: propagate - never disguise it as a timeout
                // (the batch fallback would run with the cancelled token and throw).
                ct.ThrowIfCancellationRequested();
                Fail("timed out waiting for the final transcript");
            }
        }

        if (_failed || _final is null)
            return null;
        if (expectedPcmBytes > 0 && BytesSent < expectedPcmBytes * 0.9)
        {
            _log.LogWarning("live STT relayed {Sent}/{Expected} bytes — using the batch path",
                BytesSent, expectedPcmBytes);
            return null;
        }

        var text = !string.IsNullOrWhiteSpace(_final.Text) ? _final.Text : Current.Committed;
        return new LiveTranscriptResult(text.Trim(), _final.Language ?? Language,
            _final.DurationSeconds > 0 ? _final.DurationSeconds : BytesSent / 32000.0);
    }

    private void Fail(string reason)
    {
        _failure ??= reason;
        _failed = true;
    }

    private void Publish(string committed, string draft)
    {
        LiveTranscriptSnapshot snapshot;
        lock (_gate)
        {
            if (_snapshot.Committed == committed && _snapshot.Draft == draft)
                return;
            snapshot = _snapshot = new LiveTranscriptSnapshot(committed, draft, Interlocked.Increment(ref s_version));
        }
        try { _onUpdate?.Invoke(snapshot); }
        catch (Exception ex) { _log.LogDebug(ex, "live transcript listener threw — ignored"); }
    }

    private async Task PumpAsync(CancellationToken ct)
    {
        LiveSttSession? session = null;
        Task? reader = null;
        try
        {
            using (var open = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                open.CancelAfter(OpenTimeout);
                try
                {
                    session = await _client.OpenLiveTranscriptionAsync(Language, open.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new VoiceSidecarException(504,
                        $"live STT did not open within {OpenTimeout.TotalSeconds:n0}s");
                }
            }
            reader = Task.Run(() => ReadLoopAsync(session, ct), ct);

            var buffer = new List<byte>(MaxFrameBytes);
            await foreach (var block in _blocks.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                buffer.AddRange(block);
                while (_blocks.Reader.TryRead(out var more))
                    buffer.AddRange(more);
                if (buffer.Count >= MinBlockBytes)
                    await FlushAsync(session, buffer, ct).ConfigureAwait(false);
            }

            await FlushAsync(session, buffer, ct).ConfigureAwait(false); // the tail (< 160 ms)
            await session.FinishAsync(ct).ConfigureAwait(false);
            try
            {
                // The reader gets its own deadline: a sidecar that never answers
                // finish must not hold the stop path.
                await reader.WaitAsync(FinalTimeout, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Fail("timed out waiting for the final transcript");
            }
        }
        catch (OperationCanceledException)
        {
            Fail("cancelled");
        }
        catch (VoiceSidecarException ex)
        {
            Fail(ex.Message);
            _log.LogInformation("live STT unavailable ({Status}): {Message} — batch fallback",
                ex.StatusCode, ex.Message);
        }
        catch (Exception ex)
        {
            Fail(ex.Message);
            _log.LogWarning(ex, "live STT relay failed — batch fallback");
        }
        finally
        {
            _blocks.Writer.TryComplete();
            if (session is not null)
                await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task FlushAsync(LiveSttSession session, List<byte> buffer, CancellationToken ct)
    {
        var usable = buffer.Count & ~1; // never split a 16-bit sample across frames
        if (usable == 0)
            return;
        var bytes = buffer.GetRange(0, usable).ToArray();
        buffer.RemoveRange(0, usable);
        for (var offset = 0; offset < bytes.Length; offset += MaxFrameBytes)
        {
            var length = Math.Min(MaxFrameBytes, bytes.Length - offset);
            await session.SendAudioAsync(bytes.AsMemory(offset, length), ct).ConfigureAwait(false);
            Interlocked.Add(ref _bytesSent, length);
        }
    }

    private async Task ReadLoopAsync(LiveSttSession session, CancellationToken ct)
    {
        while (true)
        {
            var evt = await session.ReceiveAsync(ct).ConfigureAwait(false);
            if (evt is null)
            {
                if (_final is null)
                    Fail("sidecar closed the live STT socket before the final transcript");
                return;
            }
            switch (evt.Type)
            {
                case "partial":
                case "commit":
                    Publish(evt.Committed, evt.Draft);
                    break;
                case "final":
                    _final = evt;
                    Publish(evt.Text, "");
                    return;
                case "error":
                    Fail(evt.Message ?? evt.Code ?? "live STT error");
                    return;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _blocks.Writer.TryComplete();
        if (_pump is not null)
        {
            try { await _pump.ConfigureAwait(false); }
            catch (Exception) { /* best effort */ }
        }
        _cts.Dispose();
    }
}
