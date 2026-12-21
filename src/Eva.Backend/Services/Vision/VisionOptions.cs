using Eva.Backend.Services.Models;
using Microsoft.Extensions.Configuration;

namespace Eva.Backend.Services.Vision;

/// <summary>
/// Vision configuration — the small <c>vision</c> section of config.json (§6.9).
/// MockProvider discipline (§13): <c>vision:enabled</c> defaults to FALSE, so the app
/// runs with zero models — the vision pipeline only engages when it is configured AND
/// a local model server is available (the server itself spawns lazily on first use,
/// §6.6). All keys are optional; the defaults below are the Phase-3 product behaviour:
/// <list type="bullet">
///   <item><c>vision:enabled</c> — engage the local vision pipeline (default false →
///     <c>MockVisionProvider</c>, nothing ever spawns).</item>
///   <item><c>vision:modelId</c> — which ModelManager entry backs vision (§6.6);
///     default <see cref="ModelCatalog.VisionPsy2_850MId"/>.</item>
///   <item><c>vision:maxLongEdge</c> — screenshots are downscaled to this long edge
///     before encoding (§5.2/§8: downscale &lt; 100 ms budget); default 1024.</item>
///   <item><c>vision:timeoutSeconds</c> — per-request HTTP timeout; the VLM inference
///     itself is CPU-bound (spike: p95 ~3–4 s CPU-only), so the default is generous
///     but bounded (§8).</item>
///   <item><c>vision:minConfidence</c> — review threshold carried for the Phase-4
///     worklog stage-1 pipeline (low-confidence entries get flagged for review, §6.1);
///     no Phase-3 consumer yet.</item>
/// </list>
/// </summary>
public sealed record VisionOptions
{
    public const int DefaultMaxLongEdge = 1024;
    public const double DefaultTimeoutSeconds = 120;

    /// <summary>Lower/upper sanity bounds for <see cref="MaxLongEdge"/> (pixels).</summary>
    public const int MinMaxLongEdge = 64;
    public const int MaxMaxLongEdge = 8192;

    public bool Enabled { get; init; }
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

        if (bool.TryParse(section["enabled"], out var enabled))
            options = options with { Enabled = enabled };

        var modelId = section["modelId"];
        if (!string.IsNullOrWhiteSpace(modelId))
            options = options with { ModelId = modelId.Trim() };

        if (int.TryParse(section["maxLongEdge"], out var maxLongEdge))
            options = options with { MaxLongEdge = Math.Clamp(maxLongEdge, MinMaxLongEdge, MaxMaxLongEdge) };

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
