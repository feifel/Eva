using Eva.Backend.Abstractions;
using Eva.Backend.Services.Audio;

namespace Eva.Tests;

/// <summary>
/// <see cref="ExternalMicrophoneCapture"/> — the real Linux capture path (§6.2) driven
/// end-to-end against fake <c>pw-record</c>/<c>arecord</c> tools placed on PATH. No
/// microphone hardware is touched: the fakes emit a deterministic PCM pattern and are
/// stopped by PID only. PATH rewriting → <c>SerialEnv</c> collection.
/// </summary>
[Collection("SerialEnv")]
public sealed class ExternalMicrophoneCaptureTests : IDisposable
{
    private readonly TempDirectory _dir = new("eva-mic");
    private string? _savedPath;
    private bool _touchedPath;

    public void Dispose()
    {
        // Always restore — even to null: the null sentinel cannot distinguish
        // "originally unset" from "never touched".
        if (_touchedPath) Environment.SetEnvironmentVariable("PATH", _savedPath);
        _dir.Dispose();
    }

    private void UsePath(string dir)
    {
        if (!_touchedPath)
        {
            _savedPath = Environment.GetEnvironmentVariable("PATH");
            _touchedPath = true;
        }
        Directory.CreateDirectory(dir);
        Environment.SetEnvironmentVariable("PATH", dir);
    }

