using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Eva.Backend.Services.Models;

/// <summary>Raised when a model file does not match its manifest hash/size (§9: downloads verified with SHA256).</summary>
public sealed class ModelIntegrityException(string fileName, string message)
    : Exception($"Model file '{fileName}': {message}")
{
    public string FileName { get; } = fileName;
}

/// <summary>One file of a model manifest (GGUF, mmproj, …).</summary>
public sealed class ModelFileEntry
{
    [JsonPropertyName("fileName")]
    public required string FileName { get; init; }

    [JsonPropertyName("url")]
    public required string Url { get; init; }

    [JsonPropertyName("sha256")]
    public required string Sha256 { get; init; }

    [JsonPropertyName("sizeBytes")]
    public required long SizeBytes { get; init; }
}

/// <summary>
/// A model's <c>manifest.json</c> (§6.6: URL, SHA256, size per file). Lives in the model
/// directory after materialization and is the source of truth for downloads and for the
/// dev seed-copy path (hash verification against these values).
/// </summary>
public sealed class ModelManifest
{
    public const string ManifestFileName = "manifest.json";

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public required string ModelId { get; init; }
    public required string DisplayName { get; init; }
    public required IReadOnlyList<ModelFileEntry> Files { get; init; }

    /// <summary>
    /// The EXACT repository revision this manifest is pinned to (the Git commit SHA a
    /// <c>resolve/&lt;revision&gt;/…</c> URL resolves against) — §6.7 index identity:
    /// a revision change is a model change and forces a full embedding-index rebuild.
    /// Optional (older manifests predate it); when absent the pinned revision lives
    /// only in the file URLs.
    /// </summary>
    [JsonPropertyName("revision")]
    public string? Revision { get; init; }

    /// <summary>
    /// Dedicated embedding model (§6.6 "Dedicated embedding runtime"): the spawned
    /// llama-server gets <c>--embedding</c> (restricts it to the embedding use case —
    /// never a chat/VLM server). Optional, default false.
    /// </summary>
    [JsonPropertyName("embeddingOnly")]
    public bool EmbeddingOnly { get; init; }

    /// <summary>
    /// Per-model llama-server <c>-c</c> context size override (§6.6). Optional —
    /// <c>null</c> falls back to the shared <c>models:contextSize</c> (8192). The
    /// Nemotron embedding model pins 2048 (document strings are truncated to fit;
    /// §6.7 text-prep rule).
    /// </summary>
    [JsonPropertyName("contextSize")]
    public int? ContextSize { get; init; }

    /// <summary>The primary GGUF (everything that is not an mmproj file).</summary>
    public ModelFileEntry MainFile =>
        Files.FirstOrDefault(f => !f.FileName.StartsWith("mmproj", StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException($"Model '{ModelId}' has no primary model file");

    /// <summary>The multimodal projector (VisionPsy2 mmproj), if present.</summary>
    public ModelFileEntry? MmprojFile =>
        Files.FirstOrDefault(f => f.FileName.StartsWith("mmproj", StringComparison.OrdinalIgnoreCase));

    // -- parsing / validation -------------------------------------------------------

    public static ModelManifest Parse(string json)
    {
        ModelManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ModelManifest>(json, ReadOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Invalid manifest JSON: {ex.Message}", ex);
        }

        if (manifest is null)
            throw new InvalidOperationException("Manifest is empty");

        Validate(manifest);
        return manifest;
    }

    public static async Task<ModelManifest> LoadFileAsync(string path, CancellationToken ct = default)
    {
        var json = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
        return Parse(json);
    }

    /// <summary>Writes <c>manifest.json</c> into the model directory (§6.6).</summary>
    public async Task WriteToDirectoryAsync(string modelDirectory, CancellationToken ct = default)
    {
        Directory.CreateDirectory(modelDirectory);
        var path = Path.Combine(modelDirectory, ManifestFileName);
        var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(path, json, ct).ConfigureAwait(false);
    }

    private static void Validate(ModelManifest manifest)
    {
        if (string.IsNullOrWhiteSpace(manifest.ModelId) ||
            manifest.ModelId.Any(c => c is '/' or '\\') ||
            manifest.ModelId.Contains("..", StringComparison.Ordinal))
            throw new InvalidOperationException("Manifest modelId must be a non-empty safe directory name");

        if (manifest.Files is null || manifest.Files.Count == 0)
            throw new InvalidOperationException($"Manifest '{manifest.ModelId}' declares no files");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            if (string.IsNullOrWhiteSpace(file.FileName) ||
                file.FileName.Any(c => c is '/' or '\\') ||
                file.FileName.Contains("..", StringComparison.Ordinal))
                throw new InvalidOperationException($"Manifest '{manifest.ModelId}': invalid fileName '{file.FileName}'");
            if (!seen.Add(file.FileName))
                throw new InvalidOperationException($"Manifest '{manifest.ModelId}': duplicate fileName '{file.FileName}'");
            if (!Uri.TryCreate(file.Url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new InvalidOperationException($"Manifest '{manifest.ModelId}': file '{file.FileName}' has a non-http(s) URL");
            if (file.Sha256 is null || file.Sha256.Length != 64 ||
                !file.Sha256.All(Uri.IsHexDigit))
                throw new InvalidOperationException($"Manifest '{manifest.ModelId}': file '{file.FileName}' has an invalid SHA256");
            if (file.SizeBytes <= 0)
                throw new InvalidOperationException($"Manifest '{manifest.ModelId}': file '{file.FileName}' has a non-positive size");
        }
    }

    // -- hash helpers -----------------------------------------------------------------

    /// <summary>Computes the SHA256 of a file as lower-case hex (streaming).</summary>
    public static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct = default)
    {
        using var stream = File.OpenRead(filePath);
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Verifies that <paramref name="filePath"/> matches <paramref name="expectedSha256"/>
    /// (case-insensitive). Throws <see cref="ModelIntegrityException"/> on mismatch.
    /// </summary>
    public static async Task VerifySha256Async(
        string filePath, string expectedSha256, CancellationToken ct = default)
    {
        var actual = await ComputeSha256Async(filePath, ct).ConfigureAwait(false);
        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new ModelIntegrityException(Path.GetFileName(filePath),
                $"SHA256 mismatch — expected {expectedSha256.ToLowerInvariant()}, got {actual}");
    }
}
