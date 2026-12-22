using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Eva.Backend.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Embeddings;

/// <summary>
/// §13 MockProvider discipline for embeddings: the DEFAULT path — deterministic,
/// bit-stable 2048-dim L2-normalized vectors with NO model and no process. Tokenizes the
/// prefixed text (lowercased, split on non-letter-or-digit runs — the <c>query</c>/<c>passage</c>
/// prefix tokens are INCLUDED, so <c>query: X</c> ≠ <c>passage: X</c>), hashes each token
/// (SHA-256, stable across runs/processes) into one of 2048 buckets with a signed weight
/// (the high bit of the same hash decides the sign), then L2-normalizes.
///
/// Properties this guarantees (unit-tested): identical text+kind → bit-identical vectors;
/// query vs passage prefixes → different vectors; token-overlapping texts → higher cosine
/// than disjoint texts; ‖v‖₂ ≈ 1 (zero vector for empty content — cosine with anything is
/// then 0, never NaN).
///
/// Its identity is deliberately NOT the Nemotron identity (ModelId "mock-embedding-2048")
/// — §6.7 index identity keeps mock and real vectors apart; switching providers
/// invalidates the stored vectors (WikiEmbeddingService identity check).
/// </summary>
public sealed class MockEmbeddingProvider : IEmbeddingProvider
{
    /// <summary>The §6.7 prefix pair — applied HERE (the provider owns the prefix;
    /// callers pass raw text — exactly one place, §6.7).</summary>
    public const string QueryPrefix = "query: ";
    public const string PassagePrefix = "passage: ";

    /// <summary>Mock identity — NOT the Nemotron identity (§6.7 never mixes).</summary>
    public const string MockModelId = "mock-embedding-2048";

    /// <summary>The contract dimensions (2048, §6.7).</summary>
    public const int Dimensions = EmbeddingVectors.ContractDimensions;

    private readonly ILogger _log;

    public MockEmbeddingProvider(ILogger? logger = null)
    {
        _log = logger ?? NullLogger.Instance;
    }

    public EmbeddingProviderInfo Info { get; } = new(
        MockModelId,
        Revision: "mock",
        Dimensions,
        GgufSha256: "mock");

    public Task<EmbeddingResult> EmbedAsync(EmbeddingRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.FromResult(new EmbeddingResult(Embed(request.Text, request.Kind), MockModelId));
    }

    /// <summary>
    /// The deterministic vector for one text+kind (public for tests; same code path as
    /// <see cref="EmbedAsync"/>).
    /// </summary>
    public float[] Embed(string text, EmbeddingKind kind)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (string.IsNullOrWhiteSpace(text))
        {
            // Empty content ⇒ the honest zero vector (norm 0 ⇒ cosine 0 with anything,
            // never NaN). The prefix tokens must NOT manufacture content here.
            return new float[Dimensions];
        }

        var prefixed = (kind == EmbeddingKind.Query ? QueryPrefix : PassagePrefix) + text;

        var weights = new float[Dimensions];
        foreach (var token in Tokenize(prefixed))
        {
            // SHA-256 is stable across runs/processes — the vector is bit-identical for
            // identical input forever (no seed, no randomness).
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
            var bits = BinaryPrimitives.ReadUInt64BigEndian(hash);
            var bucket = (int)(bits % (ulong)Dimensions);
            var sign = (bits >> 63) == 0 ? 1f : -1f;
            weights[bucket] += sign;
        }

        return EmbeddingVectors.Normalize(weights);
    }

    /// <summary>
    /// Deterministic tokenizer: lowercase, split on runs of non-letter/non-digit
    /// characters (Unicode-aware — DE umlauts, CJK, etc. count as letter/digit tokens).
    /// The prefix contributes its words ("query"/"passage") as tokens, which is what
    /// keeps query and passage vectors of the same text apart.
    /// </summary>
    private static IEnumerable<string> Tokenize(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var isTokenChar = i < text.Length && char.IsLetterOrDigit(text[i]);
            if (isTokenChar)
            {
                if (start < 0)
                    start = i;
            }
            else if (start >= 0)
            {
                yield return text.Substring(start, i - start).ToLowerInvariant();
                start = -1;
            }
        }
    }
}
