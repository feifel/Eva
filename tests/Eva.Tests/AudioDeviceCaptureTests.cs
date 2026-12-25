using System.Runtime.CompilerServices;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Audio;
using Microsoft.Extensions.Configuration;
using NAudio.Wave;

namespace Eva.Tests;

/// <summary>Never let a test host open real audio hardware (Windows defaults to WASAPI).</summary>
internal static class NoRealAudioInTests
{
    [ModuleInitializer]
    internal static void Apply()
    {
        Environment.SetEnvironmentVariable("audio__provider", "fake");
        Environment.SetEnvironmentVariable("audio__playback", "silent");
    }
}

/// <summary>Phase 8c: conversion, mixing, sessions and errors — synthetic buffers only.</summary>
public sealed class AudioDeviceCaptureTests
{
    private static byte[] Floats(int rate, int channels, double seconds, double hz, float amplitude = 0.5f)
    {
        var frames = (int)(rate * seconds);
        var data = new byte[frames * channels * 4];
        for (var i = 0; i < frames; i++)
        {
            var value = BitConverter.GetBytes(amplitude * (float)Math.Sin(2 * Math.PI * hz * i / rate));
            for (var c = 0; c < channels; c++)
                value.CopyTo(data, (i * channels + c) * 4);
        }

        return data;
    }

    private static double Rms(ReadOnlySpan<float> samples)
    {
        double sum = 0;
        foreach (var s in samples)
            sum += s * s;
        return Math.Sqrt(sum / samples.Length);
    }

    [Theory]
    [InlineData(48000)]
    [InlineData(44100)]
    [InlineData(16000)]
    public void Converter_ResamplesStereoFloatToMono16k_InArbitraryChunks(int rate)
    {
        var converter = new PcmConverter(new PcmFormat(rate, 2, 32, IsFloat: true));
        var input = Floats(rate, 2, 1.0, 440);
        var output = new List<float>();
        for (var offset = 0; offset < input.Length; offset += 1001) // splits frames
            output.AddRange(converter.Convert(input.AsSpan(offset, Math.Min(1001, input.Length - offset))));

        Assert.InRange(output.Count, 15900, 16001);
        Assert.InRange(Rms(output.ToArray().AsSpan(500, 15000)), 0.34, 0.37); // 0.5/√2
    }

    [Fact]
    public void Converter_FiltersContentAboveNyquist_AndReadsIntegerFormats()
    {
        var converter = new PcmConverter(new PcmFormat(48000, 1, 32, IsFloat: true));
        Assert.True(Rms(converter.Convert(Floats(48000, 1, 0.5, 12000))) < 0.02);

        byte[] s16 = [0x00, 0x40, 0x00, 0xC0]; // +0.5, -0.5 → stereo average 0
        Assert.Equal([0f], new PcmConverter(new PcmFormat(16000, 2, 16, false)).Convert(s16));
        byte[] s24 = [0x00, 0x00, 0x40];
        Assert.Equal([0.5f], new PcmConverter(new PcmFormat(16000, 1, 24, false)).Convert(s24));
        Assert.Throws<NotSupportedException>(() => new PcmConverter(new PcmFormat(48000, 2, 8, false)));
    }

    [Fact]
    public void Mixer_AddsAndClips_TreatsMissingSystemAudioAsSilence_AndCapsBacklog()
    {
        var mixer = new MonoMixer(maxBacklogSamples: 3);
        mixer.AddSystem([9f, 0.25f, 0.9f, -0.25f]); // the oldest is dropped

        var pcm = mixer.MixMicrophone([0.25f, 0.9f, 0f, 0.5f]);
        var values = Enumerable.Range(0, 4).Select(i => BitConverter.ToInt16(pcm, i * 2)).ToArray();

        Assert.Equal([(short)16384, short.MaxValue, (short)-8192, (short)16384], values);
    }

    private sealed class FakeDevice(int rate = 16000) : IPcmDevice
    {
        private Action<byte[], int>? _data;
        private Action<Exception?>? _stopped;

        public PcmFormat Format { get; } = new(rate, 1, 32, true);
        public bool Disposed { get; private set; }

        public void Start(Action<byte[], int> onData, Action<Exception?> onStopped)
        {
            _data = onData;
            _stopped = onStopped;
        }

