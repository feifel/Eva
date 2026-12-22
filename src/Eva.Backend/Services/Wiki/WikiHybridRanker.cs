using Eva.Backend.Services.Storage;

namespace Eva.Backend.Services.Wiki;

/// <summary>
/// The hybrid-search blending strategy (§6.7: FTS5 + embedding similarity). DECISION:
/// <b>Reciprocal Rank Fusion (RRF, k = 60 — the canonical default)</b> over the two
/// ranked legs.
///
/// Why RRF and not score blending: bm25 ranks and cosine similarities live on
/// incomparable scales (bm25 is unbounded and smaller-is-better; cosine is [-1, 1]);
/// any weighted blend needs per-corpus calibration that a single-user wiki can't
/// provide. RRF is scale-free, deterministic, order-only and standard for hybrid
/// retrieval — and trivially unit-testable with mock vectors.
///
/// score(d) = Σ_legs 1 / (k + rank_leg(d))   (ranks are 1-based; a leg that does not
/// list the entry contributes nothing). The fused order is: score DESC, then title
/// ordinal, then id ordinal — fully deterministic for identical inputs.
///
/// Hit output: an entry present in both legs yields ONE hit (the FTS snippet when the
/// FTS leg produced one — it carries the match highlight — else the vector leg's
/// body-prefix snippet); <c>Score</c> carries the FUSED score (LARGER = better — the
/// FTS-mode bm25 semantics stay untouched for pure-FTS results).
/// </summary>
public static class WikiHybridRanker
{
    /// <summary>The canonical RRF constant (Cormack et al. 2009; k = 60).</summary>
    public const int RrfK = 60;

    /// <summary>A vector-leg candidate: the output hit (id/title/body-prefix snippet)
    /// plus its cosine similarity (used only for ranking within the leg).</summary>
    public sealed record VectorCandidate(WikiSearchHit Hit, double Cosine);

    /// <summary>
    /// Fuses the two ranked legs. <paramref name="ftsHits"/> arrives in bm25 order
    /// (repository contract); <paramref name="vectorCandidates"/> in cosine order
    /// (caller contract). The result is capped at <paramref name="limit"/> and fully
    /// deterministic.
    /// </summary>
    public static IReadOnlyList<WikiSearchHit> Merge(
        IReadOnlyList<WikiSearchHit> ftsHits,
        IReadOnlyList<VectorCandidate> vectorCandidates,
        int limit)
    {
        ArgumentNullException.ThrowIfNull(ftsHits);
        ArgumentNullException.ThrowIfNull(vectorCandidates);
        if (limit <= 0)
            return [];

        var scores = new Dictionary<string, double>(StringComparer.Ordinal);
        var ftsById = ftsHits
            .GroupBy(h => h.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var vectorById = vectorCandidates
            .GroupBy(c => c.Hit.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        for (var rank = 1; rank <= ftsHits.Count; rank++)
            Add(scores, ftsHits[rank - 1].Id, rank);
        for (var rank = 1; rank <= vectorCandidates.Count; rank++)
            Add(scores, vectorCandidates[rank - 1].Hit.Id, rank);

        var merged = new List<WikiSearchHit>(scores.Count);
        foreach (var (id, score) in scores)
        {
            // Snippet: the FTS leg wins when present (match highlight); else the vector
            // leg's body-prefix snippet.
            var hit = ftsById.TryGetValue(id, out var fts) ? fts : vectorById[id].Hit;
            merged.Add(hit with { Score = score });
        }

        return merged
            .OrderByDescending(h => h.Score)
            .ThenBy(h => h.Title, StringComparer.Ordinal)
            .ThenBy(h => h.Id, StringComparer.Ordinal)
            .Take(limit)
            .ToList();
    }

    private static void Add(Dictionary<string, double> scores, string id, int rank) =>
        scores[id] = scores.GetValueOrDefault(id) + 1.0 / (RrfK + rank);
}
