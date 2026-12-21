using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Models;

/// <summary>
/// The set of known models (§6.6): built-in defaults plus any user manifests found in
/// the configured <c>models:manifestDir</c>. Hashes/sizes of the built-in VisionPsy2
/// manifest were computed from the Phase-0 spike seed files (llama.cpp b13558, Dec 2026);
/// the HuggingFace URLs are the official ones from SPECS.md Appendix A.
/// </summary>
public sealed class ModelCatalog
{
    /// <summary>VisionPsy2-850M — the resident VLM of §6.6 (Q4_K_M-imat + mmproj-q8).</summary>
    public const string VisionPsy2_850MId = "visionpsy2-850m";

    public static ModelManifest VisionPsy2_850M { get; } = new()
    {
        ModelId = VisionPsy2_850MId,
        DisplayName = "VisionPsy2-850M (Q4_K_M-imat + mmproj-q8)",
        Files =
        [
            new ModelFileEntry
            {
                FileName = "VisionPsy2-850M-q4_k_m-imat.gguf",
                Url = "https://huggingface.co/qvac/VisionPsy2-850M-GGUF/resolve/main/VisionPsy2-850M-q4_k_m-imat.gguf",
                Sha256 = "099b4eb34a15721bcc30f0213b8e46de86b2a7a4408b9d3c27cb1770233b4c46",
                SizeBytes = 463_741_120,
            },
            new ModelFileEntry
            {
                FileName = "mmproj-VisionPsy2-850M-q8.gguf",
                Url = "https://huggingface.co/qvac/VisionPsy2-850M-GGUF/resolve/main/mmproj-VisionPsy2-850M-q8.gguf",
                Sha256 = "fb80f1cd24bc14b359cc19e5507bcd27b002b52bf82efe9e2810fed435cbc5d8",
                SizeBytes = 113_564_288,
            },
        ],
    };

    private readonly Dictionary<string, ModelManifest> _byId = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger _log;

    public ModelCatalog(string? manifestDir = null, ILogger? logger = null)
    {
        _log = logger ?? NullLogger.Instance;
        Add(VisionPsy2_850M);

        if (string.IsNullOrWhiteSpace(manifestDir) || !Directory.Exists(manifestDir))
            return;

        foreach (var path in Directory.EnumerateFiles(manifestDir, "*.json", SearchOption.TopDirectoryOnly)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            try
            {
                var manifest = ModelManifest.LoadFileAsync(path).GetAwaiter().GetResult();
                Add(manifest);
                _log.LogInformation("Loaded model manifest '{ModelId}' from {Path}", manifest.ModelId, path);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Skipping invalid model manifest '{Path}'", path);
            }
        }
    }

    public IReadOnlyList<string> ModelIds => _byId.Keys.OrderBy(id => id, StringComparer.Ordinal).ToList();

    /// <summary>Finds a manifest by model id (case-insensitive).</summary>
    public ModelManifest Find(string modelId) =>
        _byId.TryGetValue(modelId, out var manifest)
            ? manifest
            : throw new ModelNotFoundException(modelId, ModelIds);

    private void Add(ModelManifest manifest)
    {
        if (!_byId.TryAdd(manifest.ModelId, manifest))
            _log.LogWarning("Duplicate model id '{ModelId}' — keeping the first registration", manifest.ModelId);
    }
}

/// <summary>Raised for an unknown model id.</summary>
public sealed class ModelNotFoundException(string modelId, IReadOnlyList<string> known)
    : Exception($"Unknown model '{modelId}' — known models: {string.Join(", ", known)}")
{
    public string ModelId { get; } = modelId;
}
