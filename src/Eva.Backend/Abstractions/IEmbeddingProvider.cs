namespace Eva.Backend.Abstractions;

public enum EmbeddingKind
{
    /// <summary>Prefixed with "query: " — used for search queries.</summary>
    Query,
    /// <summary>Prefixed with "passage: " — used for Wiki document text.</summary>
    Passage,
}

/// <summary>Embedding request; <see cref="Kind"/> selects the query:/passage: prefix (§6.7).</summary>
public sealed record EmbeddingRequest(string Text, EmbeddingKind Kind);

/// <summary>One 2048-dim L2-normalized vector per input (model fixed per §6.7).</summary>
public sealed record EmbeddingResult(float[] Vector, string ModelId);

/// <summary>Fixed embedding model identity — model/revision changes force a full index rebuild.</summary>
public sealed record EmbeddingProviderInfo(
    string ModelId,
    string Revision,
    int Dimensions,
    string GgufSha256);

/// <summary>Local embedding provider (Nemotron-3-Embed-1B via llama-server in Phase 6; mock until then).</summary>
public interface IEmbeddingProvider
{
    Task<EmbeddingResult> EmbedAsync(EmbeddingRequest request, CancellationToken ct = default);
    EmbeddingProviderInfo Info { get; }
}
