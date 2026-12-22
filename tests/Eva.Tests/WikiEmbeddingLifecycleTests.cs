using Eva.Backend.Abstractions;
using Eva.Backend.Services.Embeddings;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Wiki;
using Microsoft.Data.Sqlite;

namespace Eva.Tests;

/// <summary>
/// The embed lifecycle (Phase 6 Unit 2): write path (create/edit/approve), content-hash
/// idempotence, failure degradation (mutation stays green), the rebuild pass after a
/// cache wipe and the §6.7 index-identity invalidation (model change ⇒ full re-embed,
/// old and new vectors never mix).
/// </summary>
public sealed class WikiEmbeddingLifecycleTests
{
    private sealed record EmbeddingColumns(string? Model, long Dimensions, string? Hash, long BlobBytes);

    private static async Task<EmbeddingColumns?> ReadEmbeddingAsync(WikiTestRig rig, string entryId)
    {
        await using var conn = rig.Cache.CreateConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT embedding_model, embedding_dimensions, embedding_hash,
                   CASE WHEN embedding IS NULL THEN NULL ELSE LENGTH(embedding) END
            FROM wiki_entries WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", entryId);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return null;
        return new EmbeddingColumns(reader.GetString(0), reader.GetInt64(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? -1 : reader.GetInt64(3));
    }

    // -- write path ----------------------------------------------------------------------------------

    [Fact]
    public async Task Create_StoresVector_WithIdentityAndContentHash()
    {
        using var rig = WikiTestRig.WithMockEmbeddings();
        var entry = await rig.SeedEntryAsync(
            "Karate chops basics", "Keep your elbows tucked when executing karate chops.", ["martial arts"]);

        var columns = await ReadEmbeddingAsync(rig, entry.Id);
        Assert.NotNull(columns);
        Assert.Equal(MockEmbeddingProvider.MockModelId, columns!.Model);
        Assert.Equal(2048, columns.Dimensions);
        Assert.Equal(2048 * sizeof(float), columns.BlobBytes); // little-endian float32 BLOB

        var expectedHash = EmbeddingDocument.Hash(EmbeddingDocument.Build(
            entry.Title, entry.Tags, entry.Body, 4000));
        Assert.Equal(expectedHash, columns.Hash); // the idempotence key
    }

    [Fact]
    public async Task Create_RecordsTheIndexIdentity_InSettings()
    {
        using var rig = WikiTestRig.WithMockEmbeddings();
        await rig.SeedEntryAsync("Identity probe", "body");

        var stored = await rig.Embeddings!.GetStoredIdentityAsync();
        Assert.NotNull(stored);
        Assert.Equal(rig.Embeddings!.CurrentIdentity, stored); // §6.7 identity tuple in the cache metadata
    }

    [Fact]
    public async Task Edit_Body_ReEmbeds_NewHash()
    {
        using var rig = WikiTestRig.WithMockEmbeddings();
        var entry = await rig.SeedEntryAsync("Pineapple inventory", "fridge holds piñatas", tags: []);
        var before = (await ReadEmbeddingAsync(rig, entry.Id))!;

        var patched = await rig.Service.PatchAsync(entry.Id, new WikiPatchInput(
            Title: null, Body: "fridge now holds papaya only", Tags: null, Context: null, ExpectedHash: null));
        Assert.NotNull(patched);

        var after = (await ReadEmbeddingAsync(rig, entry.Id))!;
        Assert.NotEqual(before.Hash, after.Hash); // content changed → new vector + new hash
        Assert.Equal(MockEmbeddingProvider.MockModelId, after.Model);
    }

    [Fact]
    public async Task Edit_ContextOnly_SkipsReEmbed_HashUnchanged()
    {
        using var rig = WikiTestRig.WithMockEmbeddings();
        var entry = await rig.SeedEntryAsync("Stable doc", "body stays", tags: []);
        var before = (await ReadEmbeddingAsync(rig, entry.Id))!;

        // A context toggle changes NOTHING in the document string → idempotence skip.
        await rig.Service.SetContextAsync(entry.Id, true);
        var afterToggle = (await ReadEmbeddingAsync(rig, entry.Id))!;
        Assert.Equal(before.Hash, afterToggle.Hash);
        Assert.Equal(before.Model, afterToggle.Model);

        // An explicit patch that only flips context also skips.
        await rig.Service.PatchAsync(entry.Id, new WikiPatchInput(null, null, null, false, null));
        var afterPatch = (await ReadEmbeddingAsync(rig, entry.Id))!;
        Assert.Equal(before.Hash, afterPatch.Hash);
    }

    [Fact]
    public async Task TryEmbed_Twice_SecondIsSkipped()
    {
        // Create the entry while the provider FAILS (the create hook degrades to
        // 'none'/0 — mutation stays green), then make the provider work: the first
        // explicit TryEmbed stores (true), the second skips on the unchanged document
        // hash + identity (false).
        var provider = new ControllableEmbeddingProvider { Failing = true };
        using var rig = new WikiTestRig(provider);
        var entry = await rig.SeedEntryAsync("Idempotent", "body", tags: []);
        var afterCreate = (await ReadEmbeddingAsync(rig, entry.Id))!;
        Assert.Equal("none", afterCreate.Model);

        provider.Failing = false;
        var first = await rig.Embeddings!.TryEmbedAsync(entry);
        var second = await rig.Embeddings!.TryEmbedAsync(entry);
        Assert.True(first);   // stored now
        Assert.False(second); // unchanged content + identity → skip
    }

    [Fact]
    public async Task Approve_EmbedsTheAcceptedEntry()
    {
        using var rig = WikiTestRig.WithMockEmbeddings();
        var inboxId = await rig.SeedInboxFileAsync(
            "Approved knowledge", "the approved body is searchable", id: "approve-me");

        var approved = await rig.Service.ApproveAsync(inboxId, null);
        Assert.NotNull(approved);

        var columns = (await ReadEmbeddingAsync(rig, approved!.Id))!;
        Assert.Equal(MockEmbeddingProvider.MockModelId, columns.Model);
        Assert.Equal(2048, columns.Dimensions);
    }

    // -- failure degradation (mutation stays green) ------------------------------------------------------

    [Fact]
    public async Task EmbedFailure_MutationStaysGreen_VectorStaysNone()
    {
        using var rig = new WikiTestRig(new ThrowingEmbeddingProvider());
        var entry = await rig.SeedEntryAsync("Doomed embed", "body", tags: []); // must NOT throw

        var columns = (await ReadEmbeddingAsync(rig, entry.Id))!;
        Assert.Equal("none", columns.Model);   // honest degradation …
        Assert.Equal(0, columns.Dimensions);
        Assert.Null(columns.Hash);
        // The entry is still fully functional for FTS:
        Assert.Single((await rig.Service.SearchAsync("doomed", 50)).Hits);
    }

    [Fact]
    public async Task EmbedFailure_AfterEdit_ResetsTheOldVector_SoTheRowNeverLies()
    {
        // One rig, one provider with a settable failure flag: embed v1 successfully,
        // then make the provider fail and edit — the row must drop to 'none'/0 (the old
        // vector is gone; the rebuild pass re-embeds), never keep a stale claim.
        var provider = new ControllableEmbeddingProvider();
        using var rig = new WikiTestRig(provider);
        var entry = await rig.SeedEntryAsync("Flaky vector", "v1 body", tags: []);
        Assert.Equal("flaky-embedding", (await ReadEmbeddingAsync(rig, entry.Id))!.Model);

        provider.Failing = true;
        var patched = await rig.Service.PatchAsync(entry.Id,
            new WikiPatchInput(null, "v2 body", null, null, null));
        Assert.NotNull(patched); // mutation stays green …

        var columns = (await ReadEmbeddingAsync(rig, entry.Id))!;
        Assert.Equal("none", columns.Model); // … and the row claims no vector
        Assert.Equal(0, columns.Dimensions);
        Assert.Null(columns.Hash);
    }

    // -- rebuild pass -----------------------------------------------------------------------------------

    [Fact]
    public async Task RebuildPass_AfterCacheWipe_ReEmbedsAndHybridSearchWorks()
    {
        using var rig = WikiTestRig.WithMockEmbeddings();
        var a = await rig.SeedEntryAsync("Karate chops basics", "elbows tucked for karate chops", ["martial arts"]);
        var b = await rig.SeedEntryAsync("Unrelated cooking", "lasagne recipe", []);

        // The cruelest cache loss: wipe the wiki rows, rebuild from the vault — every
        // vector is gone (NULL/'none'/0), FTS still works.
        await using (var conn = rig.Cache.CreateConnection())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM wiki_entries;";
            await cmd.ExecuteNonQueryAsync();
        }
        await new VaultCacheBuilder(rig.Cache, rig.Vault).RebuildFromVaultAsync();

        // Search stays functional throughout (FTS-only until the vectors land) …
        var before = await rig.Service.SearchAsync("karate", 50);
        Assert.Equal("fts", before.SearchMode);
        Assert.Single(before.Hits);

        // … and the bounded rebuild pass re-embeds the missing vectors.
        var embedded = await new WikiEmbeddingRebuildService(
            rig.Embeddings!, rig.Repository, new EmbeddingOptions { Enabled = true })
            .RunPassAsync();
        Assert.Equal(2, embedded);

        Assert.Equal(MockEmbeddingProvider.MockModelId, (await ReadEmbeddingAsync(rig, a.Id))!.Model);
        Assert.Equal(MockEmbeddingProvider.MockModelId, (await ReadEmbeddingAsync(rig, b.Id))!.Model);

        // Hybrid search works on the re-embedded corpus.
        var after = await rig.Service.SearchAsync("karate", 50);
        Assert.Equal("hybrid", after.SearchMode);
        Assert.Equal("Karate chops basics", after.Hits[0].Title);
    }

