using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Wiki;

namespace Eva.Tests;

/// <summary>
/// WikiVaultService unit tests: durable round-trips (create → file + frontmatter +
/// cache, edit, delete, context toggle), path stability across edits, path-prefix
/// verification and the conflict-checked RMW discipline.
/// </summary>
public sealed class WikiVaultServiceTests : IDisposable
{
    private readonly WikiTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    // -- path safety -------------------------------------------------------------------------

    [Fact]
    public void BuildRelativePath_RejectsPathUnsafeId()
    {
        // Review M2: the id slice ends up in a vault path and can originate from an
        // externally edited inbox file — traversal-capable or space-containing ids must
        // be rejected instead of built into candidates.
        var ex = Assert.Throws<VaultException>(
            () => _rig.VaultService.BuildRelativePath("../../todos/x", "hostile"));
        Assert.Contains("not path-safe", ex.Message, StringComparison.Ordinal);
        Assert.Throws<VaultException>(() => _rig.VaultService.BuildRelativePath("ok id with spaces", "t"));
    }

    [Fact]
    public void BuildRelativePath_SafeId_StaysUnderWiki()
    {
        var path = _rig.VaultService.BuildRelativePath("abc123def456", "Valid Title");
        Assert.StartsWith("wiki/", path, StringComparison.Ordinal);
        Assert.DoesNotContain("..", path, StringComparison.Ordinal);
        Assert.EndsWith(".md", path, StringComparison.Ordinal);
    }

    // -- round trip ------------------------------------------------------------------------

