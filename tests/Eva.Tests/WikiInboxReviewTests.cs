using Eva.Backend.Services.State;
using Eva.Backend.Services.Wiki;
using Microsoft.Data.Sqlite;

namespace Eva.Tests;

/// <summary>
/// Inbox review gate tests — the Phase-6 DoD core: approve (ONE-commit move inbox →
/// accepted), edit & approve overrides, discard, the pending-not-searchable invariant
/// and the inbox list's vault-scan self-heal (Phase-5 handler files have no cache row).
/// </summary>
public sealed class WikiInboxReviewTests : IDisposable
{
    private readonly WikiTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    // -- approve ----------------------------------------------------------------------------

    [Fact]
    public async Task Approve_MovesInboxToAccepted_InOneCommit()
    {
        var proposalId = await _rig.SeedInboxFileAsync(
            "Approved knowledge", "The durable body.", source: "chat", tags: ["vault"],
            id: "approve-1", sourceContext: "conversation conv-1", confidence: 0.7);

        var commitsBefore = await _rig.Vault.Git.CommitCountAsync();
        var entry = await _rig.Service.ApproveAsync(proposalId, null);
        var commitsAfter = await _rig.Vault.Git.CommitCountAsync();

        // ONE commit for the whole move (§6.7 "approving … commits the move").
        Assert.Equal(1, commitsAfter - commitsBefore);
        var log = await _rig.Vault.Git.LogOnelineAsync(5);
        Assert.Contains(log, l => l.Contains($"wiki: approve {proposalId}", StringComparison.Ordinal));

        Assert.NotNull(entry);
        Assert.Equal("Approved knowledge", entry!.Title);
        Assert.Equal("The durable body.", entry.Body);
        Assert.Equal(["vault"], entry.Tags);
        Assert.Equal(WikiSource.Chat, entry.Source);
        Assert.Equal("conversation conv-1", entry.SourceContext); // provenance kept
        Assert.False(entry.Context); // approved entries start OUT of chat context

        // Inbox file GONE, accepted file PRESENT under wiki/ (never under wiki/inbox/).
        var inboxFiles = Directory.GetFiles(Path.Combine(_rig.Root, "wiki", "inbox"), "*.md");
        Assert.Empty(inboxFiles);
        var acceptedFiles = Directory.GetFiles(Path.Combine(_rig.Root, "wiki"), "*.md", SearchOption.TopDirectoryOnly);
        var file = Assert.Single(acceptedFiles);
        var accepted = await File.ReadAllTextAsync(file);
        Assert.Contains($"id: {proposalId}", accepted, StringComparison.Ordinal);
        Assert.DoesNotContain("status: pending", accepted, StringComparison.Ordinal);
        Assert.Contains("source: chat", accepted, StringComparison.Ordinal);
        Assert.Contains("source_context:", accepted, StringComparison.Ordinal);

        // Cache: entry row + FTS live; inbox row gone; embeddings stay 'none' (Unit 2).
        var row = await _rig.Repository.GetAsync(proposalId);
        Assert.NotNull(row);
        Assert.Equal("The durable body.", row!.Body);
        Assert.NotEmpty(await _rig.Repository.SearchAsync("durable"));
        Assert.Null(await _rig.Repository.GetInboxAsync(proposalId));
        await using (var conn = _rig.Cache.CreateConnection())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT embedding, embedding_model, embedding_dimensions FROM wiki_entries WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", proposalId);
            await using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.True(reader.IsDBNull(0)); // embedding stays NULL until Unit 2
            Assert.Equal("none", reader.GetString(1));
            Assert.Equal(0L, reader.GetInt64(2));
        }
    }

    [Fact]
    public async Task Approve_FromCachedProposal_PreservesBodyAndTags()
    {
        // The template-3 flow mirrors the proposal to the cache WITHOUT body/tags (the
        // inbox cache is a list-only mirror by design). Approving MUST take the full
        // payload from the durable file — the cache-first path must not drop them
        // (Phase-6 harness find: approved entries came out bodyless → FTS snippet()
        // NULL → search 500). SeedInboxFileAsync (no cache row) never caught this —
        // this test drives the real AddInboxProposalAsync mirror path.
        var proposalId = "cached-approve-1";
        var relativePath = WikiInboxFile.BuildPath(proposalId, "Cached proposal", _rig.Now, _rig.Root);
        var content = WikiInboxFile.Serialize(
            proposalId, "Cached proposal", ["cached", "roundtrip"], "chat",
            "The full durable body.", _rig.Now, updated: _rig.Now,
            sourceContext: "conversation conv-9", confidence: 1.0);
        await _rig.Service.AddInboxProposalAsync(
            new WikiInboxProposal(
                proposalId, "Cached proposal", "The full durable body.", ["cached", "roundtrip"],
                Source: "chat", SourceContext: "conversation conv-9", Confidence: 1.0,
                CreatedAt: _rig.Now, UpdatedAt: _rig.Now),
            relativePath, content);

        // The cache row exists and is list-only (no body — that is the design)…
        var row = await _rig.Repository.GetInboxAsync(proposalId);
        Assert.NotNull(row);

        // …so approve must re-read the durable file for body + tags.
        var entry = await _rig.Service.ApproveAsync(proposalId, null);
        Assert.NotNull(entry);
        Assert.Equal("Cached proposal", entry!.Title);
        Assert.Equal("The full durable body.", entry.Body);
        Assert.Equal(["cached", "roundtrip"], entry.Tags);
        Assert.Equal(WikiSource.Chat, entry.Source);
        Assert.Equal("conversation conv-9", entry.SourceContext);
    }

    [Fact]
    public async Task Approve_EmitsInboxApprovedEvent()
    {
        var proposalId = await _rig.SeedInboxFileAsync("Evented", null, id: "approve-ev");

        var events = await _rig.CollectWikiEventsAsync(() => _rig.Service.ApproveAsync(proposalId, null));

        var evt = Assert.Single(events);
        Assert.Equal("wiki-updated", evt.Type);
        var payload = System.Text.Json.JsonSerializer.Serialize(evt.Payload);
        Assert.Contains("inbox_approved", payload, StringComparison.Ordinal);
        Assert.Contains(proposalId, payload, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Approve_WithOverrides_UsesThemAndKeepsProvenance()
    {
        var proposalId = await _rig.SeedInboxFileAsync(
            "Raw draft title", "raw body", source: "todo", id: "approve-ov",
            sourceContext: "todo t-1");

        var entry = await _rig.Service.ApproveAsync(proposalId, new WikiInboxApproveInput(
            "Polished title", ["polished", "reviewed"], "Edited body."));

        Assert.NotNull(entry);
        Assert.Equal("Polished title", entry!.Title);
        Assert.Equal("Edited body.", entry.Body);
        Assert.Equal(["polished", "reviewed"], entry.Tags);
        Assert.Equal(WikiSource.Todo, entry.Source); // provenance source kept
        Assert.Equal("todo t-1", entry.SourceContext);
        Assert.Equal(proposalId, entry.Id); // id stable across the move
    }

    [Fact]
    public async Task Approve_UnknownId_ReturnsNull()
    {
        Assert.Null(await _rig.Service.ApproveAsync("nope", null));
    }

    // -- discard ------------------------------------------------------------------------------

    [Fact]
    public async Task Discard_RemovesFileCacheRow_AndCommits()
    {
        var proposalId = await _rig.SeedInboxFileAsync("Discarded", "bye", id: "discard-1");

        // The list surface self-heals the cache row from the vault (the seed wrote the
        // file without a cache row — the Phase-5 handler shape).
        var list = await _rig.Service.ListInboxAsync();
        Assert.Contains(list, p => p.Id == proposalId);
        var row = await _rig.Repository.GetInboxAsync(proposalId);
        Assert.NotNull(row);
        var path = row!.VaultPath;

        var commitsBefore = await _rig.Vault.Git.CommitCountAsync();
        var discarded = await _rig.Service.DiscardAsync(proposalId);
        var commitsAfter = await _rig.Vault.Git.CommitCountAsync();

        Assert.True(discarded);
        Assert.Equal(1, commitsAfter - commitsBefore);
        Assert.False(File.Exists(_rig.Vault.Resolve(path)));
        Assert.Null(await _rig.Repository.GetInboxAsync(proposalId));
        Assert.Empty(Directory.GetFiles(Path.Combine(_rig.Root, "wiki", "inbox"), "*.md"));
    }

    [Fact]
    public async Task Discard_UnknownId_ReturnsFalse()
    {
        Assert.False(await _rig.Service.DiscardAsync("nope"));
    }

    // -- pending-not-searchable invariant (§6.7/§16) -------------------------------------------

    [Fact]
    public async Task PendingProposals_NeverInSearchOrContext()
    {
        await _rig.SeedInboxFileAsync("Pineapple pending", "pineapple in the inbox", id: "p-1");
        await _rig.SeedEntryAsync("Approved pineapple", "pineapple in the accepted wiki", context: true);

        // Search: only the accepted entry hits.
        var search = await _rig.Service.SearchAsync("pineapple", 50);
        Assert.Single(search.Hits);
        Assert.Equal("fts", search.SearchMode);

        // Context: the inbox proposal is NEVER assembled into {wiki_context}.
        var context = await _rig.Service.BuildContextAsync();
        Assert.NotNull(context);
        Assert.Contains("pineapple in the accepted wiki", context, StringComparison.Ordinal);
        Assert.DoesNotContain("pineapple in the inbox", context, StringComparison.Ordinal);
        Assert.DoesNotContain("Pineapple pending", context, StringComparison.Ordinal);
    }

    // -- inbox list self-heal (Phase-5 handler files have NO cache row) --------------------------

    [Fact]
    public async Task ListInbox_SeesVaultOnlyFiles_AndSelfHealsCacheRows()
    {
        // Two proposals written directly to the vault — no cache rows anywhere.
        var id1 = await _rig.SeedInboxFileAsync("One", null, id: "list-1");
        var id2 = await _rig.SeedInboxFileAsync("Two", null, id: "list-2");

        Assert.Null(await _rig.Repository.GetInboxAsync(id1)); // cache truly empty

        var list = await _rig.Service.ListInboxAsync();
        Assert.Contains(list, p => p.Id == id1 && p.Title == "One");
        Assert.Contains(list, p => p.Id == id2 && p.Title == "Two");

        // The scan self-healed the cache rows.
        Assert.NotNull(await _rig.Repository.GetInboxAsync(id1));
        Assert.NotNull(await _rig.Repository.GetInboxAsync(id2));
    }

    [Fact]
    public async Task GetInbox_DetailCarriesBodyAndProvenance()
    {
        var proposalId = await _rig.SeedInboxFileAsync(
            "Detail me", "detail body", source: "screenshot",
            id: "detail-1", sourceContext: "conversation conv-9", confidence: 1.0);

        var proposal = await _rig.Service.GetInboxWithBodyAsync(proposalId);

        Assert.NotNull(proposal);
        Assert.Equal("detail body", proposal!.Body);
        Assert.Equal("screenshot", proposal.Source);
        Assert.Equal("conversation conv-9", proposal.SourceContext);
        Assert.Equal(1.0, proposal.Confidence);
    }

    // -- prefix verification on the review paths --------------------------------------------------

    [Fact]
    public async Task Approve_WritesOnlyUnderWiki_InboxSourceGone()
    {
        // A proposal whose FILENAME lives under wiki/inbox can only ever move OUT of it:
        // MoveFromInboxAsync prefix-verifies both sides (EnsureInboxPath/EnsureAcceptedPath).
        var proposalId = await _rig.SeedInboxFileAsync("Move me", null, id: "move-1");
        var entry = await _rig.Service.ApproveAsync(proposalId, null);

        Assert.NotNull(entry);
        var acceptedDir = Path.Combine(_rig.Root, "wiki");
        var acceptedFile = Assert.Single(Directory.GetFiles(acceptedDir, "*.md", SearchOption.TopDirectoryOnly));
        Assert.StartsWith("wiki/", Path.GetRelativePath(_rig.Root, acceptedFile).Replace(Path.DirectorySeparatorChar, '/'),
            StringComparison.Ordinal);
    }
}