    [Fact]
    public async Task RebuildPass_BoundedBatch_ContinuesOnNextTick()
    {
        using var rig = WikiTestRig.WithMockEmbeddings();
        for (var i = 0; i < 5; i++)
            await rig.SeedEntryAsync($"Entry {i}", $"body {i}", []);
        await rig.Repository.ClearAllEmbeddingsAsync(); // simulate "all vectors missing"

        var pass = new WikiEmbeddingRebuildService(
            rig.Embeddings!, rig.Repository,
            new EmbeddingOptions { Enabled = true, MaxEntriesPerTick = 2 });

        Assert.Equal(2, await pass.RunPassAsync()); // bounded batch …
        Assert.Equal(2, await pass.RunPassAsync()); // … next tick continues
        Assert.Equal(1, await pass.RunPassAsync());
        Assert.Equal(0, await pass.RunPassAsync()); // converged — nothing left
    }

    // -- index identity invalidation (§6.7) -------------------------------------------------------------------

    [Fact]
    public async Task IdentityMismatch_ClearsAllVectors_FullReEmbedUnderNewIdentity()
    {
        using var rig = WikiTestRig.WithMockEmbeddings();
        var entry = await rig.SeedEntryAsync("Identity switch", "body", tags: []);
        Assert.Equal(MockEmbeddingProvider.MockModelId, (await ReadEmbeddingAsync(rig, entry.Id))!.Model);

        // The provider changed (mock → some other model id): same cache, new identity.
        var alternate = new WikiEmbeddingService(
            rig.Repository, rig.Settings, new AlternateEmbeddingProvider(),
            new EmbeddingOptions { Enabled = true });

        var invalidated = await alternate.EnsureCurrentIdentityAsync();
        Assert.True(invalidated); // §6.7: model/revision change ⇒ full rebuild

        var cleared = (await ReadEmbeddingAsync(rig, entry.Id))!;
        Assert.Equal("none", cleared.Model); // old vectors never survive a model change
        Assert.Equal(0, cleared.Dimensions);
        Assert.Null(cleared.Hash);

        // The background pass re-embeds everything under the NEW identity.
        await new WikiEmbeddingRebuildService(
            alternate, rig.Repository, new EmbeddingOptions { Enabled = true }).RunPassAsync();

        var reEmbedded = (await ReadEmbeddingAsync(rig, entry.Id))!;
        Assert.Equal("alt-embedding-2048", reEmbedded.Model);
        Assert.Equal(2048, reEmbedded.Dimensions);

        // The stored identity now matches the new provider.
        Assert.Equal(alternate.CurrentIdentity, await alternate.GetStoredIdentityAsync());
    }

