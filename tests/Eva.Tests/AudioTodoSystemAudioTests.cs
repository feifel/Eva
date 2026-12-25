using System.Runtime.CompilerServices;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Audio;
using Eva.Backend.Services.Voice;

namespace Eva.Tests;

/// <summary>§5.4 system-audio state across capture restarts — scripted provider, no audio.</summary>
public sealed class AudioTodoSystemAudioTests : IDisposable
{
    private readonly VoiceTodoTestRig _rig = new();
    private readonly string _optIn = Path.Combine(Path.GetTempPath(), $"eva-optin-{Guid.NewGuid():N}");

    public void Dispose()
    {
        File.Delete(_optIn);
        _rig.Dispose();
    }

    private AudioTodoService Service(ScriptedCapture capture) => new(
        capture, new FakeAudioCaptureProvider(), new VoiceSidecarClient(StubVoiceSidecarHost.FixedUrl, _rig.SidecarStub),
        new VoiceSidecarOptions { PythonPath = "python", AppPath = "app.py" }, new VoiceSttOptions(),
        new VoiceTodoOptions(),
        _rig.Transcripts, _rig.State, _rig.Hub, optIn: new SystemAudioOptIn(_optIn));

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 1000 && !condition(); i++)
            await Task.Delay(10);
        Assert.True(condition());
    }

    [Fact]
    public async Task OptIn_DefaultsOff_AndSurvivesARestart()
    {
        var first = Service(new ScriptedCapture());
        Assert.False(first.Snapshot().IncludeSystemAudio);
        await first.SetIncludeSystemAudioAsync(true);

        Assert.True(Service(new ScriptedCapture()).Snapshot().IncludeSystemAudio);
        await first.SetIncludeSystemAudioAsync(false);
        Assert.False(Service(new ScriptedCapture()).Snapshot().IncludeSystemAudio);
    }

    [Fact]
    public async Task ChangingTheOption_RestartsCapture_AndOffStaysOff()
    {
        var capture = new ScriptedCapture();
        var service = Service(capture);
        await service.SetEnabledAsync(true);
        await Until(() => capture.Sessions.Count == 1);

        await service.SetIncludeSystemAudioAsync(true);
        await Until(() => capture.Sessions.Count == 2);
        Assert.Equal([false, true], capture.Sessions.Select(o => o.IncludeSystemAudio));

        var change = service.SetIncludeSystemAudioAsync(false);
        var off = service.SetEnabledAsync(false);
        await Task.WhenAll(change, off);
        Assert.False(service.Enabled);
        Assert.False(service.Capturing);
        Assert.False(_rig.State.AudioRecording);
    }

    [Fact]
    public async Task SystemAudioFailure_IsClearedWhenTheRestartedSessionOpensIt()
    {
        var capture = new ScriptedCapture { FailFirstSession = true };
        var service = Service(capture);
        await service.SetIncludeSystemAudioAsync(true);

        await service.SetEnabledAsync(true);
        await Until(() => capture.Sessions.Count == 2);

        await Until(() => service.Snapshot() is { SystemAudioError: null, CaptureError: null, Capturing: true });
        Assert.True(capture.ReportedFailure);
        await service.SetEnabledAsync(false);
    }

    [Fact]
    public async Task UnexpectedCaptureErrors_TurnTheIndicatorOff()
    {
        var service = Service(new ScriptedCapture { Throw = true });
        await service.SetEnabledAsync(true);

        await Until(() => service.Snapshot() is { CaptureError: "failed", Capturing: false });
        await service.SetEnabledAsync(false);
    }

    private sealed class ScriptedCapture : IAudioCaptureProvider
    {
        private readonly List<MicrophoneCaptureOptions> _sessions = [];

        public bool SupportsSystemAudio => true;
        public bool FailFirstSession { get; init; }
        public bool Throw { get; init; }
        public bool ReportedFailure { get; private set; }

        public IReadOnlyList<MicrophoneCaptureOptions> Sessions
        {
            get { lock (_sessions) return [.. _sessions]; }
        }

        public async IAsyncEnumerable<AudioChunk> CaptureMicrophoneAsync(
            [EnumeratorCancellation] CancellationToken ct = default, MicrophoneCaptureOptions? options = null)
        {
            int number;
            lock (_sessions)
            {
                _sessions.Add(options!);
                number = _sessions.Count;
            }

            if (Throw)
                throw new IOException("boom");
            if (FailFirstSession && number == 1)
            {
                ReportedFailure = true;
                options!.SystemAudioFailed!(new AudioCaptureException(AudioErrorKind.NoDevice, "none"));
                throw new AudioCaptureException(AudioErrorKind.DeviceLost, "gone");
            }

            yield return new AudioChunk(new byte[320], "audio/x-pcm");
            await Task.Delay(Timeout.Infinite, ct);
        }
    }
}
