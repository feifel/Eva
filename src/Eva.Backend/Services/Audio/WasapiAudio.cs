using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Eva.Backend.Services.Voice;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace Eva.Backend.Services.Audio;

/// <summary>
/// NAudio/WASAPI shared-mode devices (§6.2). NAudio.Wasapi is netstandard2.0, so this
/// compiles everywhere and is only constructed on Windows (§16).
/// </summary>
public sealed class WasapiDeviceFactory : IAudioDeviceFactory
{
    public IPcmDevice OpenMicrophone(string? deviceId)
    {
        using var enumerator = new MMDeviceEnumerator();
        var device = string.IsNullOrWhiteSpace(deviceId)
            ? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console)
            : enumerator.GetDevice(deviceId);
        return Open(device, d => new WasapiCapture(d));
    }

    public IPcmDevice OpenSystemLoopback()
    {
        using var enumerator = new MMDeviceEnumerator();
        return Open(enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console),
            d => new WasapiLoopbackCapture(d));
    }

    public IDisposable WatchDefaultDevices(Action microphoneChanged, Action outputChanged) =>
        new DefaultDeviceWatch(microphoneChanged, outputChanged);

    private static Device Open(MMDevice device, Func<MMDevice, WasapiCapture> create)
    {
        WasapiCapture? capture = null;
        try
        {
            capture = create(device);
            return new Device(device, capture);
        }
        catch
        {
            capture?.Dispose();
            device.Dispose();
            throw;
        }
    }

    private sealed class DefaultDeviceWatch : IMMNotificationClient, IDisposable
    {
        private readonly MMDeviceEnumerator _enumerator = new();
        private readonly Action _microphone;
        private readonly Action _output;

        public DefaultDeviceWatch(Action microphone, Action output)
        {
            (_microphone, _output) = (microphone, output);
            _enumerator.RegisterEndpointNotificationCallback(this);
        }

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (role == Role.Console)
                (flow == DataFlow.Capture ? _microphone : _output)();
        }

        public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
        public void OnDeviceAdded(string pwstrDeviceId) { }
        public void OnDeviceRemoved(string deviceId) { }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

        public void Dispose()
        {
            _enumerator.UnregisterEndpointNotificationCallback(this);
            _enumerator.Dispose();
        }
    }

    private sealed class Device(MMDevice device, WasapiCapture capture) : IPcmDevice
    {
        public PcmFormat Format { get; } = ToFormat(capture.WaveFormat);

        public void Start(Action<byte[], int> onData, Action<Exception?> onStopped)
        {
            capture.DataAvailable += (_, e) => onData(e.Buffer, e.BytesRecorded);
            capture.RecordingStopped += (_, e) => onStopped(e.Exception);
            capture.StartRecording();
        }

        public void Dispose()
        {
            try
            {
                capture.Dispose();
            }
            finally
            {
                device.Dispose();
            }
        }

        private static PcmFormat ToFormat(WaveFormat format)
        {
            if (format is WaveFormatExtensible extensible)
                format = extensible.ToStandardWaveFormat();
            return new PcmFormat(format.SampleRate, format.Channels, format.BitsPerSample,
                format.Encoding == WaveFormatEncoding.IeeeFloat);
        }
    }
}

/// <summary>
/// §5.3 Read-aloud on Windows: the synthesized WAV is played straight from RAM through the
/// default output device — no temp file, no child process.
/// </summary>
public sealed class WasapiAudioPlayback : IAudioPlayback, IAsyncDisposable
{
    private readonly Func<IWavePlayer> _createPlayer;
    private readonly ILogger _log;

    /// <summary>Tracked players → completion signal for <see cref="WaitUntilIdleAsync"/>
    /// (§6.5 streaming TTS: sentence players are sequenced without overlap).</summary>
    private readonly ConcurrentDictionary<IWavePlayer, TaskCompletionSource> _players = new();

    /// <summary>Wave 2: continuous stream players still running — StopAllAsync
    /// stops each one on shutdown so no audio outlives the app.</summary>
    private readonly ConcurrentDictionary<IAudioStreamPlayer, byte> _activeStreams = new();

