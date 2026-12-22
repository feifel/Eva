using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Todos;

namespace Eva.Tests;

/// <summary>
/// Durable todo persistence (§6.7/§6.8): one Markdown + YAML frontmatter file per todo
/// under <c>todos/</c>, vault-first writes, one commit per mutation, conflict-checked
/// RMW (external changes are preserved, never clobbered) and the rule "a cache failure
/// never invalidates the vault".
/// </summary>
public sealed class TodoVaultServiceTests : IDisposable
{
    private readonly TodoTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private TodoRecord Record(
        string? id = null, string title = "Buy milk", string? body = null,
        TodoStatus status = TodoStatus.Open, string? due = null,
        TodoSource source = TodoSource.Manual, string? project = null,
        TodoAttachment? attachment = null,
        IReadOnlyList<TodoActionRecord>? actions = null) =>
        new(id ?? Guid.NewGuid().ToString("N"), title, body, status, due, source, project,
            _rig.Now, _rig.Now, attachment, actions ?? []);

    // -- create: file layout + commit discipline -----------------------------------------------

    [Fact]
    public async Task Create_WritesMarkdownFile_WithFrontmatterBody_CommitsOnce()
    {
        // Pin the clock so the file name and timestamps are deterministic.
        _rig.Now = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
        var baseline = await _rig.Vault.Git.CommitCountAsync();
        var record = Record(title: "Buy milk", body: "Oat milk, on the way home.",
            due: "2026-12-25", project: "Eva", source: TodoSource.Voice);

        var path = await _rig.VaultService.CreateAsync(record);

        // File layout: todos/<yyyy-MM-dd>-<slug>-<shortid>.md (date = created, UTC).
        Assert.StartsWith("todos/", path, StringComparison.Ordinal);
        Assert.Contains("2026-12-20", Path.GetFileName(path), StringComparison.Ordinal);
        Assert.Contains("buy-milk", Path.GetFileName(path), StringComparison.Ordinal);
        Assert.EndsWith($"-{record.Id[..8]}.md", path, StringComparison.Ordinal);
        Assert.True(File.Exists(_rig.Vault.Resolve(path)));

        var text = await File.ReadAllTextAsync(_rig.Vault.Resolve(path));
        var (fields, body) = Frontmatter.Parse(text);
        Assert.Equal(record.Id, Frontmatter.Get(fields, "id"));
        Assert.Equal("Buy milk", Frontmatter.Get(fields, "title"));
        Assert.Equal("open", Frontmatter.Get(fields, "status"));
        Assert.Equal("2026-12-25", Frontmatter.Get(fields, "due"));
        Assert.Equal("voice", Frontmatter.Get(fields, "source"));
        Assert.Equal("Eva", Frontmatter.Get(fields, "project"));
        Assert.Equal("Oat milk, on the way home.", body);

        // One commit per mutation (§6.7: todos commit on save) — the vault bootstrap
        // commit is already in the baseline, so exactly one NEW commit.
        Assert.Equal(baseline + 1, await _rig.Vault.Git.CommitCountAsync());

        // …and the cache mirror holds the row.
        var row = await _rig.Repository.GetAsync(record.Id);
        Assert.NotNull(row);
        Assert.Equal(path, row!.VaultPath);
        Assert.Equal("voice", row.Source);
        Assert.Equal("Eva", row.Project);
    }

    [Fact]
    public async Task Create_EmptyBody_OmitsBodyFromTheFile()
    {
        var path = await _rig.VaultService.CreateAsync(Record(body: null));
        var text = await File.ReadAllTextAsync(_rig.Vault.Resolve(path));
        Assert.EndsWith("---\n", text, StringComparison.Ordinal); // frontmatter closes the file
        var parsed = TodoVaultService.Parse(text, "stem");
        Assert.Null(parsed.Body);
    }

