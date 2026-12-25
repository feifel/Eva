using Eva.Backend.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Audio;

/// <summary>
/// Selects the capture implementation from <c>audio:provider</c>: <c>wasapi</c> (Windows
/// default), <c>external</c> (Linux pw-record/arecord — the default there too) or <c>fake</c>
/// (synthetic — tests and QA always set it EXPLICITLY, §13: EvaApiFactory registers the
/// fake directly for xUnit, qa/run.sh exports <c>Audio__Provider=fake</c> so the harness
/// never opens the real mic). <c>audio:device</c> pins a device.
/// Nothing is opened until the user starts Talk or Audio→TODO.
/// </summary>
/// <remarks>
/// <b>Default decision (2026-12-25 live-report root cause):</b> the Linux default was
/// silently <c>fake</c> until now — a real user pressing Talk got a synthetic 2.0 s 440 Hz
/// tone instead of their microphone (passes the −50 dBFS silence gate, contains no speech,
/// STT honestly returns 0 chars: the "audible audio → empty transcript" report). The real
/// capture path is now the default on every platform; machines without pw-record/arecord
/// get an honest <see cref="InvalidOperationException"/> from
/// <c>ExternalMicrophoneCapture.BuildCaptureCommand</c> instead of silently wrong audio.
///
/// <b>Unknown names THROW (MINOR-3, CR f3bf529):</b> an unrecognized <c>audio:provider</c>
/// (a typo, or <c>wasapi</c> on a non-Windows host) must never fall back to the synthetic
/// provider — that silent fallback IS the root-cause defect class. The throw names the bad
/// value and the valid set, so a config mistake fails loudly at startup instead of producing
/// "audible audio → empty transcript". <c>fake</c> is reachable ONLY via its own literal.
/// </remarks>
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
            ?? (OperatingSystem.IsWindows() ? WasapiProviderName : ExternalProviderName);
        var device = configuration["audio:device"];

        var isWasapi = providerName.Equals(WasapiProviderName, StringComparison.OrdinalIgnoreCase);
        var isExternal = providerName.Equals(ExternalProviderName, StringComparison.OrdinalIgnoreCase);
        var isFake = providerName.Equals(FakeProviderName, StringComparison.OrdinalIgnoreCase);

        if (!isWasapi && !isExternal && !isFake)
            throw new InvalidOperationException(
                $"Unknown audio:provider '{providerName}' — valid values: " +
                $"'{WasapiProviderName}' (Windows), '{ExternalProviderName}' " +
                "(pw-record/arecord), or " +
                $"'{FakeProviderName}' (synthetic — an explicit test/QA opt-in only, §13). " +
                "Refusing to guess: an unknown name must never fall back to synthetic audio " +
                "(the 2026-12-25 empty-transcript root-cause class).");

        if (isWasapi)
        {
            if (!OperatingSystem.IsWindows())
                throw new InvalidOperationException(
                    $"audio:provider '{providerName}' is Windows-only — on this OS use " +
                    $"'{ExternalProviderName}' (pw-record/arecord) or '{FakeProviderName}' " +
                    "(explicit test/QA opt-in). Falling back to synthetic audio is never allowed.");
            var wasapi = new DeviceAudioCapture(new WasapiDeviceFactory(), log, device);
            log.LogInformation("Audio capture: WASAPI (opened only on Talk / Audio→TODO)");
            return (wasapi, wasapi);
        }

        if (isExternal)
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
