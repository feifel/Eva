using Eva.Backend.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Audio;

/// <summary>
/// Selects the capture implementation from <c>audio:provider</c>: <c>wasapi</c> (Windows
/// default), <c>external</c> (Linux pw-record/arecord) or <c>fake</c> (synthetic, default
/// elsewhere; tests and QA always set it, §13). <c>audio:device</c> pins a device.
/// Nothing is opened until the user starts Talk or Audio→TODO.
/// </summary>
public static class AudioProviderFactory
{
    public const string FakeProviderName = "fake";
    public const string ExternalProviderName = "external";
    public const string WasapiProviderName = "wasapi";

    public static (IAudioCaptureProvider Capture, IMicrophoneCapture Recorder) Create(
        IConfiguration configuration,
        ILogger? logger = null)
    {
        var log = logger ?? NullLogger.Instance;
        var providerName = configuration["audio:provider"]
            ?? (OperatingSystem.IsWindows() ? WasapiProviderName : FakeProviderName);
        var device = configuration["audio:device"];

        if (providerName.Equals(WasapiProviderName, StringComparison.OrdinalIgnoreCase)
            && OperatingSystem.IsWindows())
        {
            var wasapi = new DeviceAudioCapture(new WasapiDeviceFactory(), log, device);
            log.LogInformation("Audio capture: WASAPI (opened only on Talk / Audio→TODO)");
            return (wasapi, wasapi);
        }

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