    [Fact]
    public async Task Record_RoundTrips_FileFrontmatterAndCacheRow()
    {
        var action = new TodoActionRecord(
            "a1", "jira.create_issue", "Create Jira ticket", "Draft body", "context: EVT-123",
            TodoActionStatus.Pending, _rig.Now, null, null, null, "conv-1");
        var record = Record(
            title: "Ship the release",
            body: "Notes with **markdown**.",
            due: "2026-12-31",
            project: "Eva",
            attachment: new TodoAttachment("image", "image/png", 12345, "screenshot.png"),
            actions: [action]);

        var path = await _rig.VaultService.CreateAsync(record);

        // File → record round-trip (the durable file is the source of truth).
        var text = await File.ReadAllTextAsync(_rig.Vault.Resolve(path));
        var parsed = TodoVaultService.Parse(text, Path.GetFileNameWithoutExtension(path));
        Assert.Equal(record.Id, parsed.Id);
        Assert.Equal(record.Title, parsed.Title);
        Assert.Equal(record.Body, parsed.Body);
        Assert.Equal(record.Status, parsed.Status);
        Assert.Equal(record.Due, parsed.Due);
        Assert.Equal(record.Source, parsed.Source);
        Assert.Equal(record.Project, parsed.Project);
        Assert.Equal(record.CreatedAt, parsed.CreatedAt);
        Assert.Equal(record.UpdatedAt, parsed.UpdatedAt);
        Assert.Equal(record.Attachment, parsed.Attachment);
        var roundTripped = Assert.Single(parsed.Actions);
        Assert.Equal(action.Id, roundTripped.Id);
        Assert.Equal(action.HandlerId, roundTripped.HandlerId);
        Assert.Equal(action.Title, roundTripped.Title);
        Assert.Equal(action.Body, roundTripped.Body);
        Assert.Equal(action.Context, roundTripped.Context);
        Assert.Equal(action.Status, roundTripped.Status);
        Assert.Equal(action.CreatedAt, roundTripped.CreatedAt);
        Assert.Equal(action.ConversationId, roundTripped.ConversationId);

        // Cache row → record round-trip (the mirror agrees with the vault).
        var row = await _rig.Repository.GetAsync(record.Id);
        Assert.NotNull(row);
        Assert.Equal(record.Title, row!.Title);
        Assert.Equal(record.Body, row.Body);
        Assert.Equal("image", row.AttachmentKind);
        Assert.Equal("image/png", row.AttachmentMimeType);
        Assert.Equal(12345, row.AttachmentSizeBytes);
        Assert.Equal("screenshot.png", row.AttachmentName);

        var actions = await _rig.Repository.GetActionsAsync(record.Id);
        var actionRow = Assert.Single(actions);
        Assert.Equal(action.Id, actionRow.Id);
        Assert.Equal("jira.create_issue", actionRow.HandlerId);
        Assert.Equal("pending", actionRow.Status);
        Assert.Equal("conv-1", actionRow.ConversationId);
    }

    [Fact]
    public async Task QuotedFields_SurviveSpecialCharacters_RoundTrip()
    {
        // Titles/projects/attachment names are arbitrary user text: quotes, backslashes,
        // colons, hashes and unicode must survive the frontmatter round-trip exactly.
        var nasty = """He said "no" — C:\\path\\to — 12:30 #1 café ☕""";
        var path = await _rig.VaultService.CreateAsync(Record(title: nasty, project: nasty));

        var text = await File.ReadAllTextAsync(_rig.Vault.Resolve(path));
        var parsed = TodoVaultService.Parse(text, "stem");
        Assert.Equal(nasty, parsed.Title);
        Assert.Equal(nasty, parsed.Project);
    }

    [Fact]
    public void Slugify_SanitizesTitles()
    {
        Assert.Equal("buy-milk", TodoVaultService.Slugify("Buy Milk"));
        Assert.Equal("fix-bug-42-now", TodoVaultService.Slugify("Fix BUG: #42 — NOW!!"));
        Assert.Equal("todo", TodoVaultService.Slugify(""));
        Assert.Equal("todo", TodoVaultService.Slugify("!!! ???"));
        Assert.Equal("caf", TodoVaultService.Slugify("Café")); // non-ASCII → separator, trimmed
        var longTitle = new string('a', 200);
        Assert.Equal(48, TodoVaultService.Slugify(longTitle).Length);
    }

