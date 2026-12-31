using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Eva.Backend.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Audio;

/// <summary>One opened capture endpoint. Disposing stops it.</summary>
public interface IPcmDevice : IDisposable
{
    PcmFormat Format { get; }

    /// <summary><paramref name="onStopped"/> fires with the cause when the device dies.</summary>
    void Start(Action<byte[], int> onData, Action<Exception?> onStopped);
}

/// <summary>The hardware seam under <see cref="DeviceAudioCapture"/> (WASAPI, or a test fake).</summary>
public interface IAudioDeviceFactory
{
    IPcmDevice OpenMicrophone(string? deviceId);

    /// <summary>Loopback of the default render device (what the speakers play).</summary>
    IPcmDevice OpenSystemLoopback();

    /// <summary>Calls back when the DEFAULT microphone / output device changes.</summary>
    IDisposable? WatchDefaultDevices(Action microphoneChanged, Action outputChanged) => null;
}

/// <summary>
/// §6.2/§6.5 capture over callback devices: microphone, optionally mixed with system audio,
/// delivered as 16 kHz mono PCM. Everything stays in RAM (§6.1): a Talk recording is
/// buffered until stop; the rolling stream (no max duration) is never accumulated.
/// </summary>
public sealed class DeviceAudioCapture : IMicrophoneCapture, IAudioCaptureProvider
{
    private const int Rate = 16000;

    private readonly IAudioDeviceFactory _devices;
    private readonly ILogger _log;
    private readonly string? _defaultDevice;
    private readonly object _gate = new();
    private readonly TimeSpan _loopbackRetry;
    private Session? _talk;   // buffered Talk recording, kept until StopAsync even when expired
    private Session? _stream; // rolling stream, retains nothing

    public DeviceAudioCapture(IAudioDeviceFactory devices, ILogger? logger = null, string? defaultDevice = null,
        TimeSpan? loopbackRetry = null)
    {
        _loopbackRetry = loopbackRetry ?? TimeSpan.FromSeconds(1);
        _devices = devices;
        _log = logger ?? NullLogger.Instance;
        _defaultDevice = string.IsNullOrWhiteSpace(defaultDevice) ? null : defaultDevice.Trim();
    }

    public bool SupportsSystemAudio => true;

    /// <summary>A Talk recording is live (the rolling stream does not count).</summary>
    public bool IsRecording => _talk is { Finished: false };

    public TimeSpan Elapsed => _talk?.Elapsed.Elapsed ?? TimeSpan.Zero;

    public float PeakLevel => _talk?.Peak ?? 0f;

    internal long RetainedBytes => (_talk?.BufferedBytes ?? 0) + (_stream?.BufferedBytes ?? 0);

    public Task StartAsync(MicrophoneCaptureOptions? options = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Open(options ?? new MicrophoneCaptureOptions(), stream: false);
        return Task.CompletedTask;
    }

    public Task<MicrophoneCaptureResult> StopAsync(CancellationToken ct = default)
    {
        Session session;
        lock (_gate)
        {
            session = _talk ?? throw new InvalidOperationException("No microphone recording in progress");
            _talk = null;
        }

        session.Close();
        var pcm = session.Buffered();
        if (pcm.Length == 0 && session.Error is { } error)
            throw error;
        var wav = WavWriter.BuildWav(pcm, Rate, 1);
        Array.Clear(pcm);
        return Task.FromResult(new MicrophoneCaptureResult(
            wav, Rate, 1, TimeSpan.FromSeconds((wav.Length - 44) / (2.0 * Rate))));
    }

