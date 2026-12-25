using Eva.Backend.Abstractions;
using Eva.Backend.Services.Audio;
using Microsoft.Extensions.Configuration;

namespace Eva.Tests;

/// <summary>
/// AudioProviderFactory selection contract (2026-12-25 live-report fix: the silent
/// fake-default on Linux made Talk transcribe a synthetic 2.0 s 440 Hz tone instead of
/// the real microphone — audible speech → "0 chars". The real capture path is now the
/// default on every platform; <c>fake</c> stays an explicit opt-in for tests/QA, §13:
/// EvaApiFactory registers it directly and qa/run.sh exports Audio__Provider=fake).
/// </summary>
public sealed class AudioProviderFactoryTests
{
    private static (IAudioCaptureProvider Capture, IMicrophoneCapture Recorder) Create(
        params (string Key, string? Value)[] pairs)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(pairs.ToDictionary(p => p.Key, p => p.Value))
            .Build();
        return AudioProviderFactory.Create(config);
    }

    [Fact]
    public void Default_Selection_Is_RealCapture_Never_Fake()
    {
        var (_, recorder) = Create(); // no audio:provider — the production default
        Assert.IsType(
            OperatingSystem.IsWindows() ? typeof(DeviceAudioCapture) : typeof(ExternalMicrophoneCapture),
            recorder);
    }

    [Fact]
    public void Explicit_External_Selects_External_And_Shares_One_Instance()
    {
        var (capture, recorder) = Create(("audio:provider", "external"));
        Assert.IsType<ExternalMicrophoneCapture>(capture);
        Assert.IsType<ExternalMicrophoneCapture>(recorder);
        Assert.Same(capture, recorder); // one OS capture stream backs both interfaces
    }

    [Fact]
    public void Explicit_Fake_Stays_Selectable_And_Shares_One_Instance()
    {
        var (capture, recorder) = Create(("audio:provider", "fake"));
        Assert.IsType<FakeAudioCaptureProvider>(capture);
        Assert.IsType<FakeAudioCaptureProvider>(recorder);
        Assert.Same(capture, recorder);
    }

    [Fact]
    public void UnknownProviderName_Throws_HonestMessage_NeverFallsBackToFake()
    {
        // MINOR-3 (CR f3bf529): an unrecognized name (the typo class) must THROW —
        // the silent fake fallback IS the 2026-12-25 root-cause defect class.
        var ex = Assert.Throws<InvalidOperationException>(
            () => Create(("audio:provider", "extenal")));
        Assert.Contains("extenal", ex.Message, StringComparison.Ordinal); // names the bad value
        Assert.Contains("fake", ex.Message, StringComparison.Ordinal); // names the valid set
        Assert.Contains("external", ex.Message, StringComparison.Ordinal);
        Assert.Contains("wasapi", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Wasapi_IsWindowsOnly_ElsewhereItThrows_NeverSynthetic()
    {
        // MINOR-3: `wasapi` on a non-Windows host used to fall through to fake silently.
        if (OperatingSystem.IsWindows())
        {
            // Valid there — the selection contract is covered by the default test.
            var (capture, _) = Create(("audio:provider", "wasapi"));
            Assert.IsType<DeviceAudioCapture>(capture);
            return;
        }

        var ex = Assert.Throws<InvalidOperationException>(
            () => Create(("audio:provider", "wasapi")));
        Assert.Contains("Windows-only", ex.Message, StringComparison.Ordinal);
    }
}
