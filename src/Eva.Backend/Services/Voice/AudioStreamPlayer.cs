using System.Diagnostics;
using Eva.Backend.Services.Processes;
using Microsoft.Extensions.Logging;

namespace Eva.Backend.Services.Voice;

/// <summary>
/// A continuous raw-PCM playback stream (Wave 2, 2026-12-25 — §6.5 Read-aloud
/// gaplessness). ONE player is opened per read-aloud and fed sentence payloads
/// back-to-back: there is no per-sentence spawn/drain cycle, so no boundary
/// pause between sentences (the old per-chunk <see cref="IAudioPlayback.PlayAsync"/>
/// cycle paid a process spawn + PipeWire node setup at every sentence boundary).
///
/// Contract: <see cref="SampleRateHz"/> is s16le mono; <see cref="WriteAsync"/>
/// takes PCM payloads in synthesis order and applies BACKPRESSURE (blocks while
/// the player is busy, so a fast synthesizer cannot outrun the device without
/// bound); <see cref="CompleteAsync"/> closes the feed and waits for the player
/// to drain and exit; <see cref="Cancel"/> kills the player by PID (§9 — never a
/// pattern-based kill) and aborts in-flight writes. Implementations must be
/// killable by <see cref="IAudioPlayback.StopAllAsync"/> on app shutdown and
/// must never write audio to disk (§9 — the payload lives in RAM/pipe only).
/// </summary>
public interface IAudioStreamPlayer : IAsyncDisposable
{
    /// <summary>The stream's format sample rate (s16le mono).</summary>
    int SampleRateHz { get; }

    /// <summary>
    /// Writes one PCM payload in synthesis order. Implementations pace the producer
    /// against the device as appropriate: the pipe-backed player blocks while the
    /// pipe is full (natural backpressure), the buffered WASAPI player absorbs the
    /// small, read-length-bounded synthesis/real-time difference in memory. Throws
    /// <see cref="OperationCanceledException"/> when <paramref name="ct"/> fires
    /// and <see cref="IOException"/> when the player died underneath the write —
    /// callers must treat both as "stop this read" (m4: audio never outlives a
    /// failed read).
    /// </summary>
    ValueTask WriteAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct = default);

    /// <summary>
    /// Ends the feed: the player drains its buffers and exits. Throws when the
    /// player died before completing the drain (same "stop this read" contract
    /// as <see cref="WriteAsync"/>) or when <paramref name="ct"/> fires.
    /// </summary>
    Task CompleteAsync(CancellationToken ct = default);

    /// <summary>
    /// Immediately stops the player (kill by PID) and aborts in-flight writes.
    /// Idempotent; safe to call after <see cref="CompleteAsync"/> succeeded.
    /// </summary>
    void Cancel();
}

/// <summary>
/// Discarding stream player for the <c>audio:playback=silent</c> configuration
/// (and hermetic tests): accepts and drops every payload, completes instantly.
/// </summary>
public sealed class NullAudioStreamPlayer : IAudioStreamPlayer
{
    public int SampleRateHz { get; }

    public NullAudioStreamPlayer(int sampleRateHz = 24000) => SampleRateHz = sampleRateHz;

    public ValueTask WriteAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct = default) =>
        ValueTask.CompletedTask;

    public Task CompleteAsync(CancellationToken ct = default) => Task.CompletedTask;

    public void Cancel() { }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Linux continuous stream player (Wave 2): ONE <c>pw-cat -p -</c> process fed
/// raw s16le mono PCM over its stdin pipe (platform spike 2026-12-25: plays at
/// the real-time rate, survives mid-stream underruns, exits 0 after EOF+drain,
/// reaches the hardware sink; <c>--format s16</c> is this build's spelling of
/// s16le — <c>s16le</c> is rejected). The process is tracked for kill-by-PID on
/// shutdown (never a pattern-based kill, §9); audio lives in the pipe only.
/// </summary>
internal sealed class PipeAudioStreamPlayer : IAudioStreamPlayer
{
    private readonly Process _process;
    private readonly Stream _stdin;
    private readonly ILogger _log;
    private readonly Action<IAudioStreamPlayer>? _onFinished;
    private int _disposed;

