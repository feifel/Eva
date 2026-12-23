using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Eva.Backend.Api;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Wiki;
using Microsoft.Extensions.DependencyInjection;

namespace Eva.Tests;

/// <summary>
/// The wiki API surface through the real host (shared hermetic <see cref="EvaApiFactory"/>,
/// collection "eva-api"): accepted-entry CRUD, the inbox review gate (list/detail/
/// approve/discard), FTS search, the chat-context toggle, the render endpoint's
/// server-side {wiki_context} fill and the <c>wiki-updated</c> SSE events (§5.5 tab 4,
/// §6.7). The host is shared with other collection members — every assertion is
/// id-scoped.
/// </summary>
[Collection("eva-api")]
public sealed class WikiApiTests : IDisposable
{
    private readonly HttpClient _client;
    private readonly EvaApiFactory _factory;

    public WikiApiTests(EvaApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    public void Dispose() { }

    private WikiService Wiki => _factory.Services.GetRequiredService<WikiService>();
    private VaultStore Vault => _factory.Services.GetRequiredService<VaultStore>();

    private async Task<WikiEntryDto> CreateViaApiAsync(
        string title, string? body = null, string[]? tags = null, string? source = null)
    {
        var response = await _client.PostAsJsonAsync("/api/wiki",
            new { title, body, tags, source });
        response.EnsureSuccessStatusCode();
        var dto = await response.Content.ReadFromJsonAsync<WikiEntryDto>();
        Assert.NotNull(dto);
        return dto!;
    }

    /// <summary>Writes a PENDING inbox proposal directly into the vault (no cache row —
    /// the Phase-5 handler shape), returning the proposal id. The id is written into the
    /// frontmatter so the review endpoints address it consistently.</summary>
    private async Task<string> SeedInboxViaVaultAsync(string title, string? body = null)
    {
        var id = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var path = WikiInboxFile.BuildPath(id, title, now, Vault.RootPath);
        await Vault.WriteRecordAsync(path,
            WikiInboxFile.Serialize(id, title, ["seeded"], "chat", body ?? "seeded body", now),
            "wiki: inbox proposal (test seed)");
        return id;
    }

    // -- accepted entries: create / read -----------------------------------------------------------

    [Fact]
    public async Task PostWiki_Creates201_Location_DurableFileCommitted_CacheMirrored()
    {
        var baseline = await Vault.Git.CommitCountAsync();

        var response = await _client.PostAsJsonAsync("/api/wiki", new
        {
            title = "API test: SQLite WAL",
            body = "Write-ahead logging survives crashes.",
            tags = new[] { "sqlite" },
            source = "manual",
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var dto = await response.Content.ReadFromJsonAsync<WikiEntryDto>();
        Assert.NotNull(dto);
        Assert.Equal("/api/wiki/" + dto!.Id, response.Headers.Location?.ToString());
        Assert.Equal("API test: SQLite WAL", dto.Title);
        Assert.Equal("manual", dto.Source);
        Assert.False(dto.Context);
        Assert.NotNull(dto.Hash); // the optimistic-concurrency token ships with every read

        // Durable: one commit per wiki mutation (§6.7 "Todos/Wiki: on save") + file under wiki/.
        Assert.Equal(baseline + 1, await Vault.Git.CommitCountAsync());
        var files = Directory.GetFiles(Path.Combine(Vault.RootPath, "wiki"), "*.md", SearchOption.TopDirectoryOnly);
        Assert.Contains(files, f => File.ReadAllText(f).Contains($"id: {dto.Id}", StringComparison.Ordinal));

        // Cache mirror agrees (GET /api/wiki/{id} reads it back).
        var fetched = await _client.GetAsync($"/api/wiki/{dto.Id}");
        Assert.Equal(HttpStatusCode.OK, fetched.StatusCode);
        var round = await fetched.Content.ReadFromJsonAsync<WikiEntryDto>();
        Assert.Equal(dto.Id, round!.Id);
        Assert.Equal("Write-ahead logging survives crashes.", round.Body);
    }

    [Fact]
    public async Task PostWiki_InvalidSource_400_EmptyTitle_400_ErrorShape()
    {
        var badSource = await _client.PostAsJsonAsync("/api/wiki", new { title = "x", source = "carrier-pigeon" });
        Assert.Equal(HttpStatusCode.BadRequest, badSource.StatusCode);
        using (var doc = JsonDocument.Parse(await badSource.Content.ReadAsStringAsync()))
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("error").GetString()));

        var noTitle = await _client.PostAsJsonAsync("/api/wiki", new { title = "   " });
        Assert.Equal(HttpStatusCode.BadRequest, noTitle.StatusCode);
        using var doc2 = JsonDocument.Parse(await noTitle.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrWhiteSpace(doc2.RootElement.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task GetWiki_UnknownId_404_ErrorShape()
    {
        var response = await _client.GetAsync("/api/wiki/does-not-exist-" + Guid.NewGuid().ToString("N")[..8]);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task GetWiki_List_FiltersTag_Sort_EmptyParamsAreAbsent_UnknownSort400()
    {
        var tag = "apitest-" + Guid.NewGuid().ToString("N")[..8];
        await CreateViaApiAsync("Alpha api", "a", [tag]);
        await CreateViaApiAsync("Beta api", "b");

        // Empty/whitespace params = unfiltered (Phase-4 rule — never 400 on those).
        var empty = await _client.GetAsync("/api/wiki?tag=&q=&sort=");
        Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
        var all = await empty.Content.ReadFromJsonAsync<List<WikiEntryDto>>();
        Assert.NotNull(all);
        Assert.Contains(all!, e => e.Title == "Alpha api");
        Assert.Contains(all!, e => e.Title == "Beta api");

        var tagged = await _client.GetAsync($"/api/wiki?tag={tag}");
        var taggedList = await tagged.Content.ReadFromJsonAsync<List<WikiEntryDto>>();
        Assert.Contains(taggedList!, e => e.Title == "Alpha api");
        Assert.DoesNotContain(taggedList!, e => e.Title == "Beta api");

        var byTitle = await _client.GetAsync("/api/wiki?sort=title");
        Assert.Equal(HttpStatusCode.OK, byTitle.StatusCode);

        var badSort = await _client.GetAsync("/api/wiki?sort=random");
        Assert.Equal(HttpStatusCode.BadRequest, badSort.StatusCode);
        using var doc = JsonDocument.Parse(await badSort.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("error").GetString()));
    }

    // -- accepted entries: patch / context / delete --------------------------------------------------

    [Fact]
    public async Task PatchWiki_Updates200_ExpectedHashMismatch_409()
    {
        var dto = await CreateViaApiAsync("Patch me", "original");

        // Wrong token → 409 (optimistic concurrency, never a stale clobber).
        var conflict = await _client.PatchAsJsonAsync($"/api/wiki/{dto.Id}",
            new { title = "Patch me v2", expectedHash = "0000000000000000" });
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using (var doc = JsonDocument.Parse(await conflict.Content.ReadAsStringAsync()))
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("error").GetString()));

        // Correct token → 200 with the new hash.
        var ok = await _client.PatchAsJsonAsync($"/api/wiki/{dto.Id}",
            new { title = "Patch me v2", body = "edited body", expectedHash = dto.Hash });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var updated = await ok.Content.ReadFromJsonAsync<WikiEntryDto>();
        Assert.Equal("Patch me v2", updated!.Title);
        Assert.Equal("edited body", updated.Body);
        Assert.NotNull(updated.Hash);
        Assert.NotEqual(dto.Hash, updated.Hash);

        // Empty title → 400.
        var empty = await _client.PatchAsJsonAsync($"/api/wiki/{dto.Id}", new { title = "  " });
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);

        // Unknown id → 404.
        var missing = await _client.PatchAsJsonAsync("/api/wiki/nope-" + Guid.NewGuid().ToString("N")[..8],
            new { title = "x" });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task ContextToggle_NoBodyToggles_ExplicitValueSets()
    {
        var dto = await CreateViaApiAsync("Context toggle me");

        var flip1 = await _client.PostAsync($"/api/wiki/{dto.Id}/context", null);
        Assert.Equal(HttpStatusCode.OK, flip1.StatusCode);
        Assert.True((await flip1.Content.ReadFromJsonAsync<WikiEntryDto>())!.Context);

        var flip2 = await _client.PostAsync($"/api/wiki/{dto.Id}/context", null);
        Assert.False((await flip2.Content.ReadFromJsonAsync<WikiEntryDto>())!.Context);

        var set = await _client.PostAsJsonAsync($"/api/wiki/{dto.Id}/context", new { context = true });
        Assert.True((await set.Content.ReadFromJsonAsync<WikiEntryDto>())!.Context);

        var missing = await _client.PostAsync("/api/wiki/nope-" + Guid.NewGuid().ToString("N")[..8] + "/context", null);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task DeleteWiki_204_Then404_Unknown404()
    {
        var dto = await CreateViaApiAsync("Delete me via API");

        var deleted = await _client.DeleteAsync($"/api/wiki/{dto.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        var gone = await _client.GetAsync($"/api/wiki/{dto.Id}");
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);

        var missing = await _client.DeleteAsync("/api/wiki/nope-" + Guid.NewGuid().ToString("N")[..8]);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    // -- search -------------------------------------------------------------------------------------

    [Fact]
    public async Task Search_HitsAcceptedOnly_ModeFts_EmptyQueryEmptyResults()
    {
        var marker = "wikisearch" + Guid.NewGuid().ToString("N")[..8];
        await CreateViaApiAsync("Searchable api entry", $"Body about {marker}.");

        var response = await _client.GetAsync($"/api/wiki/search?q={marker}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<WikiSearchResponseDto>();
        Assert.Equal("fts", result!.SearchMode);
        Assert.Contains(result.Hits, h => h.Title == "Searchable api entry");
        Assert.NotEmpty(result.Hits[0].Snippet);

        // Empty/whitespace query → empty results, still 200 (Phase-4 rule).
        var empty = await _client.GetAsync("/api/wiki/search?q=");
        Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
        Assert.Empty((await empty.Content.ReadFromJsonAsync<WikiSearchResponseDto>())!.Hits);

        // Hostile query never 500s (sanitizer + LIKE degrade).
        var hostile = await _client.GetAsync("/api/wiki/search?q=%22AND%20NEAR(1)");
        Assert.Equal(HttpStatusCode.OK, hostile.StatusCode);
    }

    // -- inbox review gate ----------------------------------------------------------------------------

    [Fact]
    public async Task Inbox_ListSelfHeals_VaultOnlyFiles_DetailCarriesBody()
    {
        var id = await SeedInboxViaVaultAsync("Inbox via API " + Guid.NewGuid().ToString("N")[..6], "the proposal body");

        var list = await _client.GetAsync("/api/wiki/inbox");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var proposals = await list.Content.ReadFromJsonAsync<List<WikiInboxDto>>();
        Assert.Contains(proposals!, p => p.Id == id);

        var detail = await _client.GetAsync($"/api/wiki/inbox/{id}");
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        var proposal = await detail.Content.ReadFromJsonAsync<WikiInboxDetailDto>();
        Assert.Equal("the proposal body", proposal!.Body);
        Assert.Equal("chat", proposal.Source);

        var missing = await _client.GetAsync("/api/wiki/inbox/nope-" + Guid.NewGuid().ToString("N")[..8]);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Approve_MovesToAccepted_SearchableNow_200_Unknown404()
    {
        var marker = "wikiapprove" + Guid.NewGuid().ToString("N")[..8];
        var id = await SeedInboxViaVaultAsync($"Approve via API {marker}", $"Body with {marker}.");

        // Pending: NOT in the accepted list, NOT searchable.
        var beforeList = await _client.GetAsync("/api/wiki");
        Assert.DoesNotContain((await beforeList.Content.ReadFromJsonAsync<List<WikiEntryDto>>())!,
            e => e.Id == id);
        var beforeSearch = await _client.GetAsync($"/api/wiki/search?q={marker}");
        Assert.Empty((await beforeSearch.Content.ReadFromJsonAsync<WikiSearchResponseDto>())!.Hits);

        var response = await _client.PostAsync($"/api/wiki/inbox/{id}/approve", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var entry = await response.Content.ReadFromJsonAsync<WikiEntryDto>();
        Assert.Equal(id, entry!.Id); // id stable across the move
        Assert.False(entry.Context); // approved entries start OUT of chat context

        // Accepted now: listed + searchable; inbox gone.
        var afterList = await _client.GetAsync("/api/wiki");
        Assert.Contains((await afterList.Content.ReadFromJsonAsync<List<WikiEntryDto>>())!, e => e.Id == id);
        var afterSearch = await _client.GetAsync($"/api/wiki/search?q={marker}");
        Assert.NotEmpty((await afterSearch.Content.ReadFromJsonAsync<WikiSearchResponseDto>())!.Hits);
        Assert.Equal(HttpStatusCode.NotFound,
            (await _client.GetAsync($"/api/wiki/inbox/{id}")).StatusCode);

        var missing = await _client.PostAsync("/api/wiki/inbox/nope-" + Guid.NewGuid().ToString("N")[..8] + "/approve", null);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Approve_WithOverrides_UsesThem()
    {
        var id = await SeedInboxViaVaultAsync("Raw approve title", "raw body");

        var response = await _client.PostAsJsonAsync($"/api/wiki/inbox/{id}/approve", new
        {
            title = "Polished approve title",
            body = "Polished body.",
            tags = new[] { "polished" },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var entry = await response.Content.ReadFromJsonAsync<WikiEntryDto>();
        Assert.Equal("Polished approve title", entry!.Title);
        Assert.Equal("Polished body.", entry.Body);
        Assert.Contains("polished", entry.Tags);
    }

    [Fact]
    public async Task Discard_204_Then404_Unknown404()
    {
        var id = await SeedInboxViaVaultAsync("Discard via API");

        var discarded = await _client.PostAsync($"/api/wiki/inbox/{id}/discard", null);
        Assert.Equal(HttpStatusCode.NoContent, discarded.StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/wiki/inbox/{id}")).StatusCode);

        var missing = await _client.PostAsync("/api/wiki/inbox/nope-" + Guid.NewGuid().ToString("N")[..8] + "/discard", null);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    // -- SSE events ------------------------------------------------------------------------------------

    [Fact]
    public async Task WikiUpdated_SSE_Kinds_Create_Approve_Discard()
    {
        var hub = _factory.Services.GetRequiredService<EvaEventHub>();
        var channel = hub.Subscribe();
        try
        {
            // create
            var dto = await CreateViaApiAsync("SSE wiki " + Guid.NewGuid().ToString("N")[..6]);
            var created = await WaitForWikiEventAsync(channel, dto.Id, "created", TimeSpan.FromSeconds(5));

            // approve
            var inboxId = await SeedInboxViaVaultAsync("SSE approve");
            (await _client.PostAsync($"/api/wiki/inbox/{inboxId}/approve", null)).EnsureSuccessStatusCode();
            await WaitForWikiEventAsync(channel, inboxId, "inbox_approved", TimeSpan.FromSeconds(5));

            // discard
            var discardId = await SeedInboxViaVaultAsync("SSE discard");
            (await _client.PostAsync($"/api/wiki/inbox/{discardId}/discard", null)).EnsureSuccessStatusCode();
            await WaitForWikiEventAsync(channel, discardId, "inbox_discarded", TimeSpan.FromSeconds(5));
        }
        finally
        {
            hub.Unsubscribe(channel);
        }
    }

    private static async Task<JsonElement> WaitForWikiEventAsync(
        System.Threading.Channels.Channel<string> channel, string id, string kind, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            while (channel.Reader.TryRead(out var frame))
            {
                using var doc = JsonDocument.Parse(frame);
                if (doc.RootElement.GetProperty("type").GetString() == "wiki-updated" &&
                    doc.RootElement.GetProperty("payload").GetProperty("id").GetString() == id &&
                    doc.RootElement.GetProperty("payload").GetProperty("kind").GetString() == kind)
                    return doc.RootElement.Clone();
            }
            await Task.Delay(25);
        }
        throw new TimeoutException($"no '{kind}' wiki-updated frame for '{id}' within {timeout.TotalSeconds:0.#} s");
    }

    // -- render endpoint: server-side {wiki_context} fill ----------------------------------------------

    [Fact]
    public async Task RenderEndpoint_FillsWikiContext_FromToggledEntries_WhenClientOmitsIt()
    {
        var marker = "wikrender" + Guid.NewGuid().ToString("N")[..8];
        var dto = await CreateViaApiAsync("Render context entry", $"Grounding about {marker}.");
        (await _client.PostAsJsonAsync($"/api/wiki/{dto.Id}/context", new { context = true }))
            .EnsureSuccessStatusCode();

        // The seeded "wiki-entry" template body contains {wiki_context}.
        var response = await _client.PostAsJsonAsync("/api/templates/wiki-entry/render",
            new { prompt = "render test" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<TemplateRenderResultDto>();
        Assert.Contains(marker, result!.Body, StringComparison.Ordinal);

        // An explicit client value wins over the server fill.
        var explicitCtx = await _client.PostAsJsonAsync("/api/templates/wiki-entry/render",
            new { prompt = "render test", wikiContext = "CLIENT-SUPPLIED CONTEXT" });
        var explicitResult = await explicitCtx.Content.ReadFromJsonAsync<TemplateRenderResultDto>();
        Assert.Contains("CLIENT-SUPPLIED CONTEXT", explicitResult!.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(marker, explicitResult.Body, StringComparison.Ordinal);
    }
}
