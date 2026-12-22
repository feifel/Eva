using Eva.Backend.Abstractions;
using Eva.Backend.Services.Embeddings;
using Eva.Backend.Services.Wiki;

namespace Eva.Tests;

/// <summary>
/// Hybrid search (§6.7): FTS5 + embedding similarity fused via RRF. The mock provider
/// gives deterministic bag-of-words vectors — enough to prove ranking, merging, the
/// vector-leg-contributes-when-FTS-misses case, and every graceful degradation
/// (disabled / no vectors / query-embed failure / hostile query → honest "fts", never
/// a 500). The inbox stays structurally excluded.
/// </summary>
public sealed class WikiHybridSearchTests
{
    [Fact]
    public async Task HybridSearch_ExactTitleQuery_RanksTheRightEntryTop()
    {
        using var rig = WikiTestRig.WithMockEmbeddings();
        await rig.SeedEntryAsync("Vault architecture", "The Git vault is the source of truth.", tags: ["storage"]);
        await rig.SeedEntryAsync("Unrelated cooking", "Lasagne recipe with béchamel.", tags: ["food"]);

        var result = await rig.Service.SearchAsync("vault architecture", 50);

        Assert.Equal("hybrid", result.SearchMode); // the vector leg contributed
        Assert.Equal("Vault architecture", result.Hits[0].Title);
        Assert.True(result.Hits[0].Score > 0, "hybrid Score = fused RRF score (larger = better)");
    }

    [Fact]
    public async Task HybridSearch_VectorLeg_ContributesWhenFtsMisses()
    {
        using var rig = WikiTestRig.WithMockEmbeddings();
        var karate = await rig.SeedEntryAsync(
            "Karate chops basics", "Elbows tucked when executing karate chops.", tags: ["martial arts"]);
        await rig.SeedEntryAsync("Unrelated", "Totally different content about cooking.", tags: []);

        // "technique" appears nowhere → FTS5's implicit AND finds nothing; the vector
        // leg still ranks the karate entry (token overlap) — hybrid earns its name.
        var result = await rig.Service.SearchAsync("karate chops technique", 50);

        Assert.Equal("hybrid", result.SearchMode);
        Assert.Equal(karate.Id, result.Hits[0].Id); // the vector-leg hit leads
        Assert.Contains(result.Hits, h => h.Id == karate.Id);
    }

    [Fact]
    public async Task HybridSearch_RrfFusesBothLegs_Deterministically()
    {
        using var rig = WikiTestRig.WithMockEmbeddings();
        var strong = await rig.SeedEntryAsync("Pineapple inventory", "pineapple pineapples pineapple fridge", tags: []);
        var weak = await rig.SeedEntryAsync("Papaya inventory", "the papaya also holds a pineapple", tags: []);

        // "fridge" matches only the strong entry (FTS implicit AND); both share
        // "pineapple" (vector leg) — RRF fuses the two rankings deterministically.
        var first = await rig.Service.SearchAsync("pineapple fridge", 50);
        var second = await rig.Service.SearchAsync("pineapple fridge", 50);

        Assert.Equal("hybrid", first.SearchMode);
        Assert.Equal(strong.Id, first.Hits[0].Id); // wins the FTS leg AND ranks first in the vector leg
        Assert.Equal(first.Hits.Select(h => h.Id), second.Hits.Select(h => h.Id)); // deterministic
        Assert.Equal(first.Hits.Select(h => h.Score), second.Hits.Select(h => h.Score));
        Assert.Contains(weak.Id, first.Hits.Select(h => h.Id)); // the vector leg contributes the FTS miss
    }

    [Fact]
    public async Task HybridSearch_Disabled_StaysFts()
    {
        using var rig = new WikiTestRig(); // no embeddings — the §13 default
        await rig.SeedEntryAsync("Vault architecture", "body", tags: []);

        var result = await rig.Service.SearchAsync("vault", 50);
        Assert.Equal("fts", result.SearchMode);
        Assert.Single(result.Hits);
    }

    [Fact]
    public async Task HybridSearch_EnabledButNoVectors_StaysFts()
    {
        using var rig = WikiTestRig.WithMockEmbeddings();
        await rig.SeedEntryAsync("Vault architecture", "body", tags: []);
        await rig.Repository.ClearAllEmbeddingsAsync(); // vectors missing (e.g. right after a wipe)

        var result = await rig.Service.SearchAsync("vault", 50);
        Assert.Equal("fts", result.SearchMode); // nothing to fuse — honest fts-only
        Assert.Single(result.Hits);
    }

    [Fact]
    public async Task HybridSearch_QueryEmbedFailure_DegradesToFts_NeverThrows()
    {
        var provider = new FailingQueryEmbedProvider();
        using var rig = new WikiTestRig(provider);
        await rig.SeedEntryAsync("Vault architecture", "body about vaults", tags: []);

        var result = await rig.Service.SearchAsync("vault", 50);

        Assert.Equal("fts", result.SearchMode);
        Assert.Single(result.Hits); // the FTS leg is intact
    }

    [Fact]
    public async Task HybridSearch_HostileQuery_DegradesGracefully()
    {
        using var rig = WikiTestRig.WithMockEmbeddings();
        await rig.SeedEntryAsync("Vault architecture", "body about vaults", tags: []);

        // FTS syntax that survives sanitization → LIKE degrade path (vector leg is
        // skipped there — unranked LIKE hits carry no rank to fuse).
        var result = await rig.Service.SearchAsync("\"AND NEAR(1)", 50);

        Assert.Equal("fts", result.SearchMode);
        Assert.NotNull(result.Hits);
    }

    [Fact]
    public async Task HybridSearch_InboxStaysExcluded()
    {
        using var rig = WikiTestRig.WithMockEmbeddings();
        await rig.SeedInboxFileAsync("Pineapple draft", "pineapple body pending", id: "s-inbox");
        await rig.SeedEntryAsync("Pineapple facts", "approved knowledge", tags: []);

        var result = await rig.Service.SearchAsync("pineapple approved", 50);

        Assert.DoesNotContain(result.Hits, h => h.Id == "s-inbox");
        // The approved entry shares both query tokens with the FTS + vector legs —
        // hybrid mode proves the vector leg ran; the inbox is structurally unreachable.
        Assert.Equal("hybrid", result.SearchMode);
        Assert.Contains(result.Hits, h => h.Title == "Pineapple facts");
    }

    [Fact]
    public async Task HybridSearch_ListWithQuery_UsesTheSameLeg()
    {
        using var rig = WikiTestRig.WithMockEmbeddings();
        await rig.SeedEntryAsync("Vault architecture", "the git vault is the source of truth", tags: ["storage"]);

        var entries = await rig.Service.ListAsync(null, "vault", null);
        Assert.Single(entries); // ListAsync(q) routes through the hybrid SearchCore
    }

    /// <summary>Embeds that always fail — the graceful-degradation proof.</summary>
    private sealed class FailingQueryEmbedProvider : IEmbeddingProvider
    {
        public EmbeddingProviderInfo Info { get; } = new("failing-embedding", "f", 2048, "f");

        public Task<EmbeddingResult> EmbedAsync(EmbeddingRequest request, CancellationToken ct = default) =>
            throw new EmbeddingException("simulated outage");
    }
}
