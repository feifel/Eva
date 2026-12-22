using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Processes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Audio;

/// <summary>
/// Linux microphone capture (§6.2/§6.5/§5.2): spawns <c>pw-record</c> (preferred) or
/// <c>arecord</c> (fallback) writing raw PCM 16-bit to a pipe, streams it into RAM and
/// assembles a WAV on stop. Audio never touches disk (§6.1/§9): the child writes to
/// stdout, not to a file, and the buffer is RAM-only. The capture tool is a child
/// process Eva started itself — it is stopped by PID only (SIGTERM → wait → SIGKILL),
/// never by pattern.
/// </summary>
public sealed class ExternalMicrophoneCapture : IMicrophoneCapture, IAudioCaptureProvider
{
    private const int ReadBufferSize = 32_768;
    private const int StderrTailLines = 20;

    private readonly ILogger _log;
    private readonly string? _defaultDevice;
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private RecordingSession? _session;
    private MicrophoneCaptureResult? _lastResult;
    private volatile bool _disposed;

    public ExternalMicrophoneCapture(ILogger? logger = null, string? defaultDevice = null)
    {
        _log = logger ?? NullLogger.Instance;
        _defaultDevice = string.IsNullOrWhiteSpace(defaultDevice) ? null : defaultDevice.Trim();
    }

    // -- IMicrophoneCapture ----------------------------------------------------------

    public bool IsRecording => _session is { } session && !session.Finished;

    public TimeSpan Elapsed => _session is { } session ? session.GetElapsed() : TimeSpan.Zero;

    public float PeakLevel => _session?.Peak ?? 0f;

    public async Task StartAsync(MicrophoneCaptureOptions? options = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _sessionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_session is { Finished: false })
                throw new InvalidOperationException("A microphone recording is already in progress");

