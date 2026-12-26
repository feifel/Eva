using Eva.Backend.Services.Models;
using Microsoft.Extensions.Configuration;

namespace Eva.Backend.Services.Vision;

/// <summary>
/// Vision configuration — the small <c>vision</c> section of config.json (§6.9).
/// MockProvider discipline (§13): <c>vision:useLocalVisionOnly</c> defaults to FALSE,
/// so the app runs with zero models — the local vision pipeline only engages when it
/// is configured AND a local model server is available (the server itself spawns lazily
/// on first use, §6.6). When true, EVERY chat image is answered by the local VLM
/// (the configured LLM provider never sees it) and the background classification
/// paths (worklog stage 1, idle capture) may run. All keys are optional:
/// <list type="bullet">
///   <item><c>vision:useLocalVisionOnly</c> — engage the local vision pipeline and
///     route every chat image to it (default false → <c>MockVisionProvider</c>,
///     chat images ride to the configured LLM provider instead, nothing spawns).
///     Renamed 2026-12-26 from <c>vision:enabled</c>; the legacy key is still
///     honoured as a fallback so old configs keep their meaning (§16).</item>
///   <item><c>vision:backgroundEnabled</c> — enable the local vision model (VisionPsy2)
///     ONLY for background classification (worklog stage 1, idle capture) while chat
///     images keep flowing to the configured LLM provider (e.g. Gemma 4 E4B-it via
///     <c>llm:provider=local-model</c>). Default false; <c>useLocalVisionOnly=true</c>
///     implies it.</item>
///   <item><c>vision:modelId</c> — which ModelManager entry backs vision (§6.6);
///     default <see cref="ModelCatalog.VisionPsy2_850MId"/>.</item>
///   <item><c>vision:maxLongEdge</c> — long edge (px) the vision pipeline downscales
///     to before encoding. Default 0 = <b>native</b>: screenshots are NEVER downscaled
///     on the vision path (user directive 2026-12-26 — a 1024-px screenshot is no
///     longer readable; legibility outranks the old §8 token budget). Any positive
///     value re-enables downscaling, clamped to [<see cref="MinMaxLongEdge"/>,
///     <see cref="MaxMaxLongEdge"/>]. The idle-capture PNG's own ≤1024 storage cap
///     (<c>WorklogIdleCaptureService</c>) and the bullseye ring (interface default)
///     are separate storage decisions and unaffected here.</item>
///   <item><c>vision:timeoutSeconds</c> — per-request HTTP timeout; the VLM inference
///     itself is CPU-bound (spike: p95 ~3–4 s CPU-only at 1024 px; native resolution
///     costs more), so the default is generous but bounded (§8).</item>
///   <item><c>vision:minConfidence</c> — review threshold carried for the Phase-4
///     worklog stage-1 pipeline (low-confidence entries get flagged for review, §6.1);
///     no Phase-3 consumer yet.</item>
/// </list>
/// </summary>
public sealed record VisionOptions
{
    /// <summary>0 = native (never downscale); positive values clamp into the sanity bounds.</summary>
    public const int DefaultMaxLongEdge = 0;
    public const double DefaultTimeoutSeconds = 120;

    /// <summary>Sanity bounds for a POSITIVE <see cref="MaxLongEdge"/> (pixels); 0 stays native.</summary>
    public const int MinMaxLongEdge = 64;
    public const int MaxMaxLongEdge = 8192;

    public bool UseLocalVisionOnly { get; init; }
    public bool BackgroundEnabled { get; init; }
    public string ModelId { get; init; } = ModelCatalog.VisionPsy2_850MId;
    public int MaxLongEdge { get; init; } = DefaultMaxLongEdge;
    public double TimeoutSeconds { get; init; } = DefaultTimeoutSeconds;
    public double MinConfidence { get; init; }

    /// <summary>Test seam: injected HTTP layer (hermetic tests, no live server).</summary>
    public HttpMessageHandler? HttpHandler { get; init; }

    public static VisionOptions Bind(IConfiguration configuration)
    {
        var options = new VisionOptions();
        var section = configuration.GetSection("vision");

        // 2026-12-26 rename: `vision:enabled` → `vision:useLocalVisionOnly`. The legacy
        // key keeps working as a fallback so an old config.json never silently loses
        // its setting (§16). The new key wins when both are present.
        if (bool.TryParse(section["useLocalVisionOnly"], out var useLocalVisionOnly))
            options = options with { UseLocalVisionOnly = useLocalVisionOnly };
        else if (bool.TryParse(section["enabled"], out var legacyEnabled))
            options = options with { UseLocalVisionOnly = legacyEnabled };

        if (bool.TryParse(section["backgroundEnabled"], out var backgroundEnabled))
            options = options with { BackgroundEnabled = backgroundEnabled };

        var modelId = section["modelId"];
        if (!string.IsNullOrWhiteSpace(modelId))
            options = options with { ModelId = modelId.Trim() };

        if (int.TryParse(section["maxLongEdge"], out var maxLongEdge))
        {
            // 0 = native (the default, user directive 2026-12-26: screenshots must stay
            // readable); positive values are clamped into the sanity bounds, negatives
            // fall back to native rather than crashing the pipeline.
            options = options with
            {
                MaxLongEdge = maxLongEdge <= 0 ? 0 : Math.Clamp(maxLongEdge, MinMaxLongEdge, MaxMaxLongEdge),
            };
        }

        if (double.TryParse(section["timeoutSeconds"],
                System.Globalization.CultureInfo.InvariantCulture, out var timeoutSeconds) &&
            timeoutSeconds > 0)
            options = options with { TimeoutSeconds = timeoutSeconds };

        if (double.TryParse(section["minConfidence"],
                System.Globalization.CultureInfo.InvariantCulture, out var minConfidence) &&
            minConfidence is >= 0 and <= 1)
            options = options with { MinConfidence = minConfidence };

        return options;
    }
}
