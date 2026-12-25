using System.Collections.Concurrent;
using System.Diagnostics;
using Eva.Backend.Services.Processes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Voice;

/// <summary>
/// Audio playback seam for Read-aloud (§5.3 template 1). Implementations must
/// TRACK spawned players so they can be killed by PID on shutdown — never a
/// pattern-based kill (§9), and no orphans.
/// </summary>
public interface IAudioPlayback
{
    /// <summary>Plays a WAV buffer out loud; returns once playback has started.</summary>
    /// <returns><c>false</c> when there is no player or output device.</returns>
    Task<bool> PlayAsync(byte[] wav, CancellationToken ct = default);

    /// <summary>
    /// Completes when no tracked player is left (all started players have run to
    /// completion or been killed). §6.5 streaming TTS (CR 2026-12-25) uses this
    /// to sequence per-sentence players — "play N while synthesizing N+1" without
    /// overlapping audio. Implementations must observe <paramref name="ct"/>.
    /// </summary>
    Task WaitUntilIdleAsync(CancellationToken ct = default);

    /// <summary>
    /// Wave 2 (§6.5 Read-aloud gaplessness): opens ONE continuous raw-PCM stream
    /// player for the streaming read-aloud — sentence payloads are fed
    /// back-to-back into a single player so there is no per-sentence spawn/drain
    /// boundary pause. Returns <c>null</c> when no continuous player is available
    /// (the caller then falls back to per-chunk <see cref="PlayAsync"/>). Active
    /// streams must be killed by <see cref="StopAllAsync"/> (kill-by-PID, §9).
    /// </summary>
    /// <param name="sampleRateHz">Format sample rate (s16le mono).</param>
    IAudioStreamPlayer? OpenStream(int sampleRateHz);

    /// <summary>Kills every tracked player (app shutdown).</summary>
    ValueTask StopAllAsync();
}

/// <summary>
/// Linux playback for the Read-aloud flow: <c>pw-play</c> (PipeWire, preferred)
/// with <c>paplay</c> (PulseAudio/ALSA) fallback, or an explicit command from
/// <c>voice:sidecar:playbackCommand</c>. Every spawned player is tracked in
/// memory and killed by PID on dispose/shutdown — never a pattern-based kill (§9);
/// the temp WAV is deleted only AFTER its player is confirmed dead (§9: audio is
/// transient, never persisted).
///
/// M4 (review round): the exit watch rides <see cref="CancellationToken.None"/>,
/// never the caller's request token — an HTTP client disconnect must not dispose
/// the Process without killing it (orphaned player, unreachable by StopAllAsync)
/// nor delete the WAV while the player still reads it.
/// </summary>
public sealed class AudioPlaybackService : IAudioPlayback, IAsyncDisposable
{
    private readonly VoiceSidecarOptions _options;
    private readonly ILogger<AudioPlaybackService> _log;
    private readonly ConcurrentDictionary<int, TrackedPlayer> _tracked = new();

    /// <summary>Wave 2: continuous stream players (OpenStream) that are still
    /// running — StopAllAsync cancels every one of them by PID on shutdown (§9).</summary>
    private readonly ConcurrentDictionary<IAudioStreamPlayer, byte> _activeStreams = new();

    /// <summary>One tracked player: the process + the transient WAV it is reading +
    /// a completion signal for <see cref="WaitUntilIdleAsync"/> (streaming TTS).</summary>
    private sealed record TrackedPlayer(
        Process Process, string WavPath, TaskCompletionSource Completion);

    public AudioPlaybackService(VoiceSidecarOptions options, ILogger<AudioPlaybackService>? logger = null)
    {
        _options = options;
        _log = logger ?? NullLogger<AudioPlaybackService>.Instance;
    }