        public void Emit(float value, int samples = 1600)
        {
            var data = Enumerable.Range(0, samples).SelectMany(_ => BitConverter.GetBytes(value)).ToArray();
            _data!(data, data.Length);
        }

        public void Unplug() => _stopped!(new System.Runtime.InteropServices.COMException("gone", unchecked((int)0x88890004)));

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeDevices : IAudioDeviceFactory
    {
        public FakeDevice Microphone { get; } = new();
        public FakeDevice System { get; private set; } = new();
        public Action? MicrophoneChanged { get; private set; }
        public Action? OutputChanged { get; private set; }
        public int FailingSystemOpens { get; set; }

        public IDisposable? WatchDefaultDevices(Action microphoneChanged, Action outputChanged)
        {
            (MicrophoneChanged, OutputChanged) = (microphoneChanged, outputChanged);
            return null;
        }
        public Exception? MicrophoneError { get; init; }
        public Exception? SystemError { get; init; }
        public int SystemOpened { get; private set; }

        public IPcmDevice OpenMicrophone(string? deviceId) => MicrophoneError is null ? Microphone : throw MicrophoneError;

        public IPcmDevice OpenSystemLoopback()
        {
            SystemOpened++;
            if (SystemError is not null)
                throw SystemError;
            if (FailingSystemOpens-- > 0)
                throw new InvalidOperationException("not yet");
            if (System.Disposed)
                System = new FakeDevice();
            return System;
        }
    }

    private static short Sample(MicrophoneCaptureResult result, int index) => BitConverter.ToInt16(result.Wav, 44 + index * 2);

    [Theory]
    [InlineData(false, 8192)]
    [InlineData(true, 16384)]
    public async Task Recording_MixesSystemAudioOnlyWhenAskedFor(bool include, int expected)
    {
        var devices = new FakeDevices();
        var capture = new DeviceAudioCapture(devices);

        await capture.StartAsync(new MicrophoneCaptureOptions { IncludeSystemAudio = include });
        if (include)
            devices.System.Emit(0.25f);
        devices.Microphone.Emit(0.25f);
        var result = await capture.StopAsync();

        Assert.Equal(include ? 1 : 0, devices.SystemOpened);
        Assert.Equal((short)expected, Sample(result, 100));
        Assert.Equal(TimeSpan.FromSeconds(0.1), result.Duration);
        Assert.True(devices.Microphone.Disposed);
    }

    [Theory]
    [InlineData(unchecked((int)0x80070005), AudioErrorKind.AccessDenied)]
    [InlineData(unchecked((int)0x80070490), AudioErrorKind.NoDevice)]
    [InlineData(unchecked((int)0x80004005), AudioErrorKind.Failed)]
    public async Task MicrophoneErrors_AreNamed(int hresult, AudioErrorKind kind)
    {
        var capture = new DeviceAudioCapture(new FakeDevices
        {
            MicrophoneError = new System.Runtime.InteropServices.COMException("x", hresult),
        });

        var error = await Assert.ThrowsAsync<AudioCaptureException>(() => capture.StartAsync());

        Assert.Equal(kind, error.Kind);
        Assert.False(capture.IsRecording);
    }

    [Fact]
    public async Task LoopbackFailure_KeepsTheMicrophone_AndReports()
    {
        var devices = new FakeDevices { SystemError = new InvalidOperationException("no render device") };
        var capture = new DeviceAudioCapture(devices);
        AudioCaptureException? reported = null;

        await capture.StartAsync(new MicrophoneCaptureOptions
        {
            IncludeSystemAudio = true,
            SystemAudioFailed = ex => reported = ex,
        });
        devices.Microphone.Emit(0.25f);

        Assert.NotNull(reported);
        Assert.Equal((short)8192, Sample(await capture.StopAsync(), 0));
    }