    [Fact]
    public async Task IdentityStable_NoInvalidation_VectorsSurvive()
    {
        using var rig = WikiTestRig.WithMockEmbeddings();
        var entry = await rig.SeedEntryAsync("Stable identity", "body", tags: []);
        var before = (await ReadEmbeddingAsync(rig, entry.Id))!;

        // Same provider identity again (e.g. a restart): nothing is cleared.
        var again = new WikiEmbeddingService(
            rig.Repository, rig.Settings, new MockEmbeddingProvider(),
            new EmbeddingOptions { Enabled = true });
        Assert.False(await again.EnsureCurrentIdentityAsync());

        var after = (await ReadEmbeddingAsync(rig, entry.Id))!;
        Assert.Equal(before.Model, after.Model);
        Assert.Equal(before.Hash, after.Hash);
    }

    [Fact]
    public async Task CorruptIdentityValue_CountsAsUnknown_Invalidates()
    {
        using var rig = WikiTestRig.WithMockEmbeddings();
        await rig.SeedEntryAsync("Corrupt identity", "body", tags: []);
        await rig.Settings.UpsertAsync(WikiEmbeddingService.IdentitySettingsKey, "{not json");

        var invalidated = await rig.Embeddings!.EnsureCurrentIdentityAsync();
        Assert.True(invalidated); // corrupt ≠ known identity → clear + re-record
        Assert.Equal(rig.Embeddings!.CurrentIdentity, await rig.Embeddings!.GetStoredIdentityAsync());
    }