    /// <summary>External players need a file: stage it transiently (0600), deleted on exit (§9).</summary>
    public async Task<bool> PlayAsync(byte[] wav, CancellationToken ct = default)
    {
        var path = await VoiceService.WriteTransientWavAsync(wav, ct).ConfigureAwait(false);
        if (await PlayTrackedAsync(path, ct).ConfigureAwait(false) is not null)
            return true;
        TryDelete(path);
        return false;
    }

    public async Task<Process?> PlayTrackedAsync(string wavPath, CancellationToken ct = default)
    {
        var command = _options.PlaybackCommand ?? ProcessPathResolver.Find("pw-play")
                      ?? ProcessPathResolver.Find("paplay");
        if (command is null)
        {
            _log.LogWarning("no playback tool found (pw-play/paplay) — Read-aloud cannot play audio");
            return null;
        }

        var psi = new ProcessStartInfo
        {
            FileName = command,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add(wavPath);

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "failed to start player '{Command}'", command);
            TryDelete(wavPath);
            return null;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _tracked[process.Id] = new TrackedPlayer(process, wavPath, completion);
        _log.LogDebug("playing {Path} via {Command} (pid {Pid})", wavPath, command, process.Id);

        // Fire-and-forget, but tracked. The watch deliberately does NOT take the
        // caller's CancellationToken (M4): on client disconnect it must keep the
        // player alive and the WAV in place until the player actually exits — only
        // then kill-by-PID and delete (§9). Service shutdown reaches the player via
        // StopAllAsync, whose kill unblocks this wait.
        _ = Task.Run(async () =>
        {
            try
            {
                try
                {
                    await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "player watch failed (pid {Pid})", process.Id);
                }

                // On exit: the entry is still ours → kill by PID (no-op for a natural
                // exit; guarantees the player is dead before its file goes away), then
                // delete the transient WAV. StopAllAsync may have claimed the entry
                // first (shutdown) — then the cleanup already happened there.
                if (_tracked.TryRemove(process.Id, out _))
                {
                    KillProcess(process);
                    TryDelete(wavPath);
                }
                try { process.Dispose(); } catch (Exception) { /* best effort */ }
            }
            finally
            {
                // Release WaitUntilIdleAsync waiters — the player is gone either way
                // (natural exit, killed by StopAllAsync, or a failed watch).
                completion.TrySetResult();
            }
        });