    public PipeAudioStreamPlayer(Process process, int sampleRateHz, ILogger log,
        Action<IAudioStreamPlayer>? onFinished = null)
    {
        _process = process;
        _stdin = process.StandardInput.BaseStream;
        _log = log;
        _onFinished = onFinished;
        SampleRateHz = sampleRateHz;

        // Exit watch rides CancellationToken.None (same M4 lesson as the
        // per-chunk player): on client disconnect the process must stay
        // killable/reachably tracked until it actually exits. On exit: notify
        // the tracker (unregister) — the kill itself happens in Cancel/StopAll.
        _ = Task.Run(async () =>
        {
            try
            {
                try
                {
                    await _process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "stream player watch failed (pid {Pid})", _process.Id);
                }
            }
            finally
            {
                try { _onFinished?.Invoke(this); }
                catch (Exception ex) { _log.LogWarning(ex, "stream player finish callback failed"); }
            }
        });
    }

    public int SampleRateHz { get; }

    /// <summary>
    /// Writes one payload with backpressure. A caller cancellation while the
    /// write is pending is resolved by killing the player (its stdin read end
    /// closes → the pending write fails with EPIPE instead of blocking forever);
    /// a dead or concurrently-closed player surfaces as <see cref="IOException"/>.
    /// </summary>
    public async ValueTask WriteAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        Task write;
        try
        {
            write = _stdin.WriteAsync(pcm, CancellationToken.None).AsTask();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // m1 (Wave-2 review): a concurrent Cancel/StopAll can close the feed
            // under us — the raw ObjectDisposedException would escape as an
            // unhandled 500; it is the same "player gone" condition as EPIPE.
            throw new IOException($"stream player (pid {_process.Id}) died while writing audio", ex);
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var completed = await Task
            .WhenAny(write, Task.Delay(Timeout.InfiniteTimeSpan, timeout.Token))
            .ConfigureAwait(false);
        if (!ReferenceEquals(completed, write))
        {
            // Cancelled mid-write: unblock the pending write by killing the
            // player (the OS closes the pipe read end → EPIPE), then rethrow
            // the caller's cancellation. m4: no audio, no orphaned writer.
            Cancel();
            try { await write.ConfigureAwait(false); }
            catch (Exception ex) { _log.LogDebug(ex, "aborted stream write failed as expected"); }
            throw new OperationCanceledException(ct);
        }
        try
        {
            await write.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // m1: IOException = pipe broke (player died); ObjectDisposedException
            // = a concurrent Cancel closed the feed mid-write. Same handling.
            throw new IOException($"stream player (pid {_process.Id}) died while writing audio", ex);
        }
    }

    /// <summary>Closes the feed (stdin EOF), waits for drain + exit, and maps a
    /// non-zero exit to an error (the read failed mid-drain).</summary>
    public async Task CompleteAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        try
        {
            _stdin.Close(); // flush + EOF → the player drains and exits by itself
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // m1: player already gone or feed concurrently closed — the
            // exit-code check below reports the truth either way.
        }
        await _process.WaitForExitAsync(ct).ConfigureAwait(false);
        int exitCode;
        try { exitCode = _process.ExitCode; }
        catch (Exception ex)
        {
            throw new IOException("stream player died unexpectedly during drain", ex);
        }
        if (exitCode != 0)
            throw new IOException($"stream player exited with code {exitCode} before the read completed");
    }

    /// <summary>Kill by PID (SIGTERM → Kill) + close the feed so in-flight
    /// writes fail fast. Idempotent; safe after a natural exit.</summary>
    public void Cancel()
    {
        try { _stdin.Close(); }
        catch (Exception ex) { _log.LogDebug(ex, "stream stdin close during cancel"); }
        KillProcess();
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return ValueTask.CompletedTask;
        Cancel();
        try { _process.Dispose(); }
        catch (Exception ex) { _log.LogWarning(ex, "stream player dispose failed (pid {Pid})", _process.Id); }
        return ValueTask.CompletedTask;
    }

    private void KillProcess()
    {
        try
        {
            if (!_process.HasExited)
            {
                if (ProcessSignals.IsSupported)
                    ProcessSignals.Send(_process, ProcessSignals.SigTerm);
                try { _process.Kill(); }
                catch (InvalidOperationException) { /* already exited */ }
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "failed to stop stream player pid {Pid}", _process.Id);
        }
    }
}