    [Fact]
    public async Task BuildRelativePath_IsCollisionFree()
    {
        // Same date + same slug + different ids → different files.
        var id1 = "aaaaaaaa111111111111111111111111";
        var id2 = "bbbbbbbb222222222222222222222222";
        var path1 = _rig.VaultService.BuildRelativePath(id1, "Same Title", _rig.Now);
        var path2 = _rig.VaultService.BuildRelativePath(id2, "Same Title", _rig.Now);
        Assert.NotEqual(path1, path2);
        Assert.EndsWith("-aaaaaaaa.md", path1, StringComparison.Ordinal);
        Assert.EndsWith("-bbbbbbbb.md", path2, StringComparison.Ordinal);

        // An occupied candidate path pushes the loop to the next id slice.
        var occupied = $"todos/{_rig.Now.UtcDateTime:yyyy-MM-dd}-same-title-{id1[..8]}.md";
        await _rig.Vault.WriteRecordAsync(occupied, "taken by someone else", "test: occupy");
        var path3 = _rig.VaultService.BuildRelativePath(id1, "Same Title", _rig.Now);
        Assert.NotEqual(occupied, path3);
        Assert.EndsWith($"-{id1[8..16]}.md", path3, StringComparison.Ordinal);
    }

    // -- update: in-place RMW -------------------------------------------------------------------

    [Fact]
    public async Task Update_RewritesTheSameFile_NoRename()
    {
        var path = await _rig.VaultService.CreateAsync(Record(title: "Old title"));

        var updated = await _rig.VaultService.UpdateAsync(
            path,
            r => r with { Title = "New title" },
            "todos: update t1");

        Assert.Equal("New title", updated.Title);
        Assert.True(File.Exists(_rig.Vault.Resolve(path))); // same path — no rename
        Assert.Single(Directory.GetFiles(Path.Combine(_rig.Vault.RootPath, "todos"), "*.md"));

        var text = await File.ReadAllTextAsync(_rig.Vault.Resolve(path));
        var parsed = TodoVaultService.Parse(text, "stem");
        Assert.Equal("New title", parsed.Title);
    }

    [Fact]
    public async Task Update_ExternalChangeBetweenReadAndWrite_Retries_ExternalChangeSurvives()
    {
        var path = await _rig.VaultService.CreateAsync(Record(title: "Original"));

        // One-shot external writer: after the service reads the file, an external edit
        // lands (rig seam — after the read, before the durable write). The write's
        // expectedHash no longer matches → Conflict → the cycle re-reads (picking the
        // external change up) and re-writes on top of it — never a silent clobber.
        var armed = true;
        _rig.BeforeDurableWrite = (filePath, _) =>
        {
            if (!armed) return Task.CompletedTask;
            armed = false;
            File.AppendAllText(filePath, "\nExternal editor added a note.\n");
            return Task.CompletedTask;
        };

        var updated = await _rig.VaultService.UpdateAsync(
            path,
            r => r with { Title = "Patched" },
            "todos: update t1");

        Assert.Equal("Patched", updated.Title);
        var text = await File.ReadAllTextAsync(_rig.Vault.Resolve(path));
        var parsed = TodoVaultService.Parse(text, "stem");
        Assert.Equal("Patched", parsed.Title);                                // our edit landed
        Assert.Contains("External editor added a note.", parsed.Body);        // external change preserved
    }

    [Fact]
    public async Task Update_PersistentExternalConflict_Throws_ExternalChangeNeverClobbered()
    {
        var path = await _rig.VaultService.CreateAsync(Record(title: "Original"));

        // Hostile external writer: every rewrite is followed by another external
        // change → every attempt conflicts → the bounded retries exhaust and the
        // operation SURFACES instead of silently overwriting (§6.7).
        _rig.BeforeDurableWrite = (filePath, _) =>
        {
            File.AppendAllText(filePath, $"\n<!-- external {Guid.NewGuid():N} -->\n");
            return Task.CompletedTask;
        };

        await Assert.ThrowsAsync<VaultException>(() =>
            _rig.VaultService.UpdateAsync(path, r => r with { Title = "Patched" }, "todos: update"));

        var text = await File.ReadAllTextAsync(_rig.Vault.Resolve(path));
        var parsed = TodoVaultService.Parse(text, "stem");
        Assert.Equal("Original", parsed.Title); // the failed edit never landed
    }

    // -- delete ----------------------------------------------------------------------------------

    [Fact]
    public async Task Delete_RemovesVaultFileAndCacheRows_Committed()
    {
        var record = Record(actions:
        [
            new TodoActionRecord("a1", "todo.create", "action", null, null,
                TodoActionStatus.Pending, _rig.Now, null, null, null, null),
        ]);
        var path = await _rig.VaultService.CreateAsync(record);
        var baseline = await _rig.Vault.Git.CommitCountAsync();

        var deleted = await _rig.VaultService.DeleteAsync(path, record.Id);

        Assert.True(deleted);
        Assert.False(File.Exists(_rig.Vault.Resolve(path)));
        Assert.Null(await _rig.Repository.GetAsync(record.Id));
        Assert.Empty(await _rig.Repository.GetActionsAsync(record.Id));
        Assert.Equal(baseline + 1, await _rig.Vault.Git.CommitCountAsync()); // the delete is committed
    }

