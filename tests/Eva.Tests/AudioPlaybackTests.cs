using System.Diagnostics;
using Eva.Backend.Services.Voice;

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
}