    [Fact]
    public async Task Unplug_EndsTheStreamWithDeviceLost_AndTalkKeepsWhatItHeard()
    {
        var devices = new FakeDevices();
        var capture = new DeviceAudioCapture(devices);
        await using var stream = capture.CaptureMicrophoneAsync(
            options: new MicrophoneCaptureOptions { MaxDuration = null }).GetAsyncEnumerator();
        var next = stream.MoveNextAsync();
        devices.Microphone.Emit(0.25f);
        Assert.True(await next);
        devices.Microphone.Unplug();
        var error = await Assert.ThrowsAsync<AudioCaptureException>(async () => await stream.MoveNextAsync());
        Assert.Equal(AudioErrorKind.DeviceLost, error.Kind);
        Assert.False(capture.IsRecording);

        var talk = new FakeDevices();
        var recorder = new DeviceAudioCapture(talk);
        await recorder.StartAsync();
        talk.Microphone.Emit(0.25f);
        talk.Microphone.Unplug();
        Assert.Equal(TimeSpan.FromSeconds(0.1), (await recorder.StopAsync()).Duration);
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
            await Task.Delay(10);
        Assert.True(condition());
    }

    [Theory]
    [InlineData(true)]  // loopback device dies
    [InlineData(false)] // default output changes while the new one is not ready
    public async Task LostLoopback_IsRetriedUntilItIsBack(bool unplug)
    {
        var devices = new FakeDevices();
        var capture = new DeviceAudioCapture(devices, loopbackRetry: TimeSpan.FromMilliseconds(10));
        var failed = 0;
        var restored = 0;
        await capture.StartAsync(new MicrophoneCaptureOptions
        {
            IncludeSystemAudio = true,
            SystemAudioFailed = _ => failed++,
            SystemAudioRestored = () => restored++,
        });
        var first = devices.System;

        devices.FailingSystemOpens = 2;
        if (unplug)
            first.Unplug();
        else
            devices.OutputChanged!();

        await Until(() => restored == 1);
        Assert.Equal(1, failed);
        Assert.NotSame(first, devices.System);
        Assert.True(first.Disposed);
        devices.System.Emit(0.25f);
        devices.Microphone.Emit(0.25f);
        Assert.Equal((short)16384, Sample(await capture.StopAsync(), 0));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("pinned-id", false)]
    public async Task DefaultMicrophoneChange_EndsOnlyUnpinnedSessions(string? device, bool ends)
    {
        var devices = new FakeDevices();
        var capture = new DeviceAudioCapture(devices);
        await capture.StartAsync(new MicrophoneCaptureOptions { Device = device });

        devices.MicrophoneChanged!();

        if (ends)
            await Until(() => !capture.IsRecording);
        else
        {
            await Task.Delay(100);
            Assert.True(capture.IsRecording);
        }
    }

    [Fact]
    public async Task Stream_RetainsNothing_AndKeepsAnExpiredTalkRecording()
    {
        var devices = new FakeDevices();
        var capture = new DeviceAudioCapture(devices);
        await capture.StartAsync(new MicrophoneCaptureOptions { MaxDuration = TimeSpan.FromMilliseconds(100) });
        devices.Microphone.Emit(0.25f);
        await Until(() => !capture.IsRecording);
        var talkBytes = capture.RetainedBytes;

        var streaming = new FakeDevices();
        await using var rolling = new DeviceAudioCapture(streaming);
        await using var stream = rolling.CaptureMicrophoneAsync(
            options: new MicrophoneCaptureOptions { MaxDuration = null }).GetAsyncEnumerator();
        var next = stream.MoveNextAsync();
        streaming.Microphone.Emit(0.25f);
        Assert.True(await next);
        Assert.Equal(0, rolling.RetainedBytes);

        await using var displaced = capture.CaptureMicrophoneAsync().GetAsyncEnumerator();
        var pending = displaced.MoveNextAsync();
        Assert.Equal(talkBytes, capture.RetainedBytes);
        Assert.Equal(TimeSpan.FromSeconds(0.1), (await capture.StopAsync()).Duration);
        await capture.DisposeAsync();
        Assert.False(await pending);
    }

    [Fact]
    public void ExternalStreamSink_RetainsNothing_AndIsBounded()
    {
        var sink = new ExternalMicrophoneCapture.PcmSink(stream: true);
        for (var i = 0; i < ExternalMicrophoneCapture.PcmSink.Capacity + 10; i++)
            sink.Add(new byte[4]);

        Assert.Equal(0, sink.RetainedBytes);
        Assert.Equal(ExternalMicrophoneCapture.PcmSink.Capacity, sink.Chunks!.Reader.Count);

        var talk = new ExternalMicrophoneCapture.PcmSink(stream: false);
        talk.Add(new byte[4]);
        Assert.Equal(4, talk.Retained().Length);
    }