    public WasapiAudioPlayback(ILogger? logger = null, Func<IWavePlayer>? createPlayer = null)
    {
        _log = logger ?? NullLogger.Instance;
        _createPlayer = createPlayer ?? (() => new WasapiOut(AudioClientShareMode.Shared, 200));
    }

    public int ActiveCount => _players.Count;

    /// <summary>Number of currently active continuous stream players (tests/diagnostics).</summary>
    public int ActiveStreamCount => _activeStreams.Count;

    public Task<bool> PlayAsync(byte[] wav, CancellationToken ct = default)
    {
        IWavePlayer? player = null;
        WaveFileReader? reader = null;
        try
        {
            reader = new WaveFileReader(new MemoryStream(wav, writable: false));
            player = _createPlayer();
            player.Init(reader);
            var (started, source) = (player, reader);
            player.PlaybackStopped += (_, e) =>
            {
                if (e.Exception is not null)
                    _log.LogWarning("playback stopped: {Message}", e.Exception.Message);
                // Disposing on the playback thread itself would deadlock the join.
                ThreadPool.QueueUserWorkItem(_ => Release(started, source));
            };
            _players[player] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.Play();
            return Task.FromResult(true);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or FormatException
            or UnauthorizedAccessException or ArgumentException)
        {
            _log.LogWarning("no audio output: {Message}", ex.Message);
            if (player is not null)
                Release(player, reader);
            else
                reader?.Dispose();
            return Task.FromResult(false);
        }
        catch
        {
            // n6 (review follow-up): any exception type OUTSIDE the filter above
            // must not leak a tracked player or an incomplete TCS — a stale entry
            // would wedge WaitUntilIdleAsync forever (the streaming player
            // sequencer waits on it with an infinite sentinel). Clean up via the
            // same exception-safe Release path, then RETHROW: an unexpected
            // failure stays an honest error, not a silent "no output".
            if (player is not null)
                Release(player, reader);
            else
                reader?.Dispose();
            throw;
        }
    }

    /// <summary>Completes when no tracked player is left (§6.5 streaming TTS).</summary>
    public async Task WaitUntilIdleAsync(CancellationToken ct = default)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var completions = _players.Values.Select(c => c.Task).ToArray();
            if (completions.Length == 0)
                return;
            using var sentinel = Task.Delay(Timeout.InfiniteTimeSpan, ct);
            var finished = await Task.WhenAny([.. completions, sentinel]).ConfigureAwait(false);
            if (ReferenceEquals(finished, sentinel))
                throw new OperationCanceledException(ct);
        }
    }

    /// <summary>
    /// Wave 2 (§6.5 Read-aloud gaplessness): opens ONE continuous WASAPI shared-mode
    /// output fed with s16le mono PCM through a custom <see cref="IWaveProvider"/>, so
    /// the streaming read-aloud has no per-sentence spawn/drain boundary pause. Returns
    /// <c>null</c> (→ the caller falls back to per-chunk <see cref="PlayAsync"/>) when no
    /// output device is available. Active streams are stopped by <see cref="StopAllAsync"/>.
    /// </summary>
    public IAudioStreamPlayer? OpenStream(int sampleRateHz)
    {
        if (sampleRateHz <= 0)
            return null;
        // Wave-2 review M1 (follow-up): the player is declared OUTSIDE the try
        // so the catch below can dispose it — Init/Play failures otherwise leak
        // the WASAPI device (an MMDevice COM reference per failed read).
        // Mirrors the Wave-1 PlayAsync cleanup above.
        IWavePlayer? player = null;
        try
        {
            var format = new WaveFormat(sampleRateHz, 16, 1); // PCM s16le mono
            var provider = new ContinuousPcmProvider(format);
            player = _createPlayer();
            player.Init(provider);
            Exception? deviceError = null;
            player.PlaybackStopped += (_, e) =>
            {
                if (e.Exception is not null)
                {
                    deviceError = e.Exception;
                    _log.LogWarning("continuous playback device stopped: {Message}", e.Exception.Message);
                }
            };
            player.Play();
            // onFinished receives the player instance (not a captured local), so the
            // dictionary entry is removed exactly once when the stream ends — no
            // self-reference in the initializer and no leak across read-alouds.
            var stream = new WasapiStreamPlayer(player, provider, sampleRateHz, _log,
                () => deviceError, finished => _activeStreams.TryRemove(finished, out _));
            _activeStreams[stream] = 0;
            return stream;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or FormatException
            or UnauthorizedAccessException or ArgumentException)
        {
            _log.LogWarning("no continuous audio output: {Message} — falling back to per-chunk playback",
                ex.Message);
            if (player is not null)
            {
                // M1: Init/Play may have half-created the device — dispose it
                // (dispose also stops playback) so no COM reference leaks.
                try { player.Dispose(); }
                catch (Exception disposeEx)
                {
                    _log.LogDebug(disposeEx, "continuous player dispose after failed open");
                }
            }
            return null;
        }
    }

    public ValueTask StopAllAsync()
    {
        // Wave 2: stop continuous stream players first (no audio outlives the app).
        foreach (var stream in _activeStreams.Keys.ToArray())
        {
            try { stream.Cancel(); }
            catch (Exception ex) { _log.LogWarning("failed to stop stream player: {Message}", ex.Message); }
            _activeStreams.TryRemove(stream, out _);
        }
        foreach (var player in _players.Keys.ToArray())
            Release(player, null);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => StopAllAsync();

    private void Release(IWavePlayer player, IDisposable? reader)
    {
        var completion = _players.TryRemove(player, out var c) ? c : null;
        try
        {
            player.Dispose();
            reader?.Dispose();
        }
        catch (Exception ex)
        {
            _log.LogWarning("player dispose failed: {Message}", ex.Message);
        }
        finally
        {
            completion?.TrySetResult();
        }
    }
}