    // -- cache resilience (§6.7: the cache is rebuildable) -----------------------------------------

    [Fact]
    public async Task CacheFailure_DoesNotInvalidateTheVault()
    {
        // A repository whose cache DB has no schema (simulating a broken/locked cache)
        // must not sink the durable write: the file is on disk afterwards.
        using var brokenCache = new EvaCache(Path.Combine(_rig.Root, "broken.db")); // never initialized
        var brokenRepo = new TodoRepository(brokenCache);
        var brokenVault = new TodoVaultService(_rig.Vault, brokenRepo);

        await brokenVault.CreateAsync(Record()); // must not throw

        Assert.Single(Directory.GetFiles(Path.Combine(_rig.Vault.RootPath, "todos"), "*.md"));
    }

    [Fact]
    public async Task RebuildFromVault_RestoresTodosAndActions()
    {
        // §6.7: the cache is rebuildable from the vault — todos, attachments AND the
        // actions list survive a full wipe+rebuild (the FTS index too).
        await _rig.VaultService.CreateAsync(Record(
            title: "Rebuild me",
            body: "Searchable body text",
            attachment: new TodoAttachment("image", "image/png", 999, "shot.png"),
            actions:
            [
                new TodoActionRecord("a1", "wiki.create_entry", "Draft wiki entry", null, null,
                    TodoActionStatus.Pending, _rig.Now, null, null, null, null),
            ]));

        var rebuild = new VaultCacheBuilder(_rig.Cache, _rig.Vault);
        var result = await rebuild.RebuildFromVaultAsync();

        Assert.Equal(1, result.Todos);
        Assert.Equal(1, result.TodoActions);

        var row = Assert.Single(await _rig.Repository.GetAllAsync());
        Assert.Equal("Rebuild me", row.Title);
        Assert.Equal("image", row.AttachmentKind);
        Assert.Equal(999, row.AttachmentSizeBytes);
        Assert.StartsWith("todos/", row.VaultPath, StringComparison.Ordinal);

        var action = Assert.Single(await _rig.Repository.GetActionsAsync(row.Id));
        Assert.Equal("wiki.create_entry", action.HandlerId);

        // FTS5 over title+body works after the rebuild.
        var hits = await _rig.Repository.SearchAsync("searchable");
        Assert.Single(hits);
        Assert.Equal(row.Id, hits[0].Id);
    }

    [Fact]
    public async Task FindInVault_SelfHealsACacheMiss()
    {
        // A tolerated mirror failure can leave a durable todo WITHOUT a cache row —
        // the bounded vault scan finds it and heals the mirror (§6.7).
        var record = Record(title: "Orphan");
        var path = await _rig.VaultService.CreateAsync(record);
        await _rig.Repository.DeleteAsync(record.Id); // simulate the lost mirror row
        Assert.Null(await _rig.Repository.GetAsync(record.Id));

        var found = await _rig.VaultService.FindInVaultAsync(record.Id);

        Assert.NotNull(found);
        Assert.Equal(path, found!.Value.RelativePath);
        Assert.Equal("Orphan", found.Value.Record.Title);
        Assert.NotNull(await _rig.Repository.GetAsync(record.Id)); // healed
    }

    [Fact]
    public async Task FindInVault_UnknownId_ReturnsNull()
    {
        Assert.Null(await _rig.VaultService.FindInVaultAsync("does-not-exist"));
    }

    // -- parse tolerance (the vault may be edited externally) ---------------------------------------

    [Fact]
    public void Parse_MissingOrUnknownFields_FallsBackToSafeDefaults()
    {
        var record = TodoVaultService.Parse("""
            ---
            id: bare-1
            status: weird-value
            source: unknown-source
            ---
            body text
            """, "fallback-stem");

        Assert.Equal("bare-1", record.Id);
        Assert.Equal(TodoStatus.Open, record.Status);
        Assert.Equal(TodoSource.Manual, record.Source);
        Assert.Equal("body text", record.Body);
        Assert.Null(record.Due);
        Assert.Null(record.Project);
        Assert.Empty(record.Actions);
    }
}