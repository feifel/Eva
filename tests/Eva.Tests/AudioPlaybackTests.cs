using System.Diagnostics;
using System.Threading;
using Eva.Backend.Services.Voice;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Tests;

/// <summary>
/// Playback tracking for Read-aloud (§5.3): players are spawned via an explicit
/// test command (never the real pw-play), tracked in memory, killed by PID on
/// shutdown, and their transient WAV is deleted on exit (§9). Spawns processes →
/// <c>SerialEnv</c> collection.
/// </summary>
[Collection("SerialEnv")]
public sealed class AudioPlaybackTests : IDisposable
{
    private readonly TempDirectory _dir = new("eva-playback");

    public void Dispose() => _dir.Dispose();

    private VoiceSidecarOptions OptionsWith(string playbackCommand) => new()
    {
        PythonPath = "/usr/bin/python3",
        AppPath = "/app.py",
        PlaybackCommand = playbackCommand,
    };

    /// <summary>Fake player: idles in <c>sleep</c> so it stays trackable.</summary>
    private string WriteSleepScript(int seconds)
    {
        if (OperatingSystem.IsWindows())
            return FakeChild.Create(_dir.Root, $"player-{Guid.NewGuid():N}");

        var path = _dir.Combine($"player-{Guid.NewGuid():N}.sh");
        File.WriteAllText(path, $"#!/bin/sh\nexec sleep {seconds}\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    [Fact]
    public async Task PlayTracked_SpawnsTracksPlayer_AndDeletesWavOnExit()
    {
        var script = WriteSleepScript(30);
        var wavPath = _dir.Combine("tone.wav");
        File.WriteAllBytes(wavPath, FakeSidecarStub.BuildToneWav(24000, 0.1));

        await using var playback = new AudioPlaybackService(OptionsWith(script));
        var process = await playback.PlayTrackedAsync(wavPath);

        Assert.NotNull(process);
        var pid = process.Id; // capture BEFORE the kill — the service disposes the
                              // Process object once the fire-and-forget task sees exit
        Assert.Equal(1, playback.TrackedCount);
        Assert.True(File.Exists(wavPath));

        // Kill by PID (as shutdown would) — the fire-and-forget task then deletes the WAV.
        await playback.StopAllAsync();
        Assert.Equal(0, playback.TrackedCount);
        await TestWait.UntilAsync(() => !File.Exists(wavPath), "temp WAV deleted after player exit");
        Assert.True(TestWait.IsProcessGone(pid));
    }

    [Fact]
    public async Task PlayTracked_DisposeAsync_KillsTrackedPlayers()
    {
        var script = WriteSleepScript(60);
        var wavPath = _dir.Combine("tone2.wav");
        File.WriteAllBytes(wavPath, FakeSidecarStub.BuildToneWav(24000, 0.1));

        var playback = new AudioPlaybackService(OptionsWith(script));
        var process = await playback.PlayTrackedAsync(wavPath);
        Assert.NotNull(process);
        var pid = process.Id; // capture before dispose (same reason as above)

        await playback.DisposeAsync(); // app shutdown → kill by PID, never pattern-based
        Assert.True(TestWait.IsProcessGone(pid));
        await TestWait.UntilAsync(() => !File.Exists(wavPath), "temp WAV deleted on dispose");
    }

    [Fact]
    public async Task PlayTracked_SpawnFailure_ReturnsNull_AndDeletesTempWav()
    {
        var wavPath = _dir.Combine("tone3.wav");
        File.WriteAllBytes(wavPath, FakeSidecarStub.BuildToneWav(24000, 0.1));

        await using var playback = new AudioPlaybackService(OptionsWith("definitely-not-a-player-xyz"));
        var process = await playback.PlayTrackedAsync(wavPath);

        Assert.Null(process);
        Assert.Equal(0, playback.TrackedCount);
        // §9 decision: a failed spawn must not leave transient audio behind — the
        // service deletes the temp WAV itself (VoiceService.SpeakAsync's own
        // best-effort cleanup on the null-player path is then a no-op).
        Assert.False(File.Exists(wavPath));
    }

    /// <summary>
    /// M4 (review round): the exit watch used to ride the caller's (HTTP request)
    /// CancellationToken — on client disconnect it disposed the Process WITHOUT
    /// killing it (orphaned player, unreachable by StopAllAsync) and deleted the
    /// WAV while the player still read it. The watch now ignores the request token:
    /// the player keeps running, the WAV stays, and shutdown still reaches both.
    /// </summary>
    [Fact]
    public async Task PlayTracked_RequestCancellation_DoesNotOrphanPlayerOrDeleteWavEarly()
    {
        var script = WriteSleepScript(30);
        var wavPath = _dir.Combine("tone4.wav");
        File.WriteAllBytes(wavPath, FakeSidecarStub.BuildToneWav(24000, 0.1));

        await using var playback = new AudioPlaybackService(OptionsWith(script));
        using var requestCts = new CancellationTokenSource();
        var process = await playback.PlayTrackedAsync(wavPath, requestCts.Token);
        Assert.NotNull(process);
        var pid = process.Id;

        // "Client disconnect" — the request token fires. The player must survive
        // and the WAV must stay until the player is actually killed.
        requestCts.Cancel();
        await Task.Delay(250);

        Assert.Equal(1, playback.TrackedCount);
        Assert.False(TestWait.IsProcessGone(pid)); // player still running — not orphaned-by-dispose
        Assert.True(File.Exists(wavPath));         // WAV not deleted under the player

        // Shutdown still works: kill by PID, then delete the transient WAV.
        // Kill() only SIGNALS the kill — the process needs a moment to actually die,
        // so poll instead of asserting instantly.
        await playback.StopAllAsync();
        Assert.Equal(0, playback.TrackedCount);
        await TestWait.UntilAsync(() => TestWait.IsProcessGone(pid), $"player pid {pid} gone after StopAllAsync");
        await TestWait.UntilAsync(() => !File.Exists(wavPath), "temp WAV deleted after player exit");
    }

    // -- Wave 2: continuous stream player (PipeAudioStreamPlayer / OpenStream) --
    //
    // These probes port the manual pw-cat verification into CI (review m3a):
    // EOF-drain + reap + finish callback, non-zero-exit mapping, cancel-during-
    // write kill-by-PID, service-level StopAll tracking/unregistration, and
    // idempotent teardown. The stdin-reading fakes are POSIX shell scripts; on
    // Windows the kill-shaped probes use FakeChild (it also ignores stdin, so
    // kill-by-PID behaves identically) while the EOF-shaped probes skip —
    // FakeChild cannot emulate pw-cat's drain contract, and the Windows
    // equivalent (WASAPI ContinuousPcmProvider) is unit-tested in
    // ContinuousPcmProviderTests.

    private VoiceSidecarOptions OptionsWithStream(string streamCommand) => new()
    {
        PythonPath = "/usr/bin/python3",
        AppPath = "/app.py",
        StreamPlaybackCommand = streamCommand,
    };

    private string WriteShellScript(string body)
    {
        var path = _dir.Combine($"stream-{Guid.NewGuid():N}.sh");
        File.WriteAllText(path, $"#!/bin/sh\n{body}");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    /// <summary>Fake pw-cat that records its own PID and idles in <c>sleep</c>
    /// (never exits on its own — the kill-shaped probes). Cross-platform.</summary>
    private string WriteIdleStreamScript(string pidFile) =>
        OperatingSystem.IsWindows()
            ? FakeChild.Create(_dir.Root, $"stream-{Guid.NewGuid():N}", pidFile)
            : WriteShellScript($"echo $$ > '{pidFile}'\nexec sleep 60\n");

    /// <summary>Fake pw-cat that records its own PID, drains stdin until EOF and
    /// exits 0 (the EOF-shaped probes). Windows: null → probe skips.</summary>
    private string? WriteDrainScript(string? pidFile = null)
    {
        if (OperatingSystem.IsWindows())
            return null;
        var pidLine = pidFile is null ? "" : $"echo $$ > '{pidFile}'\n";
        return WriteShellScript($"{pidLine}exec cat > /dev/null\n");
    }

    private static Process StartWithStdin(string script)
    {
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = script,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
            EnableRaisingEvents = true,
        };
        process.Start();
        return process;
    }

    [Fact]
    public async Task PipeStream_CompleteAsync_DrainsFeed_ReapsPlayer_FiresFinishCallback()
    {
        var script = WriteDrainScript();
        if (script is null) return; // Windows: EOF probes skip (see section comment)

        using var process = StartWithStdin(script);
        var pid = process.Id;
        var finished = 0;
        await using var player = new PipeAudioStreamPlayer(process, 24000,
            NullLogger.Instance, _ => Interlocked.Increment(ref finished));

        await player.WriteAsync(new byte[4800]);
        await player.CompleteAsync(); // closes the feed → player drains → exits 0

        Assert.Equal(0, process.ExitCode);                // drained, clean exit
        Assert.True(TestWait.IsProcessGone(pid));         // reaped — not a zombie
        await TestWait.UntilAsync(() => Volatile.Read(ref finished) == 1,
            "finish callback fired after natural exit");
    }

    [Fact]
    public async Task PipeStream_NonZeroExit_CompleteAsyncMapsToIOException()
    {
        if (OperatingSystem.IsWindows()) return; // EOF probes skip on Windows
        // NOTE: no `exec` — the script must survive cat's exit to set the code.
        var script = WriteShellScript("cat > /dev/null\nexit 7\n");

        using var process = StartWithStdin(script);
        await using var player = new PipeAudioStreamPlayer(process, 24000, NullLogger.Instance);

        var ex = await Assert.ThrowsAsync<IOException>(() => player.CompleteAsync());
        Assert.Contains("7", ex.Message); // the exit code surfaces in the message
    }

    [Fact]
    public async Task PipeStream_CancelDuringWrite_KillsPlayerByPid_NoOrphan()
    {
        var pidFile = _dir.Combine("cancel.pid");
        var script = WriteIdleStreamScript(pidFile);

        using var process = StartWithStdin(script);
        var pid = process.Id;
        await using var player = new PipeAudioStreamPlayer(process, 24000, NullLogger.Instance);

        using var cts = new CancellationTokenSource();
        // 256 KB exceeds any pipe buffer — the write blocks on a player that
        // never reads; the cancel must kill it instead of hanging forever.
        var write = player.WriteAsync(new byte[256 * 1024], cts.Token).AsTask();
        await Task.Delay(250);
        Assert.False(write.IsCompleted, "write must be blocked on the idle player");

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);
        await TestWait.UntilAsync(() => TestWait.IsProcessGone(pid),
            $"pid {pid} killed by cancel — no orphaned player");
    }

    [Fact]
    public async Task PipeStream_CancelAndDispose_AfterComplete_AreIdempotent()
    {
        var script = WriteDrainScript();
        if (script is null) return; // EOF probes skip on Windows

        using var process = StartWithStdin(script);
        var pid = process.Id;
        var player = new PipeAudioStreamPlayer(process, 24000, NullLogger.Instance);

        await player.WriteAsync(new byte[1024]);
        await player.CompleteAsync(); // natural exit 0

        player.Cancel();               // after natural exit: must be a no-op
        await player.DisposeAsync();   // first dispose: releases the handle
        await player.DisposeAsync();   // second dispose: idempotent no-op

        Assert.True(TestWait.IsProcessGone(pid));
    }

    [Fact]
    public async Task OpenStream_StopAll_KillsStreamPlayerByPid_AndUnregisters()
    {
        var pidFile = _dir.Combine("stopall.pid");
        var script = WriteIdleStreamScript(pidFile);
        await using var playback = new AudioPlaybackService(OptionsWithStream(script));

        var stream = playback.OpenStream(24000);
        Assert.NotNull(stream);
        Assert.Equal(1, playback.ActiveStreamCount);

        var pid = int.Parse(await TestWait.ReadWhenReadyAsync(pidFile, "stream player pid"));
        await playback.StopAllAsync();

        Assert.Equal(0, playback.ActiveStreamCount); // finish callback + StopAll removal
        await TestWait.UntilAsync(() => TestWait.IsProcessGone(pid),
            $"pid {pid} killed by StopAllAsync — no orphaned player");
    }

    [Fact]
    public async Task OpenStream_UnavailableCommand_ReturnsNull_ForPerSentenceFallback()
    {
        await using var playback =
            new AudioPlaybackService(OptionsWithStream("definitely-not-a-player-xyz"));

        Assert.Null(playback.OpenStream(24000)); // spawn failure → null → fallback
        Assert.Equal(0, playback.ActiveStreamCount);
        Assert.Null(playback.OpenStream(0));     // invalid rate → null, no spawn
    }

    [Fact]
    public async Task OpenStream_StderrFlood_DoesNotBlockThePlayer()
    {
        // n1 regression guard: the fake floods 100 KB to stderr BEFORE draining
        // stdin. If the service did not drain stderr, the flood would block on
        // the pipe buffer and CompleteAsync would never finish.
        if (OperatingSystem.IsWindows()) return; // EOF probes skip on Windows
        var script = WriteShellScript(
            "head -c 100000 /dev/zero | tr '\\0' 'x' >&2\nexec cat > /dev/null\n");
        await using var playback = new AudioPlaybackService(OptionsWithStream(script));

        var stream = playback.OpenStream(24000);
        Assert.NotNull(stream);
        await stream.WriteAsync(new byte[1024]);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await stream.CompleteAsync(cts.Token); // must finish — stderr is drained

        await TestWait.UntilAsync(() => playback.ActiveStreamCount == 0,
            "player unregistered after drain");
    }
}