/// <summary><c>audio:playback=silent</c> — accepts and discards (tests and QA never make noise).</summary>
public sealed class SilentAudioPlayback : IAudioPlayback
{
    public Task<bool> PlayAsync(byte[] wav, CancellationToken ct = default) => Task.FromResult(true);

    public Task WaitUntilIdleAsync(CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>Wave 2: a discarding continuous stream (tests/QA never make noise).</summary>
    public IAudioStreamPlayer OpenStream(int sampleRateHz) => new NullAudioStreamPlayer(sampleRateHz);

    public ValueTask StopAllAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Wave 2 continuous PCM source for WASAPI playback: an in-memory buffer that
/// ALWAYS returns a full read (padding with silence when the feed is dry), so the
/// output device never observes a short read / end-of-stream. An explicit
/// enqueued-vs-consumed counter lets <see cref="WasapiStreamPlayer"/> detect
/// "fully drained". Growth is bounded by the read-aloud length (synthesis runs at
/// roughly real time, so the lead stays small); no true backpressure is needed at
/// the ~1.1× synthesis rate — the buffer simply absorbs the rate difference.
/// </summary>
internal sealed class ContinuousPcmProvider : IWaveProvider
{
    private readonly object _gate = new();
    private readonly List<byte[]> _chunks = new(); // enqueued, not yet consumed
    private long _totalEnqueued;
    private long _consumed;
    private bool _feedClosed;

    public WaveFormat WaveFormat { get; }

    public ContinuousPcmProvider(WaveFormat waveFormat)
    {
        WaveFormat = waveFormat;
    }

    /// <summary>Bytes enqueued but not yet handed to the device.</summary>
    public long BytesBuffered
    {
        get { lock (_gate) return _totalEnqueued - _consumed; }
    }

    public bool FeedClosed
    {
        get { lock (_gate) return _feedClosed; }
    }

    public void Enqueue(byte[] pcm)
    {
        lock (_gate)
        {
            _chunks.Add(pcm);
            _totalEnqueued += pcm.Length;
        }
    }

    public void CloseFeed()
    {
        lock (_gate) _feedClosed = true;
    }

    /// <summary>Drains up to <paramref name="count"/> bytes into <paramref name="buffer"/>,
    /// zero-padding the remainder — always returns exactly <paramref name="count"/>.</summary>
    public int Read(byte[] buffer, int offset, int count)
    {
        var produced = 0;
        lock (_gate)
        {
            while (produced < count && _chunks.Count > 0)
            {
                var head = _chunks[0];
                var take = Math.Min(head.Length, count - produced);
                Buffer.BlockCopy(head, 0, buffer, offset + produced, take);
                if (take == head.Length)
                    _chunks.RemoveAt(0);
                else
                {
                    var rest = new byte[head.Length - take];
                    Buffer.BlockCopy(head, take, rest, 0, rest.Length);
                    _chunks[0] = rest;
                }
                produced += take;
                _consumed += take;
            }
        }
        if (produced < count)
            Array.Clear(buffer, offset + produced, count - produced);
        return count;
    }
}

/// <summary>
/// Wave 2 continuous stream player (Windows): ONE WASAPI shared-mode output fed from
/// a <see cref="ContinuousPcmProvider"/>, so the streaming read-aloud has no
/// per-sentence spawn/drain boundary pause. Cancel/Complete are idempotent and both
/// unregister the stream from its owner; a device failure surfaces as
/// <see cref="IOException"/> (m4: audio never outlives a failed read).
/// </summary>
internal sealed class WasapiStreamPlayer : IAudioStreamPlayer
{
    private const int DrainPollMs = 25;
    private const int TailDelayMs = 200; // let WasapiOut's ~200 ms buffer play out

    private readonly IWavePlayer _player;
    private readonly ContinuousPcmProvider _provider;
    private readonly ILogger _log;
    private readonly Func<Exception?> _getDeviceError;
    private readonly Action<IAudioStreamPlayer>? _onFinished;
    private int _ended;

    public WasapiStreamPlayer(IWavePlayer player, ContinuousPcmProvider provider,
        int sampleRateHz, ILogger log, Func<Exception?> getDeviceError,
        Action<IAudioStreamPlayer>? onFinished)
    {
        _player = player;
        _provider = provider;
        SampleRateHz = sampleRateHz;
        _log = log;
        _getDeviceError = getDeviceError;
        _onFinished = onFinished;
    }

    public int SampleRateHz { get; }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ThrowIfDeviceFailed();
        if (Volatile.Read(ref _ended) != 0)
            throw new IOException("stream player has already ended");
        _provider.Enqueue(pcm.ToArray());
        return ValueTask.CompletedTask;
    }

    public async Task CompleteAsync(CancellationToken ct = default)
    {
        _provider.CloseFeed();
        ThrowIfDeviceFailed();
        // Wait for the device to consume everything we enqueued (it pulls at real time).
        while (_provider.BytesBuffered > 0)
        {
            ct.ThrowIfCancellationRequested();
            ThrowIfDeviceFailed();
            await Task.Delay(DrainPollMs, ct).ConfigureAwait(false);
        }
        // Let the player's internal buffer play out so the tail is not clipped.
        await Task.Delay(TailDelayMs, ct).ConfigureAwait(false);
        ThrowIfDeviceFailed();
        Finish();
    }

    public void Cancel() => Finish();

    public ValueTask DisposeAsync()
    {
        Cancel();
        return ValueTask.CompletedTask;
    }

    private void ThrowIfDeviceFailed()
    {
        if (_getDeviceError() is Exception deviceError)
            throw new IOException("continuous playback device failed", deviceError);
    }

    private void Finish()
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0)
            return;
        try { _player.Stop(); }
        catch (Exception ex) { _log.LogWarning("stream player stop failed: {Message}", ex.Message); }
        try { _player.Dispose(); }
        catch (Exception ex) { _log.LogWarning("stream player dispose failed: {Message}", ex.Message); }
        try { _onFinished?.Invoke(this); }
        catch (Exception ex) { _log.LogWarning("stream player finish callback failed: {Message}", ex.Message); }
    }
}