    private sealed class FakePlayer(Exception? fail = null) : IWavePlayer
    {
        public bool Played { get; private set; }
        public bool Disposed { get; private set; }
        public float Volume { get; set; }
        public PlaybackState PlaybackState => PlaybackState.Stopped;
        public WaveFormat OutputWaveFormat { get; private set; } = new();
        public event EventHandler<StoppedEventArgs>? PlaybackStopped;

        public void Init(IWaveProvider waveProvider)
        {
            if (fail is not null)
                throw fail;
            OutputWaveFormat = waveProvider.WaveFormat;
        }

        public void Play() => Played = true;
        public void Stop() => PlaybackStopped?.Invoke(this, new StoppedEventArgs());
        public void Pause() { }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task Playback_PlaysFromRam_AndStopsOnShutdown()
    {
        var player = new FakePlayer();
        var playback = new WasapiAudioPlayback(createPlayer: () => player);

        Assert.True(await playback.PlayAsync(WavWriter.BuildWav(new byte[3200], 24000, 1)));
        Assert.True(player.Played);
        Assert.Equal(24000, player.OutputWaveFormat.SampleRate);

        await playback.StopAllAsync();
        Assert.True(player.Disposed);
        Assert.Equal(0, playback.ActiveCount);
    }

    [Fact]
    public async Task Playback_WithoutOutputDevice_ReportsFalse()
    {
        var player = new FakePlayer(new System.Runtime.InteropServices.COMException("none", unchecked((int)0x80070490)));
        var playback = new WasapiAudioPlayback(createPlayer: () => player);

        Assert.False(await playback.PlayAsync(WavWriter.BuildWav(new byte[32], 24000, 1)));
        Assert.True(player.Disposed);
    }

    [Fact]
    public async Task Playback_UnexpectedExceptionType_DoesNotLeakPlayerOrWedgeIdleWait()
    {
        // n6 (review follow-up): an exception type OUTSIDE the graceful catch
        // filter (here: NotSupportedException from Play — the window AFTER the
        // TCS was registered) must not leak a tracked player: a stale entry with
        // an incomplete TCS would wedge WaitUntilIdleAsync forever (the
        // streaming player sequencer waits on it with an infinite sentinel).
        // The exception itself still propagates (honest failure, not a silent
        // "no output").
        var playback = new WasapiAudioPlayback(createPlayer: () => new PlayExplodingPlayer());

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            playback.PlayAsync(WavWriter.BuildWav(new byte[3200], 24000, 1)));

        Assert.Equal(0, playback.ActiveCount); // no leaked entry
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await playback.WaitUntilIdleAsync(cts.Token); // returns — does not hang
    }

    /// <summary>Init succeeds, Play throws a type outside the graceful catch
    /// filter — the n6 regression fixture.</summary>
    private sealed class PlayExplodingPlayer : IWavePlayer
    {
        public bool Disposed { get; private set; }
        public float Volume { get; set; }
        public PlaybackState PlaybackState => PlaybackState.Stopped;
        public WaveFormat OutputWaveFormat { get; private set; } = new();
        public event EventHandler<StoppedEventArgs>? PlaybackStopped;

        public void Init(IWaveProvider waveProvider) => OutputWaveFormat = waveProvider.WaveFormat;
        public void Play() => throw new NotSupportedException("unexpected device error");
        public void Stop() => PlaybackStopped?.Invoke(this, new StoppedEventArgs());
        public void Pause() { }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void Factory_WindowsDefaultsToWasapi_FakeStaysSelectable()
    {
        static object Create(string? provider) => AudioProviderFactory.Create(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["audio:provider"] = provider }).Build()).Capture;

        Assert.IsType<FakeAudioCaptureProvider>(Create("fake"));
        // 2026-12-25 live-report fix: the non-Windows default was silently `fake`
        // (synthetic tone → "audible audio → empty transcript"); it is the REAL capture
        // path now. Fake stays selectable for tests/QA, which set it explicitly.
        Assert.IsType(OperatingSystem.IsWindows() ? typeof(DeviceAudioCapture) : typeof(ExternalMicrophoneCapture), Create(null));
    }
}