    public async IAsyncEnumerable<AudioChunk> CaptureMicrophoneAsync(
        [EnumeratorCancellation] CancellationToken ct = default, MicrophoneCaptureOptions? options = null)
    {
        var session = Open(options ?? new MicrophoneCaptureOptions(), stream: true);
        try
        {
            await foreach (var chunk in session.Chunks!.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                yield return new AudioChunk(chunk, $"audio/x-pcm;rate={Rate};channels=1;bits=16");
        }
        finally
        {
            Release(session);
        }
    }

    public ValueTask DisposeAsync()
    {
        Session? talk, stream;
        lock (_gate)
        {
            (talk, stream) = (_talk, _stream);
            _talk = _stream = null;
        }

        talk?.Close();
        stream?.Close();
        return ValueTask.CompletedTask;
    }

    private Session Open(MicrophoneCaptureOptions options, bool stream)
    {
        lock (_gate)
        {
            if (_talk is { Finished: false } || _stream is { Finished: false })
                throw new MicrophoneConflictException("A microphone recording is already in progress");

            var session = new Session(stream) { Sink = stream ? null : options.PcmBlockSink };
            try
            {
                var device = options.Device ?? _defaultDevice;
                session.Microphone = OpenDevice(() => _devices.OpenMicrophone(device));
                var microphone = new PcmConverter(session.Microphone.Format);
                if (options.IncludeSystemAudio && TryOpenLoopback(session, options) is { } failure)
                    SystemAudioFailed(session, options, failure);
                session.Microphone.Start(
                    (data, count) => session.OnMicrophone(microphone.Convert(data.AsSpan(0, count))),
                    error => session.Finish(error is null ? null : AudioCaptureException.From(error, lost: true)));
                session.Watch = Watch(session, options, pinned: device is not null);
            }
            catch (Exception ex)
            {
                session.Close();
                if (ex is AudioCaptureException)
                    throw;
                throw AudioCaptureException.From(ex);
            }

            if (options.MaxDuration is { } max)
                session.Watchdog = new Timer(_ => session.StopDevices(), null, max, Timeout.InfiniteTimeSpan);
            _log.LogInformation("Microphone capture started (16 kHz mono, system audio {System}, max {Max})",
                session.HasSystem, options.MaxDuration?.ToString() ?? "none");
            if (stream)
            {
                _stream?.Close();
                _stream = session;
            }
            else
            {
                _talk?.Close();
                _talk = session;
            }

            return session;
        }
    }

    /// <summary>Follows default-device changes: an unpinned microphone ends the session as
    /// lost (the rolling capture reopens), the loopback moves to the new output.</summary>
    private IDisposable? Watch(Session session, MicrophoneCaptureOptions options, bool pinned)
    {
        try
        {
            // Off the notification thread: WASAPI forbids re-entrant device calls there.
            return _devices.WatchDefaultDevices(
                () => ThreadPool.QueueUserWorkItem(_ =>
                {
                    if (pinned)
                        return;
                    session.Finish(new AudioCaptureException(AudioErrorKind.DeviceLost, "the default microphone changed"));
                    session.StopDevices();
                }),
                () => ThreadPool.QueueUserWorkItem(_ =>
                {
                    if (!options.IncludeSystemAudio || session.Closing)
                        return;
                    Discard(session.SwapSystem(null));
                    if (TryOpenLoopback(session, options) is { } failure)
                        SystemAudioFailed(session, options, failure);
                    else
                        options.SystemAudioRestored?.Invoke();
                }));
        }
        catch (Exception ex)
        {
            _log.LogWarning("cannot watch default audio devices: {Message}", ex.Message);
            return null;
        }
    }

    /// <summary>Opens and starts the loopback; returns the failure instead of throwing, as
    /// it must never take the microphone down.</summary>
    private AudioCaptureException? TryOpenLoopback(Session session, MicrophoneCaptureOptions options)
    {
        IPcmDevice? device = null;
        try
        {
            device = OpenDevice(_devices.OpenSystemLoopback);
            var opened = device;
            var converter = new PcmConverter(opened.Format);
            Discard(session.SwapSystem(opened));
            opened.Start(
                (data, count) =>
                {
                    if (session.IsSystem(opened))
                        session.OnSystem(converter.Convert(data.AsSpan(0, count)));
                },
                error =>
                {
                    if (error is null || session.Closing || !session.DropSystem(opened))
                        return;
                    // Never dispose on the device's own thread.
                    ThreadPool.QueueUserWorkItem(_ => Discard(opened));
                    SystemAudioFailed(session, options, AudioCaptureException.From(error, lost: true));
                });
            if (session.Closing)
                Discard(session.SwapSystem(null)); // closed while we were opening
            return null;
        }
        catch (Exception ex)
        {
            if (device is not null)
            {
                session.DropSystem(device);
                Discard(device);
            }

            return ex as AudioCaptureException ?? AudioCaptureException.From(ex);
        }
    }

    private void SystemAudioFailed(Session session, MicrophoneCaptureOptions options, AudioCaptureException error)
    {
        _log.LogWarning("System audio unavailable ({Kind}): {Message} — microphone only", error.Kind, error.Message);
        options.SystemAudioFailed?.Invoke(error);
        RetryLoopback(session, options);
    }

    private void RetryLoopback(Session session, MicrophoneCaptureOptions options)
    {
        if (!session.BeginRetry())
            return;
        _ = Task.Run(async () =>
        {
            var restored = false;
            try
            {
                var delay = _loopbackRetry;
                while (!restored && !session.Closing)
                {
                    await Task.Delay(delay, session.Stopped).ConfigureAwait(false);
                    restored = session.HasSystem || TryOpenLoopback(session, options) is null;
                    delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.FromSeconds(30).Ticks));
                }
            }
            catch (OperationCanceledException)
            {
                // session closed
            }
            finally
            {
                session.EndRetry();
            }

            if (!restored || session.Closing)
                return;
            _log.LogInformation("System audio restored");
            options.SystemAudioRestored?.Invoke();
            if (!session.HasSystem)
                RetryLoopback(session, options); // lost again before the retry had ended
        });
    }

    private void Release(Session session)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_stream, session))
                _stream = null;
        }

        session.Close();
    }

    private static void Discard(IPcmDevice? device)
    {
        try
        {
            device?.Dispose();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"capture device dispose failed: {ex.Message}"); // e.g. unplugged
        }
    }

    private static IPcmDevice OpenDevice(Func<IPcmDevice> open)
    {
        try
        {
            return open();
        }
        catch (Exception ex) when (ex is not AudioCaptureException)
        {
            throw AudioCaptureException.From(ex);
        }
    }

    private sealed class Session(bool stream)
    {
        private readonly MonoMixer _mixer = new();
        private readonly MemoryStream _buffer = new();
        private readonly object _sync = new();
        private int _stopped;

        public Channel<byte[]>? Chunks { get; } = stream
            ? Channel.CreateBounded<byte[]>(new BoundedChannelOptions(6000) { FullMode = BoundedChannelFullMode.DropOldest })
            : null;

        private readonly CancellationTokenSource _cancel = new();
        private IPcmDevice? _system;
        private int _retrying;

        public Action<ReadOnlyMemory<byte>>? Sink { get; set; }
        public IPcmDevice? Microphone { get; set; }
        public IDisposable? Watch { get; set; }
        public CancellationToken Stopped => _cancel.Token;
        public bool HasSystem => _system is not null;
        public long BufferedBytes => _buffer.Length;

        public IPcmDevice? SwapSystem(IPcmDevice? next) => Interlocked.Exchange(ref _system, next);
        public bool IsSystem(IPcmDevice device) => ReferenceEquals(_system, device);
        public bool DropSystem(IPcmDevice device) =>
            ReferenceEquals(Interlocked.CompareExchange(ref _system, null, device), device);
        public bool BeginRetry() => Interlocked.Exchange(ref _retrying, 1) == 0;
        public void EndRetry() => Interlocked.Exchange(ref _retrying, 0);
        public Timer? Watchdog { get; set; }
        public Stopwatch Elapsed { get; } = Stopwatch.StartNew();
        public AudioCaptureException? Error { get; private set; }
        public float Peak { get; private set; }
        public volatile bool Finished;
        public bool Closing => _stopped != 0;

        public void OnSystem(float[] samples)
        {
            lock (_sync)
                _mixer.AddSystem(samples);
        }

        public void OnMicrophone(float[] samples)
        {
            if (Finished || samples.Length == 0)
                return;
            lock (_sync)
            {
                var pcm = _mixer.MixMicrophone(samples);
                var peak = 0f;
                foreach (var sample in samples)
                    peak = Math.Max(peak, Math.Abs(sample));
                Peak = Math.Max(Peak * 0.85f, Math.Min(1f, peak));
                if (Chunks is not null)
                    Chunks.Writer.TryWrite(pcm);
                else
                {
                    _buffer.Write(pcm);
                    if (Sink is { } sink)
                    {
                        // Live tap (PcmBlockSink): never let a consumer break capture.
                        try { sink(pcm); }
                        catch (Exception) { /* ignored — capture continues */ }
                    }
                }
            }
        }

        public void Finish(AudioCaptureException? error)
        {
            if (Closing)
                return;
            Error ??= error;
            Finished = true;
            Elapsed.Stop();
            Chunks?.Writer.TryComplete(Error);
        }

        /// <summary>Stops the hardware; the buffered audio stays retrievable.</summary>
        public void StopDevices()
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0)
                return;
            Finished = true;
            Elapsed.Stop();
            _cancel.Cancel();
            Watch?.Dispose();
            Discard(Microphone);
            Discard(SwapSystem(null));
            Chunks?.Writer.TryComplete(Error);
        }

        public void Close()
        {
            Watchdog?.Dispose();
            StopDevices();
        }

        public byte[] Buffered()
        {
            lock (_sync)
            {
                var pcm = _buffer.ToArray();
                Array.Clear(_buffer.GetBuffer());
                _buffer.SetLength(0);
                return pcm;
            }
        }
    }
}
