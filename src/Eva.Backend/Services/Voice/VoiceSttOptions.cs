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

    private static readonly HashSet<string> KnownEngines =
        new(StringComparer.OrdinalIgnoreCase) { "tinyasr", "nemotron", "whisper" };

    /// <summary>Requested STT device: <c>auto</c> (default) | <c>cuda</c> | <c>cpu</c>.</summary>
    public string Device { get; init; } = "auto";

    /// <summary>
    /// STT engine: <c>tinyasr</c> (DEFAULT since 2026-12-31 — CPU-only, ~46 MB RAM,
    /// live streaming, ONE concrete language per recognition) | <c>nemotron</c>
    /// (Nemotron 3.5 ASR 0.6B ONNX, built-in language detection) | <c>whisper</c>
    /// (faster-whisper large-v3-turbo). nemotron/whisper stay selectable fallbacks
    /// (batch only — no live text). Forwarded to the sidecar as <c>EVA_STT_ENGINE</c>.
    /// </summary>
    public string Engine { get; init; } = "tinyasr";

    /// <summary>
    /// Live streaming STT while recording (2026-12-31, <c>voice:stt:streaming</c>,
    /// default on): audio blocks are relayed to the sidecar WebSocket during the
    /// recording and partial/commit text is exposed live. Off, or an engine without
    /// streaming → the batch path (record → stop → one upload) as before.
    /// </summary>
    public bool Streaming { get; init; } = true;

    /// <summary>Optional model-cache directory for tinyasr (<c>voice:stt:cacheDir</c> →
    /// <c>EVA_STT_CACHE_DIR</c>); <c>null</c> = the library default (platformdirs).</summary>
    public string? CacheDir { get; init; }

    /// <summary>Forbid model downloads (<c>voice:stt:offline</c> → <c>EVA_STT_OFFLINE</c>).</summary>
    public bool Offline { get; init; }

    /// <summary>
    /// Explicit ctranslate2 compute type (<c>int8</c>, <c>float16</c>, …);
    /// <c>null</c> → the sidecar's per-device default (cpu → int8, cuda →
    /// float16, §6.5).
    /// </summary>
    public string? ComputeType { get; init; }

    /// <summary>
    /// LEGACY (2026-12-31): superseded by the shared <see cref="VoiceLanguageSetting"/>
    /// (<c>voice:language</c>) — only consulted when no shared setting is wired in
    /// (unit-test constructions). STT default language (§10, Wave 1 addendum): <c>auto</c>
    /// (default — the engine detects EN vs DE and the sidecar response reports
    /// the DETECTED code; validated against
    /// <see cref="VoiceService.SupportedSttLanguages"/>) | <c>en</c> |
    /// <c>de</c>. Used whenever a request does not carry an explicit language
    /// (Talk without a per-recording pick, uploads, attachment transcription,
    /// Audio→TODO). TTS is NOT affected — it always speaks a concrete language
    /// (<see cref="VoiceSidecarOptions.DefaultLanguage"/>).
    /// </summary>
    public string DefaultLanguage { get; init; } = "auto";

    /// <summary>
    /// Binds <c>voice:stt</c>. Fail-fast on an unknown device, engine or
    /// language — a typo'd value must not surface as a sidecar spawn error
    /// minutes later on first use. The compute type is passed through as-is
    /// (validated by the sidecar against ctranslate2's supported set).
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

        var engine = (section["engine"] ?? string.Empty).Trim();
        if (engine.Length == 0)
            engine = "tinyasr";
        else if (!KnownEngines.Contains(engine))
            throw new InvalidOperationException(
                $"invalid voice:stt:engine '{engine}'; supported: tinyasr, nemotron, whisper");

        // Wave 1 addendum (2026-12-25): the STT default language — validated
        // against the sidecar contract's supported list (en/de/auto).
        var defaultLanguage = (section["defaultLanguage"] ?? string.Empty).Trim();
        if (defaultLanguage.Length == 0)
            defaultLanguage = "auto";
        else if (!VoiceService.SupportedSttLanguages.Contains(defaultLanguage,
                     StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"invalid voice:stt:defaultLanguage '{defaultLanguage}'; " +
                $"supported: {string.Join(", ", VoiceService.SupportedSttLanguages)}");

        var computeType = (section["computeType"] ?? string.Empty).Trim();
        return new VoiceSttOptions
        {
            Device = device.ToLowerInvariant(),
            Engine = engine.ToLowerInvariant(),
            DefaultLanguage = defaultLanguage.ToLowerInvariant(),
            ComputeType = computeType.Length == 0 ? null : computeType,
            Streaming = section.GetValue<bool?>("streaming") ?? true,
            CacheDir = string.IsNullOrWhiteSpace(section["cacheDir"]) ? null : section["cacheDir"]!.Trim(),
            Offline = section.GetValue<bool?>("offline") ?? false,
        };
    }
}
