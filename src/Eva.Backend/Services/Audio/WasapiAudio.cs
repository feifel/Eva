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

    public WasapiAudioPlayback(ILogger? logger = null, Func<IWavePlayer>? createPlayer = null)
    {
        _log = logger ?? NullLogger.Instance;
        _createPlayer = createPlayer ?? (() => new WasapiOut(AudioClientShareMode.Shared, 200));
    }

    public int ActiveCount => _players.Count;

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

    public ValueTask StopAllAsync()
    {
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

    public ValueTask StopAllAsync() => ValueTask.CompletedTask;
}