            var capture = Normalize(options ?? new MicrophoneCaptureOptions());
            // Per-call device selector wins over the constructor-injected default —
            // otherwise MicrophoneCaptureOptions.Device would be dead config.
            var device = !string.IsNullOrWhiteSpace(capture.Device) ? capture.Device.Trim() : _defaultDevice;
            var (fileName, arguments) = BuildCaptureCommand(capture, device);

            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var argument in arguments)
                psi.ArgumentList.Add(argument);

            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            var session = new RecordingSession(capture, process, _log);
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                    session.AppendStderr(e.Data);
            };

            process.Start();
            process.BeginErrorReadLine();
            _session = session;
            _lastResult = null;

            session.ReaderTask = Task.Run(() => ReadLoopAsync(session));

            // Fail fast when the tool dies immediately (missing device, bad args, …).
            using var startupGrace = CancellationTokenSource.CreateLinkedTokenSource(ct);
            startupGrace.CancelAfter(TimeSpan.FromMilliseconds(600));
            try
            {
                await process.WaitForExitAsync(startupGrace.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // still alive after the grace window — normal
            }

            if (process.HasExited)
            {
                _session = null;
                throw new InvalidOperationException(
                    $"Capture tool '{fileName}' exited immediately (code {process.ExitCode}): " +
                    $"{session.DescribeStderr()}");
            }

            if (capture.MaxDuration is { } max)
                session.WatchdogTask = Task.Run(() => WatchMaxDurationAsync(session, max));

            _log.LogInformation("Microphone capture started ({Tool}, {Rate} Hz, {Channels} ch, max {Max})",
                fileName, capture.SampleRateHz, capture.Channels,
                capture.MaxDuration?.ToString() ?? "none");
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    public async Task<MicrophoneCaptureResult> StopAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _sessionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = _session;
            if (session is null)
                return _lastResult ?? throw new InvalidOperationException("No microphone recording in progress");

            // Stop the max-duration watchdog and terminate the child (our own PID only).
            session.StopSignal.Cancel();
            await TerminateAsync(session.Process).ConfigureAwait(false);

            if (session.ReaderTask is not null)
            {
                try { await session.ReaderTask.ConfigureAwait(false); }
                catch (Exception ex) { _log.LogWarning(ex, "Capture reader failed while draining"); }
            }

            var result = BuildResult(session);
            _lastResult = result;
            _session = null;
            return result;
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;

        try
        {
            if (_session is { } session)
            {
                session.StopSignal.Cancel();
                await TerminateAsync(session.Process).ConfigureAwait(false);
                if (session.ReaderTask is not null)
                {
                    try { await session.ReaderTask.ConfigureAwait(false); }
                    catch (Exception) { /* best effort */ }
                }
                session.Process.Dispose();
                _session = null;
            }
        }
        finally
        {
            _sessionGate.Dispose();
        }
    }

    // -- IAudioCaptureProvider (rolling-chunk surface, §7) -----------------------------

    /// <inheritdoc />
    public async IAsyncEnumerable<AudioChunk> CaptureMicrophoneAsync(
        [EnumeratorCancellation] CancellationToken ct = default, MicrophoneCaptureOptions? options = null)
    {
        // Caller options win; only the device default is merged in. The Audio→TODO
        // rolling capture passes MaxDuration = null so the session runs until the
        // toggle turns off (no 120 s Talk-cap watchdog churn).
        var effective = options ?? new MicrophoneCaptureOptions();
        if (string.IsNullOrWhiteSpace(effective.Device))
            effective = effective with { Device = _defaultDevice };
        await StartAsync(effective, ct).ConfigureAwait(false);

        // m7 (review round): no `_session!` — a concurrent StopAsync (or a tool that
        // died during the startup grace) leaves the session null; surface that as a
        // clean error instead of an NRE mid-iteration.
        var session = _session
            ?? throw new InvalidOperationException(
                "microphone capture session ended before streaming could start (concurrent stop?)");

        // m7: the chunk channel is created LAZILY, only for this streaming surface —
        // Talk sessions (IMicrophoneCapture) never allocate one (it used to be an
        // unbounded channel every Talk recording fed into, growing without bound).
        var channel = session.EnsureChunkChannel();
        if (session.Finished)
            channel.Writer.TryComplete(); // the reader already ended before we subscribed

        var format = $"audio/x-pcm;rate={session.Options.SampleRateHz};channels={session.Options.Channels};bits=16";
        try
        {
            await foreach (var chunk in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                yield return new AudioChunk(chunk, format);
        }
        finally
        {
            // Caller stopped enumerating (or cancelled) — finalize the recording.
            try { _ = await StopAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { _log.LogWarning(ex, "Microphone capture finalize failed"); }
        }
    }

    /// <inheritdoc />
    public IAsyncEnumerable<AudioChunk> CaptureSystemAudioAsync(CancellationToken ct = default) =>
        throw new NotSupportedException(
            "System-audio loopback is not implemented on Linux in Phases 0–6 (§6.2: PipeWire " +
            "monitor source lands with the Windows capture work); microphone only for now.");

    // -- internals ---------------------------------------------------------------------

    private static MicrophoneCaptureOptions Normalize(MicrophoneCaptureOptions options)
    {
        if (options.SampleRateHz is < 8000 or > 96000)
            throw new ArgumentOutOfRangeException(nameof(options), "SampleRateHz must be within 8000–96000");
        if (options.Channels is < 1 or > 2)
            throw new ArgumentOutOfRangeException(nameof(options), "Channels must be 1 or 2");
        if (options.MaxDuration is { } max && max <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxDuration must be positive");
        return options;
    }

    /// <summary>
    /// Picks the capture tool and builds its command line. <c>pw-record</c> (PipeWire)
    /// is preferred; <c>arecord</c> (ALSA) is the fallback. Both emit raw PCM s16 to
    /// stdout (<c>-</c>), which this class wraps into a WAV in RAM.
    /// </summary>
    internal static (string FileName, IReadOnlyList<string> Arguments) BuildCaptureCommand(
        MicrophoneCaptureOptions options, string? device)
    {
        var rate = options.SampleRateHz.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var channels = options.Channels.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var pwRecord = ProcessPathResolver.Find("pw-record");
        if (pwRecord is not null)
        {
            var args = new List<string> { "--rate", rate, "--channels", channels, "--format", "s16" };
            if (!string.IsNullOrEmpty(device))
            {
                args.Add("--target");
                args.Add(device);
            }
            args.Add("-"); // raw PCM to stdout
            return (pwRecord, args);
        }

        var arecord = ProcessPathResolver.Find("arecord");
        if (arecord is not null)
        {
            var args = new List<string> { "-q", "-t", "raw", "-f", "S16_LE", "-r", rate, "-c", channels };
            if (!string.IsNullOrEmpty(device))
            {
                args.Add("-D");
                args.Add(device);
            }
            args.Add("-"); // raw PCM to stdout
            return (arecord, args);
        }

        throw new InvalidOperationException(
            "No microphone capture tool found — install PipeWire (pw-record) or ALSA utils (arecord) (§6.2 Linux).");
    }

    private async Task ReadLoopAsync(RecordingSession session)
    {
        try
        {
            var stream = session.Process.StandardOutput.BaseStream;
            var buffer = new byte[ReadBufferSize];
            var pcm = new List<byte[]>();

            while (true)
            {
                int read;
                try
                {
                    // No cancellation token: drain until EOF even after the child is
                    // terminated, so no buffered audio is lost.
                    read = await stream.ReadAsync(buffer).ConfigureAwait(false);
                }
                catch (EndOfStreamException) { break; }
                catch (ObjectDisposedException) { break; }

                if (read <= 0)
                    break;

                var chunk = buffer.AsMemory(0, read);
                session.UpdatePeak(chunk.Span);
                var copy = chunk.ToArray();
                pcm.Add(copy);
                session.ChunkChannel?.Writer.TryWrite(copy);
            }

            lock (session.PcmLock)
            {
                foreach (var part in pcm)
                    session.Buffer.Write(part, 0, part.Length);
            }

            session.FinalElapsed = session.Stopwatch.Elapsed;
            session.Finished = true;
            session.ChunkChannel?.Writer.Complete();
        }
        catch (Exception ex)
        {
            session.FinalElapsed = session.Stopwatch.Elapsed;
            session.Finished = true;
            session.ChunkChannel?.Writer.Complete();
            _log.LogWarning(ex, "Capture reader ended unexpectedly");
        }
    }

    private async Task WatchMaxDurationAsync(RecordingSession session, TimeSpan max)
    {
        try
        {
            await Task.Delay(max, session.StopSignal.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return; // stopped early via StopAsync — the watchdog has nothing to do
        }

        _log.LogInformation("Max recording duration {Max} reached — stopping capture (§5.2 Talk)", max);
        session.Finished = true;
        await TerminateAsync(session.Process).ConfigureAwait(false);
    }

    /// <summary>SIGTERM → 1 s wait → SIGKILL, by PID (never a pattern-based kill).</summary>
    private static async Task TerminateAsync(Process process)
    {
        try
        {
            if (process.HasExited)
                return;

            if (ProcessSignals.IsSupported)
                ProcessSignals.Send(process, ProcessSignals.SigTerm);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (ProcessSignals.IsSupported)
                    ProcessSignals.Send(process, ProcessSignals.SigKill);
                process.Kill(entireProcessTree: false);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException)
        {
            // process already gone / platform without signal API — best effort
        }
    }

    private MicrophoneCaptureResult BuildResult(RecordingSession session)
    {
        var pcm = session.Buffer.ToArray();
        var bytesPerSecond = session.Options.SampleRateHz * session.Options.Channels * WavWriter.BytesPerSample;
        var duration = session.FinalElapsed > TimeSpan.Zero
            ? session.FinalElapsed
            : TimeSpan.FromSeconds(pcm.Length / (double)bytesPerSecond);

        var wav = WavWriter.BuildWav(pcm, session.Options.SampleRateHz, session.Options.Channels);
        return new MicrophoneCaptureResult(wav, session.Options.SampleRateHz, session.Options.Channels, duration);
    }

    private sealed class RecordingSession(
        MicrophoneCaptureOptions options,
        Process process,
        ILogger log)
    {
        public MicrophoneCaptureOptions Options { get; } = options;
        public Process Process { get; } = process;
        public Stopwatch Stopwatch { get; } = Stopwatch.StartNew();
        public System.IO.MemoryStream Buffer { get; } = new();
        public object PcmLock { get; } = new();
        public CancellationTokenSource StopSignal { get; } = new();

        /// <summary>
        /// Rolling-chunk tee for the streaming surface (§7) — LAZY (m7, review round):
        /// only <see cref="EnsureChunkChannel"/> creates it, and only the streaming
        /// caller does. Talk sessions (IMicrophoneCapture) never allocate one, so an
        /// unbounded channel can no longer grow behind a recording nobody streams.
        /// </summary>
        public Channel<byte[]>? ChunkChannel { get; private set; }

        public Channel<byte[]> EnsureChunkChannel() =>
            ChunkChannel ??= Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        public Task? ReaderTask { get; set; }
        public Task? WatchdogTask { get; set; }
        public volatile bool Finished;
        public TimeSpan FinalElapsed { get; set; }
        public float Peak { get; set; }

        private readonly Queue<string> _stderr = new();
        private readonly ILogger _log = log;

        public void AppendStderr(string line)
        {
            _stderr.Enqueue(line);
            while (_stderr.Count > StderrTailLines)
                _stderr.Dequeue();
        }

        public string DescribeStderr()
        {
            var tail = string.Join(" | ", _stderr.TakeLast(3));
            return string.IsNullOrEmpty(tail) ? "<no stderr output>" : tail;
        }

        public TimeSpan GetElapsed() => Finished ? FinalElapsed : Stopwatch.Elapsed;

        /// <summary>Peak |s16| level (0..1) with per-chunk decay.</summary>
        public void UpdatePeak(ReadOnlySpan<byte> pcm)
        {
            var max = 0;
            for (var i = 0; i + 1 < pcm.Length; i += 2)
            {
                var sample = BitConverter.ToInt16(pcm[(i)..]);
                var abs = sample < 0 ? -sample : sample;
                if (abs > max)
                    max = abs;
            }

            var normalized = max / 32767f;
            Peak = Math.Max(Peak * 0.85f, normalized);
        }
    }
}