    // -- fakes ---------------------------------------------------------------------------------------------

    private sealed class ThrowingEmbeddingProvider : IEmbeddingProvider
    {
        public EmbeddingProviderInfo Info { get; } = new("throwing-embedding", "t", 2048, "t");

        public Task<EmbeddingResult> EmbedAsync(EmbeddingRequest request, CancellationToken ct = default) =>
            throw new EmbeddingException("simulated provider outage");
    }

    /// <summary>A provider whose failure can be toggled mid-test (reset-on-failure proof).</summary>
    private sealed class ControllableEmbeddingProvider : IEmbeddingProvider
    {
        public bool Failing { get; set; }

        public EmbeddingProviderInfo Info { get; } = new("flaky-embedding", "f", 2048, "f");

        public Task<EmbeddingResult> EmbedAsync(EmbeddingRequest request, CancellationToken ct = default)
        {
            if (Failing)
                throw new EmbeddingException("simulated provider outage");
            return Task.FromResult(new EmbeddingResult(MockVectors(), Info.ModelId));
        }

        private static float[] MockVectors()
        {
            var vector = new float[2048];
            Array.Fill(vector, (float)(1.0 / Math.Sqrt(2048)));
            return vector;
        }
    }

    /// <summary>A second, DIFFERENT provider identity (for the invalidation tests).</summary>
    private sealed class AlternateEmbeddingProvider : IEmbeddingProvider
    {
        public EmbeddingProviderInfo Info { get; } = new("alt-embedding-2048", "alt-rev", 2048, "alt-sha");

        public Task<EmbeddingResult> EmbedAsync(EmbeddingRequest request, CancellationToken ct = default)
        {
            // Constant normalized vector — the VALUES are irrelevant; the identity is not.
            var vector = new float[2048];
            var unit = (float)(1.0 / Math.Sqrt(2048));
            Array.Fill(vector, unit);
            return Task.FromResult(new EmbeddingResult(vector, Info.ModelId));
        }
    }
}
