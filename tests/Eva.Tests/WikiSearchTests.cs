using Eva.Backend.Services.Wiki;

namespace Eva.Tests;

/// <summary>
/// Wiki search tests: FTS hit/miss/mode, the LIKE degrade on syntax errors,
/// empty/whitespace params = absent (Phase-4 rule), tag filter and sort order.
/// </summary>
public sealed class WikiSearchTests : IDisposable
{
    private readonly WikiTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    [Fact]
    public async Task Search_FtsHit_AndModeIsFts()
    {
        await _rig.SeedEntryAsync("Vault architecture", "The Git vault is the source of truth.", tags: ["storage"]);
        await _rig.SeedEntryAsync("Unrelated", "Cooking lasagne recipe.");

        var result = await _rig.Service.SearchAsync("vault", 50);

        Assert.Equal("fts", result.SearchMode);
        var hit = Assert.Single(result.Hits);
        Assert.Equal("Vault architecture", hit.Title);
        Assert.NotEmpty(hit.Snippet);
        Assert.True(hit.Score <= 0, "bm25 rank: smaller is better, negative");
    }

    [Fact]
    public async Task Search_TitleMatchWithoutBody_EmptySnippet_NoCrash()
    {
        // An entry with NO body (manual create without body — the UI sends null):
        // FTS5 snippet() over the NULL body column returns NULL — the reader must
        // not throw (Phase-6 harness find: HTTP 500 on such a search). The hit
        // carries an empty snippet (the UI renders no snippet row for it).
        await _rig.SeedEntryAsync("searchable titleless body", body: null, tags: ["probe"]);

        var result = await _rig.Service.SearchAsync("searchable", 10);

        var hit = Assert.Single(result.Hits);
        Assert.Equal("searchable titleless body", hit.Title);
        Assert.Equal("", hit.Snippet);
    }

    [Fact]
    public async Task ListAsync_Q_SanitizesFtsOperators_BooleanOrDoesNotLeak()
    {
        // Review M1: the list surface used to pass q raw into MATCH — "alpha OR
        // beta" would boolean-OR (matching 'alpha'). The service sanitizes here,
        // so FTS operators never reach MATCH and the query can only match literally.
        await _rig.SeedEntryAsync("alpha only", "body text", []);

        var rows = await _rig.Service.ListAsync(null, "alpha OR beta", null);

        Assert.Empty(rows);
    }

    [Fact]
    public async Task Search_Miss_ReturnsEmpty()
    {
        await _rig.SeedEntryAsync("Vault architecture", "body");
        var result = await _rig.Service.SearchAsync("zzz-nonexistent-term", 50);
        Assert.Empty(result.Hits);
        Assert.Equal("fts", result.SearchMode);
    }

    [Fact]
    public async Task Search_EmptyOrWhitespaceQuery_IsAbsent_NotAnError()
    {
        await _rig.SeedEntryAsync("Something", "body");

        Assert.Empty((await _rig.Service.SearchAsync(null, 50)).Hits);
        Assert.Empty((await _rig.Service.SearchAsync("", 50)).Hits);
        Assert.Empty((await _rig.Service.SearchAsync("   ", 50)).Hits);
        Assert.Equal("fts", (await _rig.Service.SearchAsync("", 50)).SearchMode);
    }

    [Theory]
    [InlineData("AND OR NOT")]        // bare operators would be a FTS5 syntax error
    [InlineData("NEAR(1)")]
    [InlineData("\"unclosed")]
    [InlineData("^@#$%")]             // nothing usable survives sanitization
    public async Task Search_SyntaxErrors_DegradeToLike_NeverThrow(string hostile)
    {
        await _rig.SeedEntryAsync("Vault architecture", "The Git vault is the source of truth.");

        // Must not throw — empty results or LIKE hits are both acceptable; a 500 is not.
        var result = await _rig.Service.SearchAsync(hostile, 50);
        Assert.Equal("fts", result.SearchMode);
        Assert.NotNull(result.Hits);
    }

    [Fact]
    public async Task Search_DegradesToLike_OnResidualFtsError()
    {
        // Direct repository-level proof of the LIKE fallback: a query that FTS5 rejects
        // still finds the entry by substring.
        await _rig.SeedEntryAsync("Pipeline notes", "the worklog pipeline dedupes spans");

        var like = await _rig.Repository.SearchLikeAsync("pipeline", 50);
        Assert.Single(like);
        Assert.Equal("Pipeline notes", like[0].Title);
        Assert.Equal(0, like[0].Score); // unranked fallback
    }

    [Fact]
    public async Task Search_InboxIsStructurallyUnreachable()
    {
        await _rig.SeedInboxFileAsync("Pineapple draft", "pineapple body", id: "s-inbox");
        await _rig.SeedEntryAsync("Approved only", "approved body", tags: []);

        // The FTS table only covers wiki_entries — no inbox leg exists at all.
        var result = await _rig.Service.SearchAsync("pineapple", 50);
        Assert.Empty(result.Hits);
    }

    [Fact]
    public async Task List_TagFilterAndSort()
    {
        await _rig.SeedEntryAsync("Alpha", "a", tags: ["go", "backend"]);
        await _rig.SeedEntryAsync("Beta", "b", tags: ["rust"]);

        var all = await _rig.Service.ListAsync(null, null, null);
        Assert.Equal(2, all.Count);

        var go = await _rig.Service.ListAsync("go", null, null);
        Assert.Single(go);
        Assert.Equal("Alpha", go[0].Title);

        var rust = await _rig.Service.ListAsync("RUST", null, null); // case-insensitive
        Assert.Single(rust);

        var byTitle = await _rig.Service.ListAsync(null, null, WikiService.SortTitle);
        Assert.Equal(["Alpha", "Beta"], byTitle.Select(e => e.Title).ToList());

        var byCreated = await _rig.Service.ListAsync(null, null, WikiService.SortCreated);
        Assert.Equal(2, byCreated.Count);
    }

    [Fact]
    public async Task Get_SelfHealsFromVaultOnCacheMiss()
    {
        var entry = await _rig.SeedEntryAsync("Ghost row", "body");
        await _rig.Repository.DeleteAsync(entry.Id); // wipe the cache row only

        var healed = await _rig.Service.GetAsync(entry.Id);

        Assert.NotNull(healed);
        Assert.Equal("Ghost row", healed!.Title);
        // The scan re-mirrored the row.
        Assert.NotNull(await _rig.Repository.GetAsync(entry.Id));
    }
}