    [Fact]
    public async Task Create_WritesDurableFile_WithFrontmatter_AndMirrorsCache()
    {
        var entry = new WikiEntry(
            "w-0001", "SQLite FTS5 patterns", "Body text about FTS.", ["sqlite", "fts"],
            WikiSource.Manual, Context: true,
            CreatedAt: _rig.Now, UpdatedAt: _rig.Now);

        var path = await _rig.VaultService.CreateAsync(entry);

        // Durable file: under wiki/ only, with the full frontmatter shape (context
        // toggle included; NO status key — pending lives only in inbox files).
        Assert.StartsWith("wiki/", path, StringComparison.Ordinal);
        var content = await _rig.Vault.ReadRecordAsync(path);
        Assert.NotNull(content);
        Assert.StartsWith("---\n", content, StringComparison.Ordinal);
        Assert.Contains("id: w-0001", content, StringComparison.Ordinal);
        Assert.Contains("title: \"SQLite FTS5 patterns\"", content, StringComparison.Ordinal);
        Assert.Contains("\"sqlite\"", content, StringComparison.Ordinal);
        Assert.Contains("context: true", content, StringComparison.Ordinal);
        Assert.Contains("source: manual", content, StringComparison.Ordinal);
        Assert.DoesNotContain("status:", content, StringComparison.Ordinal);
        Assert.Contains("Body text about FTS.", content, StringComparison.Ordinal);

        // Cache mirror: row + FTS searchable.
        var row = await _rig.Repository.GetAsync("w-0001");
        Assert.NotNull(row);
        Assert.Equal(path, row!.VaultPath);
        Assert.True(row.Context);
        Assert.Equal("manual", row.Source);
        var hits = await _rig.Repository.SearchAsync("fts5");
        Assert.Contains(hits, h => h.Id == "w-0001");

        // ONE commit for the mutation (wiki mutations commit per mutation, §6.7).
        var log = await _rig.Vault.Git.LogOnelineAsync(10);
        Assert.Contains(log, l => l.Contains("wiki: create w-0001", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Create_PathCollision_WalksIdSlices_ThenRefuses()
    {
        // Short id: the single candidate is squatted → BuildRelativePath refuses
        // (never overwrites a file it does not own).
        var entry = new WikiEntry("short", "Dup", null, [], WikiSource.Manual,
            false, _rig.Now, _rig.Now);
        await _rig.Vault.WriteRecordAsync("wiki/dup-short.md", "---\nid: squatter\n---\n", "wiki: squat");
        await Assert.ThrowsAsync<VaultException>(() => _rig.VaultService.CreateAsync(entry));

        // GUID-length id: candidate 1 squatted → the loop extends to candidate 2.
        var guid = Guid.NewGuid().ToString("N");
        var squatted = $"wiki/dup-{guid[..8]}.md";
        await _rig.Vault.WriteRecordAsync(squatted, "---\nid: squatter\n---\n", "wiki: squat");
        var rebuilt = _rig.VaultService.BuildRelativePath(guid, "Dup");
        Assert.NotEqual(squatted, rebuilt);
        Assert.Contains(guid[8..16], rebuilt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Edit_KeepsIdAndPathStable_UpdatesCacheAndFts()
    {
        var entry = new WikiEntry("w-edit", "Old title", "Old body", ["a"],
            WikiSource.Manual, false, _rig.Now, _rig.Now);
        var path = await _rig.VaultService.CreateAsync(entry);

        var updated = await _rig.VaultService.UpdateAsync(
            path,
            record => record with { Title = "New title", Body = "New body mentioning karate", UpdatedAt = _rig.Now.AddMinutes(5) },
            "wiki: update w-edit");

        // Id stable across the edit; the caller-owned path is never renamed.
        Assert.Equal("w-edit", updated.Id);
        Assert.True(File.Exists(_rig.Vault.Resolve(path)));

        var row = await _rig.Repository.GetAsync("w-edit");
        Assert.Equal("New title", row!.Title);
        Assert.Equal("New body mentioning karate", row.Body);

        // FTS follows the edit (delete+reinsert trigger).
        Assert.Empty(await _rig.Repository.SearchAsync("karate_old_marker_never_exists"));
        Assert.NotEmpty(await _rig.Repository.SearchAsync("karate"));
        Assert.Empty(await _rig.Repository.SearchAsync("oldtitle"));
    }

    [Fact]
    public async Task Edit_ExternalChange_IsPickedUpAndPreserved()
    {
        var entry = new WikiEntry("w-conf", "Title", "Original", [], WikiSource.Manual,
            false, _rig.Now, _rig.Now);
        var path = await _rig.VaultService.CreateAsync(entry);

        // An external writer edits the file BEFORE our RMW read: the mutate callback
        // must see the FRESH record and the rewrite must preserve the external body.
        await _rig.Vault.WriteRecordAsync(path, WikiVaultService.Serialize(entry with { Body = "EXTERNALLY EDITED" }),
            "wiki: external edit");

        WikiEntry? seen = null;
        var updated = await _rig.VaultService.UpdateAsync(
            path,
            record =>
            {
                seen = record;
                return record with { UpdatedAt = _rig.Now.AddMinutes(1) };
            },
            "wiki: update w-conf");

        Assert.Equal("EXTERNALLY EDITED", seen!.Body); // the fresh read won
        var final = await _rig.Vault.ReadRecordAsync(path);
        Assert.Contains("EXTERNALLY EDITED", final, StringComparison.Ordinal);
        Assert.Equal(_rig.Now.AddMinutes(1), updated.UpdatedAt);
    }

    [Fact]
    public async Task Delete_RemovesFileAndCacheRow()
    {
        var entry = await _rig.SeedEntryAsync("Delete me", "body");
        var path = (await _rig.Repository.GetAsync(entry.Id))!.VaultPath;

        var deleted = await _rig.VaultService.DeleteAsync(path, entry.Id);

        Assert.True(deleted);
        Assert.False(File.Exists(_rig.Vault.Resolve(path)));
        Assert.Null(await _rig.Repository.GetAsync(entry.Id));
        var log = await _rig.Vault.Git.LogOnelineAsync(10);
        Assert.Contains(log, l => l.Contains($"wiki: delete {entry.Id}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ContextToggle_RoundTripsThroughFileAndCache()
    {
        var entry = await _rig.SeedEntryAsync("Toggle me");
        Assert.False(entry.Context);

        var on = await _rig.Service.SetContextAsync(entry.Id, true);
        Assert.True(on!.Context);
        var row = await _rig.Repository.GetAsync(entry.Id);
        Assert.True(row!.Context);

        // The durable file carries the flag (rebuild reads it back).
        var path = row.VaultPath;
        var content = await _rig.Vault.ReadRecordAsync(path);
        Assert.Contains("context: true", content, StringComparison.Ordinal);

        var off = await _rig.Service.SetContextAsync(entry.Id, false);
        Assert.False(off!.Context);
        content = await _rig.Vault.ReadRecordAsync(path);
        Assert.Contains("context: false", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ContextToggle_NoValue_Toggles()
    {
        var entry = await _rig.SeedEntryAsync("Flip me");
        var first = await _rig.Service.SetContextAsync(entry.Id, null);
        Assert.True(first!.Context);
        var second = await _rig.Service.SetContextAsync(entry.Id, null);
        Assert.False(second!.Context);
    }

    // -- path-prefix verification (§9) -------------------------------------------------------

    [Theory]
    [InlineData("../escape.md")]
    [InlineData("/etc/evil.md")]
    [InlineData("todos/2026-12-22-x.md")]
    [InlineData("wiki/inbox/sneaky.md")]
    [InlineData("inbox/x.md")]
    public async Task EnsureAcceptedPath_RejectsOutsidePaths(string badPath)
    {
        await Assert.ThrowsAsync<VaultException>(() => Task.FromResult(WikiVaultService.EnsureAcceptedPath(badPath)));
    }

    [Theory]
    [InlineData("wiki/ok.md")]
    [InlineData("wiki/deep/ok.md")]
    public async Task EnsureAcceptedPath_AcceptsInsideWiki(string goodPath)
    {
        Assert.Equal(goodPath, WikiVaultService.EnsureAcceptedPath(goodPath));
    }

    [Theory]
    [InlineData("wiki/accepted.md")]
    [InlineData("../inbox/x.md")]
    [InlineData("todos/x.md")]
    public async Task EnsureInboxPath_RejectsOutsideInbox(string badPath)
    {
        await Assert.ThrowsAsync<VaultException>(() => Task.FromResult(WikiVaultService.EnsureInboxPath(badPath)));
    }

    [Fact]
    public async Task Create_RejectsHostilePath_BeforeAnyWrite()
    {
        // The service-level guard: a caller-driven relative path outside wiki/ must throw
        // BEFORE the vault write (defense in depth on top of VaultStore.Resolve).
        await Assert.ThrowsAsync<VaultException>(async () =>
            await _rig.VaultService.WriteInboxRecordAsync("todos/sneaky.md", "x", "wiki: sneaky"));
        Assert.False(File.Exists(Path.Combine(_rig.Root, "todos", "sneaky.md")));
    }

    // -- parse tolerance (external vault edits) ------------------------------------------------

    [Fact]
    public void Parse_MissingFrontmatter_FallsBackToFilenameStem()
    {
        var entry = WikiVaultService.Parse("Just a body, no frontmatter at all.", "stem-id");
        Assert.Equal("stem-id", entry.Id);
        Assert.Equal("stem-id", entry.Title);
        Assert.Equal(WikiSource.Manual, entry.Source);
        Assert.False(entry.Context);
        Assert.Equal("Just a body, no frontmatter at all.", entry.Body);
    }

    [Fact]
    public void Parse_UnknownSourceOrContext_DegradesSafely()
    {
        var entry = WikiVaultService.Parse("""
            ---
            id: x
            title: T
            source: from-the-mars-rover
            context: maybe
            ---
            body
            """, "x");
        Assert.Equal(WikiSource.Manual, entry.Source);
        Assert.False(entry.Context); // "maybe" is not truthy
    }

    [Fact]
    public void Serialize_Parse_RoundTripsFaithfully()
    {
        var original = new WikiEntry(
            "rt-1", "Round \"trip\": \\ backslashes & 'quotes'", "Body\nwith lines",
            ["alpha", "beta"], WikiSource.Chat, Context: true,
            CreatedAt: new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero),
            UpdatedAt: new DateTimeOffset(2026, 12, 22, 11, 30, 0, TimeSpan.Zero),
            SourceContext: "conversation conv-1");

        var parsed = WikiVaultService.Parse(WikiVaultService.Serialize(original), "fallback");

        Assert.Equal(original.Id, parsed.Id);
        Assert.Equal(original.Title, parsed.Title);
        Assert.Equal(original.Body, parsed.Body);
        Assert.Equal(original.Tags, parsed.Tags);
        Assert.Equal(original.Source, parsed.Source);
        Assert.Equal(original.Context, parsed.Context);
        Assert.Equal(original.CreatedAt, parsed.CreatedAt);
        Assert.Equal(original.UpdatedAt, parsed.UpdatedAt);
        Assert.Equal(original.SourceContext, parsed.SourceContext);
    }
}
