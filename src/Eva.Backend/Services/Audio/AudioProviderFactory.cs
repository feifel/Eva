using Eva.Backend.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Audio;

/// <summary>
/// Selects the microphone capture implementation from the <c>audio</c> config section:
/// <c>audio:provider</c> = <c>fake</c> (default — synthetic WAV, no mic needed, §13
/// MockProvider discipline for tests/E2E) or <c>external</c> (the real Linux path:
/// pw-record/arecord subprocess, §6.2). <c>audio:device</c> optionally pins the
/// PipeWire node / ALSA device.
/// </summary>
public static class AudioProviderFactory
{
    public const string FakeProviderName = "fake";
    public const string ExternalProviderName = "external";

    public static (IAudioCaptureProvider Capture, IMicrophoneCapture Recorder) Create(
        IConfiguration configuration,
        ILogger? logger = null)
    {
        var log = logger ?? NullLogger.Instance;
        var providerName = configuration["audio:provider"] ?? FakeProviderName;
        var device = configuration["audio:device"];

        if (providerName.Equals(ExternalProviderName, StringComparison.OrdinalIgnoreCase))
        {
            var external = new ExternalMicrophoneCapture(log, device);
            log.LogInformation("Audio capture: external (pw-record/arecord{Device})",
                string.IsNullOrEmpty(device) ? "" : $", device {device}");
            return (external, external);
        }

        log.LogInformation("Audio capture: fake (synthetic WAV — no microphone required, §13)");
        var fake = new FakeAudioCaptureProvider();
        return (fake, fake);
    }
}
