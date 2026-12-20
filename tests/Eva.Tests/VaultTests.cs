using Eva.Backend.Services.Storage.Vault;

namespace Eva.Tests;

/// <summary>Git vault foundation: init, atomic write + commit, external-change detection,
/// conflict surfacing, reconciliation — all in temporary directories (§6.7).</summary>
public sealed class VaultTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eva-vault-test-{Guid.NewGuid():N}");
    private readonly VaultStore _vault;

    public VaultTests()
    {
        Directory.CreateDirectory(_root);
        _vault = new VaultStore(_root, hashes: new InMemoryRecordHashStore());
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public async Task EnsureRepository_CreatesGitRepoLayoutAndGitignore()
    {
        await _vault.EnsureRepositoryAsync();

        Assert.True(Directory.Exists(Path.Combine(_root, ".git")));
        Assert.True(File.Exists(Path.Combine(_root, ".gitignore")));
        foreach (var dir in new[] { "wiki", "wiki/inbox", "todos", "conversations", "worklog", "transcripts", "settings", "attachments" })
            Assert.True(Directory.Exists(Path.Combine(_root, dir)), $"missing dir {dir}");

        // .gitignore bootstrap is committed.
        Assert.True(await _vault.Git.CommitCountAsync() >= 1);
        Assert.Empty(await _vault.Git.StatusPorcelainAsync());
    }

    [Fact]
    public async Task EnsureRepository_IsIdempotent()
    {
        await _vault.EnsureRepositoryAsync();
        var commitsBefore = await _vault.Git.CommitCountAsync();
        await _vault.EnsureRepositoryAsync();
        Assert.Equal(commitsBefore, await _vault.Git.CommitCountAsync());
    }

    [Fact]
    public async Task WriteRecord_WritesFileAndProducesCommit()
    {
        await _vault.EnsureRepositoryAsync();
        var commitsBefore = await _vault.Git.CommitCountAsync();

        var content = """
                      ---
                      id: todo-1
                      title: Buy milk
                      status: open
                      ---
                      Buy oat milk.
                      """;
        var result = await _vault.WriteRecordAsync("todos/todo-1.md", content, "todos: add todo-1");

        Assert.Equal(VaultWriteStatus.Written, result.Status);
        Assert.Equal(content, await _vault.ReadRecordAsync("todos/todo-1.md"));
        Assert.True(await _vault.Git.CommitCountAsync() > commitsBefore, "expected a new commit");
        Assert.Empty(await _vault.Git.StatusPorcelainAsync()); // everything committed
        Assert.NotNull(await _vault.Git.LogOnelineAsync());
    }

    [Fact]
    public async Task WriteRecord_SameContent_IsUnchangedAndNoCommit()
    {
        await _vault.EnsureRepositoryAsync();
        await _vault.WriteRecordAsync("wiki/note.md", "# Note\n", "wiki: add note");
        var commitsBefore = await _vault.Git.CommitCountAsync();

        var result = await _vault.WriteRecordAsync("wiki/note.md", "# Note\n", "wiki: same again");
        Assert.Equal(VaultWriteStatus.Unchanged, result.Status);
        Assert.Equal(commitsBefore, await _vault.Git.CommitCountAsync());
    }

    [Fact]
    public async Task DetectExternalChanges_FindsFilesEditedBehindEvassBack()
    {
        await _vault.EnsureRepositoryAsync();
        await _vault.WriteRecordAsync("todos/todo-1.md", "original", "todos: create");

        // External tool edits the file without telling Eva.
        await File.WriteAllTextAsync(_vault.Resolve("todos/todo-1.md"), "externally edited");

        var changed = await _vault.DetectExternalChangesAsync();
        Assert.Contains("todos/todo-1.md", changed);
    }

    [Fact]
    public async Task WriteRecord_WithStaleExpectedHash_ReportsConflictAndKeepsDisk()
    {
        await _vault.EnsureRepositoryAsync();
        await _vault.WriteRecordAsync("todos/todo-1.md", "original", "todos: create");
        var hashAfterWrite = await _vault.CurrentHashAsync("todos/todo-1.md");

        // External edit happens; Eva still holds the old hash.
        await File.WriteAllTextAsync(_vault.Resolve("todos/todo-1.md"), "externally edited");

        var result = await _vault.WriteRecordAsync(
            "todos/todo-1.md", "eva's new version", "todos: update", expectedHash: hashAfterWrite);

        Assert.Equal(VaultWriteStatus.Conflict, result.Status);
        Assert.Equal("externally edited", await _vault.ReadRecordAsync("todos/todo-1.md")); // not overwritten
    }

    [Fact]
    public async Task WriteRecord_WithFreshExpectedHash_Succeeds()
    {
        await _vault.EnsureRepositoryAsync();
        await _vault.WriteRecordAsync("todos/todo-1.md", "original", "todos: create");
        var hash = await _vault.CurrentHashAsync("todos/todo-1.md");

        var result = await _vault.WriteRecordAsync(
            "todos/todo-1.md", "updated", "todos: update", expectedHash: hash);

        Assert.Equal(VaultWriteStatus.Written, result.Status);
        Assert.Equal("updated", await _vault.ReadRecordAsync("todos/todo-1.md"));
    }

    [Fact]
    public async Task Reconcile_AbsorbsExternalChangeAndThenSettles()
    {
        await _vault.EnsureRepositoryAsync();
        await _vault.WriteRecordAsync("todos/todo-1.md", "original", "todos: create");
        await File.WriteAllTextAsync(_vault.Resolve("todos/todo-1.md"), "externally edited");

        var reconciled = await _vault.ReconcileAsync();
        Assert.Contains("todos/todo-1.md", reconciled);

        // Second pass: nothing left to reconcile.
        Assert.Empty(await _vault.DetectExternalChangesAsync());
        Assert.Empty(await _vault.ReconcileAsync());
    }

    [Fact]
    public async Task WriteRecord_RejectsPathsEscapingVaultRoot()
    {
        await _vault.EnsureRepositoryAsync();
        await Assert.ThrowsAsync<VaultException>(() =>
            _vault.WriteRecordAsync("../escape.md", "nope", "bad"));
    }

    [Fact]
    public async Task Resolve_RejectsSiblingDirectoryWhoseNameSharesTheVaultPrefix()
    {
        // MAJOR 4 regression: "<root>-secret/…" must NOT pass a plain StartsWith(root).
        var sibling = _root + "-secret";
        Directory.CreateDirectory(sibling);
        try
        {
            await _vault.EnsureRepositoryAsync();
            await Assert.ThrowsAsync<VaultException>(() =>
                _vault.WriteRecordAsync($"../{Path.GetFileName(sibling)}/leak.md", "nope", "bad"));
            Assert.Throws<VaultException>(() => _vault.Resolve($"../{Path.GetFileName(sibling)}/leak.md"));
            Assert.Empty(Directory.GetFiles(sibling)); // nothing was written there
        }
        finally
        {
            try { Directory.Delete(sibling, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Reconcile_RecordsDeletedExternally_AreForgotten_NoEndlessCommits()
    {
        // MINOR 6 regression: an externally deleted record must lose its hash row,
        // otherwise every startup would "reconcile" forever.
        await _vault.EnsureRepositoryAsync();
        await _vault.WriteRecordAsync("todos/gone.md", "bye", "todos: create");

        File.Delete(_vault.Resolve("todos/gone.md"));

        var commitsBefore = await _vault.Git.CommitCountAsync();
        var changed = await _vault.ReconcileAsync();
        Assert.Contains("todos/gone.md", changed);

        // Settled: nothing left to detect, nothing left to commit.
        Assert.Empty(await _vault.DetectExternalChangesAsync());
        Assert.Equal(commitsBefore + 1, await _vault.Git.CommitCountAsync()); // one reconcile commit
        Assert.Empty(await _vault.ReconcileAsync());
        Assert.Equal(commitsBefore + 1, await _vault.Git.CommitCountAsync()); // no second commit
    }

    [Fact]
    public async Task WriteRecord_ConcurrentWriters_AllSucceed()
    {
        // MINOR 7: in-process semaphore + unique temp names keep parallel writes safe.
        await _vault.EnsureRepositoryAsync();

        var tasks = Enumerable.Range(0, 8).Select(i =>
            _vault.WriteRecordAsync($"todos/parallel-{i}.md", $"content {i}", $"todos: parallel {i}")).ToArray();

        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.Equal(VaultWriteStatus.Written, r.Status));
        for (var i = 0; i < 8; i++)
            Assert.Equal($"content {i}", await _vault.ReadRecordAsync($"todos/parallel-{i}.md"));
        Assert.Empty(Directory.GetFiles(_vault.Resolve("todos"), "*.tmp"));
    }

    [Fact]
    public async Task VaultInsideParentGitRepo_GettsItsOwnRepo_ParentStaysUntouched()
    {
        // Regression: the vault path may live inside another git worktree (e.g.
        // qa/out/<label>/runtime/vault inside the Eva source repo). The vault must
        // initialize its OWN repo and never commit into the parent.
        var parent = Path.Combine(Path.GetTempPath(), $"eva-parent-repo-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(parent);
            var parentGit = new GitVaultClient(parent);
            await parentGit.InitAsync();
            await File.WriteAllTextAsync(Path.Combine(parent, "sentinel.txt"), "do not touch");
            await parentGit.AddAllAsync();
            await parentGit.CommitAsync("parent seed");
            var parentCommitsBefore = await parentGit.CommitCountAsync();
            var parentStatusBefore = await parentGit.StatusPorcelainAsync();

            var vaultDir = Path.Combine(parent, "qa", "out", "label", "runtime", "vault");
            var vault = new VaultStore(vaultDir, hashes: new InMemoryRecordHashStore());
            await vault.EnsureRepositoryAsync();
            await vault.WriteRecordAsync("todos/x.md", "hello", "todos: x");

            Assert.True(Directory.Exists(Path.Combine(vaultDir, ".git")), "vault must own its .git");
            Assert.Equal(parentCommitsBefore, await parentGit.CommitCountAsync());
            // Parent untouched = no new commits AND nothing staged/modified there;
            // untracked vault files inside the parent tree are fine (?? lines only).
            var parentStatusAfter = await parentGit.StatusPorcelainAsync();
            Assert.All(parentStatusAfter, line =>
                Assert.True(line.StartsWith("??"), $"parent repo was modified: '{line}'"));
            Assert.Equal("hello", await vault.ReadRecordAsync("todos/x.md"));
        }
        finally
        {
            try { Directory.Delete(parent, true); } catch (IOException) { }
        }
    }
}