    private static string MakeExecutable(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    /// <summary>
    /// Fake capture tool: records argv + its own PID, then emits a deterministic
    /// non-zero s16 pattern (~80 KB/s) until terminated — exactly what pw-record/arecord
    /// do to stdout. Must live in <paramref name="toolDir"/> — the directory that ends
    /// up on PATH (the capture resolves the tool through PATH, not the repo root).
    /// </summary>
    private string WriteFakeTool(string toolDir, string name, string argsFile, string pidFile)
    {
        var path = Path.Combine(toolDir, name);
        // Absolute interpreter path in the shebang: the tool is spawned while PATH points
        // at the tool directory only, so "#!/usr/bin/env python3" cannot resolve.
        return MakeExecutable(path, $"""
            {Python3Shebang()}
            import os, sys, time
            with open({Py(argsFile)}, "w") as f:
                f.write("\n".join(sys.argv[1:]) + "\n")
            with open({Py(pidFile)}, "w") as f:
                f.write(str(os.getpid()))
            pattern = bytes([0x7F, 0x00] * 2048)
            while True:
                sys.stdout.buffer.write(pattern)
                sys.stdout.buffer.flush()
                time.sleep(0.05)
            """);
    }

    /// <summary>
    /// <c>#!&lt;absolute python3 path&gt;</c> for the fake tools' shebang — resolved via
    /// the CURRENT (unsandboxed) PATH, which is still intact when the tools are written.
    /// </summary>
    private static string Python3Shebang()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, "python3");
            if (File.Exists(candidate))
                return $"#!{candidate}";
        }
        throw new InvalidOperationException("python3 not found on PATH — required for the fake capture tools");
    }

    private static string Py(string value) => "'" + value.Replace("'", "") + "'";

    private static async Task<string[]> ReadRecordedArgsAsync(string argsFile)
    {
        await TestWait.UntilAsync(() => File.Exists(argsFile), "fake tool to record its arguments");
        return (await File.ReadAllLinesAsync(argsFile)).Where(l => l.Length > 0).ToArray();
    }

    // -- tool resolution (§6.2: pw-record preferred, arecord fallback) --------------------------

    [LinuxFact("pw-record/arecord capture is Linux-only")]
    public async Task Start_PrefersPwRecord_WithExpectedArguments()
    {
        var toolDir = _dir.Combine("bin-pw");
        var argsFile = _dir.Combine("pw-args.txt");
        var pidFile = _dir.Combine("pw.pid");
        WriteFakeTool(toolDir, "pw-record", argsFile, pidFile);
        UsePath(toolDir);

        await using var capture = new ExternalMicrophoneCapture();
        await capture.StartAsync(); // default options: 16 kHz mono

        Assert.True(capture.IsRecording);
        Assert.True(capture.PeakLevel > 0f);

        var args = await ReadRecordedArgsAsync(argsFile);
        Assert.Equal(["--rate", "16000", "--channels", "1", "--format", "s16", "-"], args);

        var result = await capture.StopAsync();
        AssertWav(result);
        await TestWait.UntilAsync(() => TestWait.IsProcessGone(ReadPid(pidFile)), "pw-record killed by PID");
    }

    [LinuxFact("pw-record/arecord capture is Linux-only")]
    public async Task Start_DeviceOption_AddsTargetArgument()
    {
        var toolDir = _dir.Combine("bin-dev");
        var argsFile = _dir.Combine("dev-args.txt");
        var pidFile = _dir.Combine("dev.pid");
        WriteFakeTool(toolDir, "pw-record", argsFile, pidFile);
        UsePath(toolDir);

        await using var capture = new ExternalMicrophoneCapture();
        await capture.StartAsync(new MicrophoneCaptureOptions { Device = "node-42" });

        var args = await ReadRecordedArgsAsync(argsFile);
        Assert.Equal(["--rate", "16000", "--channels", "1", "--format", "s16", "--target", "node-42", "-"], args);

        await capture.StopAsync();
    }

    [LinuxFact("pw-record/arecord capture is Linux-only")]
    public async Task Start_FallsBackToArecord_WhenPwRecordAbsent()
    {
        var toolDir = _dir.Combine("bin-alsa");
        var argsFile = _dir.Combine("alsa-args.txt");
        var pidFile = _dir.Combine("alsa.pid");
        WriteFakeTool(toolDir, "arecord", argsFile, pidFile);
        UsePath(toolDir);

        await using var capture = new ExternalMicrophoneCapture();
        await capture.StartAsync();

        var args = await ReadRecordedArgsAsync(argsFile);
        Assert.Equal(["-q", "-t", "raw", "-f", "S16_LE", "-r", "16000", "-c", "1", "-"], args);

        await capture.StopAsync();
        await TestWait.UntilAsync(() => TestWait.IsProcessGone(ReadPid(pidFile)), "arecord killed by PID");
    }

    [LinuxFact("pw-record/arecord capture is Linux-only")]
    public async Task Start_NoCaptureTool_ThrowsActionableError()
    {
        UsePath(_dir.Combine("empty-bin")); // PATH without pw-record and arecord

        await using var capture = new ExternalMicrophoneCapture();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => capture.StartAsync());
        Assert.Contains("No microphone capture tool found", ex.Message);
    }

    [Theory]
    [InlineData(1_000)]  // below the 8000 Hz floor
    [InlineData(192_000)] // above the 96000 Hz ceiling
    public async Task Start_InvalidSampleRate_Throws(int sampleRateHz)
    {
        await using var capture = new ExternalMicrophoneCapture();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => capture.StartAsync(new MicrophoneCaptureOptions { SampleRateHz = sampleRateHz }));
    }

    // -- max-duration cap (§5.2 Talk: hard per-recording limit) ------------------------------------

    [LinuxFact("pw-record/arecord capture is Linux-only")]
    public async Task MaxDuration_StopsCaptureAutomatically_FinalElapsedReported()
    {
        var toolDir = _dir.Combine("bin-max");
        var argsFile = _dir.Combine("max-args.txt");
        var pidFile = _dir.Combine("max.pid");
        WriteFakeTool(toolDir, "pw-record", argsFile, pidFile);
        UsePath(toolDir);

        await using var capture = new ExternalMicrophoneCapture();
        var max = TimeSpan.FromMilliseconds(600);
        await capture.StartAsync(new MicrophoneCaptureOptions { MaxDuration = max });
        Assert.True(capture.IsRecording);

        // The watchdog stops the recording on its own — no StopAsync call needed.
        await TestWait.UntilAsync(() => !capture.IsRecording, "max-duration watchdog", TimeSpan.FromSeconds(8));

        var result = await capture.StopAsync(); // still returns the captured buffer

        AssertWav(result);
        Assert.InRange(result.Duration.TotalSeconds, max.TotalSeconds * 0.8, 10);
        var pid = ReadPid(pidFile);
        await TestWait.UntilAsync(() => TestWait.IsProcessGone(pid), $"watchdog-stopped tool pid {pid} gone");
    }

    [LinuxFact("pw-record/arecord capture is Linux-only")]
    public async Task StopAsync_EarlyStop_CancelsWatchdog_NoOrphan()
    {
        var toolDir = _dir.Combine("bin-early");
        var argsFile = _dir.Combine("early-args.txt");
        var pidFile = _dir.Combine("early.pid");
        WriteFakeTool(toolDir, "pw-record", argsFile, pidFile);
        UsePath(toolDir);

        await using var capture = new ExternalMicrophoneCapture();
        await capture.StartAsync(new MicrophoneCaptureOptions { MaxDuration = TimeSpan.FromSeconds(60) });
        await capture.StopAsync(); // user stops long before the cap

        var pid = ReadPid(pidFile);
        await TestWait.UntilAsync(() => TestWait.IsProcessGone(pid), $"early-stopped tool pid {pid} gone");
    }

    // -- helpers -----------------------------------------------------------------------------------

    private static void AssertWav(MicrophoneCaptureResult result)
    {
        Assert.Equal(16_000, result.SampleRateHz);
        Assert.Equal(1, result.Channels);
        Assert.True(result.Wav.Length > Eva.Backend.Services.Audio.WavWriter.HeaderSize, "audio data captured");
        var header = Eva.Backend.Services.Audio.WavWriter.BuildHeader(
            result.SampleRateHz, result.Channels, result.Wav.Length - Eva.Backend.Services.Audio.WavWriter.HeaderSize);
        Assert.Equal(header, result.Wav[..Eva.Backend.Services.Audio.WavWriter.HeaderSize]);
        Assert.True(HasNonZeroSamples(result.Wav));
    }

    private static bool HasNonZeroSamples(byte[] wav)
    {
        for (var i = 44; i + 1 < wav.Length; i += 2)
            if (BitConverter.ToInt16(wav, i) != 0) return true;
        return false;
    }

    private static int ReadPid(string pidFile) => int.Parse(File.ReadAllText(pidFile));
}
