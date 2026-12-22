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

    /// <summary>Nemotron-3-Embed-1B (Q4_K_M) — the DEDICATED embedding model of §6.7
    /// ("The Wiki embedding contract is fixed"). One 2048-dim L2-normalized vector per
    /// text input; query/passage prefixes; model/revision changes force a full rebuild.</summary>
    public const string NemotronEmbed1BId = "nemotron-embed-1b";

    /// <summary>
    /// The EXACT repository revision (§6.7 index identity) the Nemotron manifest is
    /// pinned to — HuggingFace commit SHA of
    /// <c>zenmagnets/Nemotron-3-Embed-1B-Q4_K_M-GGUF</c> (fetched 2026-12-22 from
    /// <c>https://huggingface.co/api/models/zenmagnets/Nemotron-3-Embed-1B-Q4_K_M-GGUF</c>,
    /// field <c>sha</c>; lastModified 2026-07-17). URLs resolve against this SHA, never
    /// a moving <c>main</c> — a revision change is a model change (§6.7).
    /// </summary>
    public const string NemotronEmbed1BRevision = "06df1fde6f7009c91f6cc3cd520081921929a678";

    /// <summary>GGUF SHA-256 per §6.7 (verified against the repository's own SHA256SUMS
    /// and the LFS object id; the Phase-6 download on 2026-12-22 matched).</summary>
    public const string NemotronEmbed1BGgufSha256 =
        "9a74166f51dbc280073748fa199bea49283bd21f7f9280f2dec2b4d975ddfd1d";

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

    /// <summary>
    /// Nemotron-3-Embed-1B Q4_K_M (§6.7 fixed contract): text-only embedding model,
    /// one 2048-dim L2-normalized vector per input. The URL is pinned to the exact
    /// repository revision (<see cref="NemotronEmbed1BRevision"/>, never <c>main</c>),
    /// the spawn gets <c>--embedding</c> (dedicated embedding runtime, §6.6) and a
    /// 2048-token context (document strings are truncated to fit — §6.7 text prep).
    /// License: OpenMDW-1.1 (independent conversion — §15 risk 13).
    /// </summary>
    public static ModelManifest NemotronEmbed1B { get; } = new()
    {
        ModelId = NemotronEmbed1BId,
        DisplayName = "Nemotron-3-Embed-1B (Q4_K_M) — dedicated embedding model (§6.7)",
        Revision = NemotronEmbed1BRevision,
        EmbeddingOnly = true,
        ContextSize = 2048,
        Files =
        [
            new ModelFileEntry
            {
                FileName = "nemotron-3-embed-1b-q4_k_m.gguf",
                Url = "https://huggingface.co/zenmagnets/Nemotron-3-Embed-1B-Q4_K_M-GGUF" +
                      $"/resolve/{NemotronEmbed1BRevision}/nemotron-3-embed-1b-q4_k_m.gguf",
                Sha256 = NemotronEmbed1BGgufSha256,
                SizeBytes = 749_352_096,
            },
        ],
    };

    private readonly Dictionary<string, ModelManifest> _byId = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger _log;

    public ModelCatalog(string? manifestDir = null, ILogger? logger = null)
    {
        _log = logger ?? NullLogger.Instance;
        Add(VisionPsy2_850M);
        Add(NemotronEmbed1B);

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