        return process;
    }

    /// <summary>
    /// Completes when no tracked player is left. Waits event-driven (per-player
    /// completion signals, no polling); re-snapshots between waves so players
    /// started meanwhile are covered too.
    /// </summary>
    public async Task WaitUntilIdleAsync(CancellationToken ct = default)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var completions = _tracked.Values.Select(t => t.Completion.Task).ToArray();
            if (completions.Length == 0)
                return;
            // Sentinel so cancellation interrupts the wait even if no player ever
            // finishes (a killed/stuck player must not wedge the streaming caller).
            using var sentinel = Task.Delay(Timeout.InfiniteTimeSpan, ct);
            var finished = await Task
                .WhenAny([.. completions, sentinel])
                .ConfigureAwait(false);
            if (finished == sentinel)
                throw new OperationCanceledException(ct);
        }
    }

    /// <summary>
    /// Wave 2 (§6.5 Read-aloud gaplessness): opens ONE continuous stream player
    /// (<c>pw-cat -p -</c>, raw s16le mono over stdin) that the streaming
    /// read-aloud feeds sentence payloads back-to-back — no per-sentence
    /// spawn/drain cycle, hence no boundary pause. Returns <c>null</c> when no
    /// stream player can be started (no <c>pw-cat</c>, spawn failure) — the
    /// caller then falls back to the per-chunk <see cref="PlayAsync"/> path.
    /// Active streams are tracked so <see cref="StopAllAsync"/> kills them by
    /// PID on shutdown (§9 — never a pattern-based kill).
    /// </summary>
    public IAudioStreamPlayer? OpenStream(int sampleRateHz)
    {
        if (sampleRateHz <= 0)
            return null;
        var command = _options.StreamPlaybackCommand ?? ProcessPathResolver.Find("pw-cat");
        if (command is null)
        {
            _log.LogDebug("no continuous stream player available (pw-cat) — per-chunk playback fallback");
            return null;
        }

        Process process;
        try
        {
            process = new Process { StartInfo = BuildStreamCommand(command, sampleRateHz), EnableRaisingEvents = true };
            process.Start();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "failed to start stream player '{Command}'", command);
            return null;
        }

        // n1 (Wave-2 review): the redirected stdout/stderr are ALSO drained —
        // a chatty player would otherwise block once the ~64 KB pipe buffer
        // fills (same discipline as ManagedProcessHost's output drain).
        // Debug-level diagnostics only: never persisted (§6.1).
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                _log.LogDebug("stream player stdout: {Line}", e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                _log.LogDebug("stream player stderr: {Line}", e.Data);
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var player = new PipeAudioStreamPlayer(process, sampleRateHz, _log,
            onFinished: finished => _activeStreams.TryRemove(finished, out _));
        _activeStreams[player] = 0;
        _log.LogDebug("continuous stream player started (pid {Pid}, {Rate} Hz)", process.Id, sampleRateHz);
        return player;
    }

    /// <summary>
    /// Builds the <c>pw-cat</c> command line for a continuous raw-PCM stream.
    /// <c>--format s16</c> is pw-cat 1.0's spelling of little-endian 16-bit PCM
    /// (the <c>s16le</c> alias is rejected by that build — platform spike
    /// 2026-12-25); stdout/stderr are redirected here and DRAINED in
    /// <see cref="OpenStream"/> (n1) so a chatty player can never block on
    /// the pipe.
    /// </summary>
    internal static ProcessStartInfo BuildStreamCommand(string command, int sampleRateHz)
    {
        var psi = new ProcessStartInfo
        {
            FileName = command,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-p"); // playback mode
        psi.ArgumentList.Add("-");  // read the PCM payload from stdin
        psi.ArgumentList.Add("--rate");
        psi.ArgumentList.Add(sampleRateHz.ToString(System.Globalization.CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("--channels");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("--format");
        psi.ArgumentList.Add("s16");
        return psi;
    }

    public ValueTask StopAllAsync()
    {
        // Wave 2: cancel continuous stream players first (kill-by-PID + close
        // the feed); the finish callback unregisters them, but we also remove
        // here so a second StopAll is a no-op.
        foreach (var stream in _activeStreams.Keys.ToArray())
        {
            try { stream.Cancel(); }
            catch (Exception ex) { _log.LogWarning(ex, "failed to cancel stream player"); }
            _activeStreams.TryRemove(stream, out _);
        }
        foreach (var tracked in _tracked.Values.ToArray())
        {
            KillProcess(tracked.Process);
            _tracked.TryRemove(tracked.Process.Id, out _);
            TryDelete(tracked.WavPath); // M4: only after the kill is guaranteed
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>Number of currently tracked players (tests/diagnostics).</summary>
    public int TrackedCount => _tracked.Count;

    /// <summary>Number of currently active continuous stream players (tests/diagnostics).</summary>
    public int ActiveStreamCount => _activeStreams.Count;

    /// <summary>App shutdown: kill every tracked player by PID (never pattern-based, §9).</summary>
    public ValueTask DisposeAsync() => StopAllAsync();

    /// <summary>SIGTERM → Kill, by PID only; best effort (a dead player is fine).</summary>
    private void KillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                if (ProcessSignals.IsSupported)
                    ProcessSignals.Send(process, ProcessSignals.SigTerm);
                try { process.Kill(entireProcessTree: false); }
                catch (InvalidOperationException) { /* already exited */ }
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "failed to stop tracked player pid {Pid}", process.Id);
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { /* best effort — temp dir, OS cleans up */ }
    }
}