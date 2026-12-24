using Microsoft.Extensions.Configuration;

namespace Eva.Backend.Services.Voice;

/// <summary>
/// STT device configuration (§6.5 GPU seam, CR 2026-12-25) — bound from the
/// <c>voice:stt</c> config section (user config.json &gt; appsettings.json
/// defaults, §6.9). <see cref="VoiceSidecarHost"/> forwards the values to the
/// Python sidecar through the <c>EVA_STT_DEVICE</c> / <c>EVA_STT_COMPUTE_TYPE</c>
/// child-process environment; the sidecar resolves <c>auto</c> (probe: a GPU
/// with usable free VRAM → cuda, else cpu) at model-load time.
///
/// Linux dev box: the GPU belongs to the user-managed Strata server (§8), so
/// <c>auto</c> resolves to cpu there — the sidecar's free-VRAM floor keeps it
/// that way. Real cuda runs are verified on the Windows work machine (§14.1).
/// </summary>
public sealed record VoiceSttOptions
{
    private static readonly HashSet<string> KnownDevices =
        new(StringComparer.OrdinalIgnoreCase) { "auto", "cuda", "cpu" };

    /// <summary>Requested STT device: <c>auto</c> (default) | <c>cuda</c> | <c>cpu</c>.</summary>
    public string Device { get; init; } = "auto";

    /// <summary>
    /// Explicit ctranslate2 compute type (<c>int8</c>, <c>float16</c>, …);
    /// <c>null</c> → the sidecar's per-device default (cpu → int8, cuda →
    /// float16, §6.5).
    /// </summary>
    public string? ComputeType { get; init; }

    /// <summary>
    /// Binds <c>voice:stt</c>. Fail-fast on an unknown device — a typo'd device
    /// must not surface as a sidecar spawn error minutes later on first use.
    /// The compute type is passed through as-is (validated by the sidecar
    /// against ctranslate2's supported set).
    /// </summary>
    public static VoiceSttOptions Bind(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection("voice:stt");

        var device = (section["device"] ?? string.Empty).Trim();
        if (device.Length == 0)
            device = "auto";
        else if (!KnownDevices.Contains(device))
            throw new InvalidOperationException(
                $"invalid voice:stt:device '{device}'; supported: auto, cuda, cpu");

        var computeType = (section["computeType"] ?? string.Empty).Trim();
        return new VoiceSttOptions
        {
            Device = device.ToLowerInvariant(),
            ComputeType = computeType.Length == 0 ? null : computeType,
        };
    }
}
