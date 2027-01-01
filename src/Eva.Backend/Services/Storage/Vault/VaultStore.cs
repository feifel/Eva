namespace Eva.Backend.Services.Storage.Vault;

public enum VaultWriteStatus
{
    /// <summary>Record written and committed.</summary>
    Written,
    /// <summary>Content identical to what is already on disk — no write, no commit.</summary>
    Unchanged,
    /// <summary>
    /// Disk content differs from the expected hash — an external change happened since the
    /// last read/write. Surfaced for resolution, never silently overwritten (§6.7).
    /// </summary>
    Conflict,
}

public sealed record VaultWriteResult(
    VaultWriteStatus Status,
    string Path,
    string? CurrentHash = null,
    string? Commit = null);

/// <summary>
/// The durable Git data vault (§6.7): JSON/Markdown records, one file per record, atomic
/// writes (temp file + rename), batched commits, external-change detection and conflict
/// surfacing. Git operations run in-process via LibGit2Sharp (see <see cref="GitVaultClient"/>).
/// </summary>
public sealed class VaultStore
{
    private const string GitIgnoreContent = ".eva/\n*.tmp\n";

    // Records are hashed byte-for-byte: Git must never rewrite line endings on checkout
    // (core.autocrlf=true is the Git for Windows default). Committed, so clones inherit it.
    private const string GitAttributesContent = "* -text\n";

    private readonly IRecordHashStore _hashes;

    /// <summary>Serializes writes within this process (§6.7: one backend writer/lock).</summary>
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    // On Windows File.Move(overwrite: true) can reject a live destination handle
    // even with FileShare.Delete. Keep Eva's snapshot reads out of the rename window.
    // This gate never spans Git, hashing or a caller's processing of the snapshot.
    private readonly SemaphoreSlim _snapshotLock = new(1, 1);

    public string RootPath { get; }
    public GitVaultClient Git { get; }

    public VaultStore(string rootPath, GitVaultClient? git = null, IRecordHashStore? hashes = null)
    {
        RootPath = rootPath;
        Git = git ?? new GitVaultClient(rootPath);
        _hashes = hashes ?? new InMemoryRecordHashStore();
    }

    /// <summary>Creates the vault directory and initializes the Git repo if needed (§6.7 layout).</summary>
    public async Task EnsureRepositoryAsync(CancellationToken ct = default)
    {
        Directory.CreateDirectory(RootPath);
        await Git.InitAsync(ct);

        // Safety net: after EnsureRepository the vault MUST own its repo root.
        // (A previous bug committed into a parent repo — see VaultTests regression.)
        if (!Directory.Exists(Path.Combine(RootPath, ".git")))
            throw new VaultException($"vault at {RootPath} has no .git after init — refusing to continue");

        var gitIgnore = Path.Combine(RootPath, ".gitignore");
        var gitAttributes = Path.Combine(RootPath, ".gitattributes");
        var bootstrap = false;
        if (!File.Exists(gitAttributes)) // a user-provided file is left alone
        {
            await File.WriteAllTextAsync(gitAttributes, GitAttributesContent, ct);
            bootstrap = true;
        }
        if (!File.Exists(gitIgnore))
        {
            await File.WriteAllTextAsync(gitIgnore, GitIgnoreContent, ct);
            bootstrap = true;
        }
        if (bootstrap)
        {
            await Git.AddAllAsync(ct);
            await Git.CommitAsync("chore: vault bootstrap (.gitignore, .gitattributes)", ct);
        }

        foreach (var dir in new[] { "wiki", "wiki/inbox", "todos", "conversations", "worklog", "transcripts", "settings", "attachments", "requests", "skills" })
            Directory.CreateDirectory(Path.Combine(RootPath, dir));
    }

    public string Resolve(string relativePath)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(RootPath));
        var full = Path.GetFullPath(Path.Combine(root, relativePath));

        // The resolved path must be strictly below the vault root. A plain StartsWith(root)
        // would also accept a sibling directory whose name merely shares the prefix
        // (e.g. "<root>-secret/…"), so the separator is part of the prefix.
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!full.StartsWith(prefix, comparison))
            throw new VaultException($"path escapes vault root: {relativePath}");

        return full;
    }

    /// <summary>
    /// Writes a record atomically and commits it. When <paramref name="expectedHash"/> is
    /// provided, a mismatch between the on-disk content and the expected hash is reported
    /// as <see cref="VaultWriteStatus.Conflict"/> instead of overwriting an external change.
    /// Writes are serialized in-process and use a unique temp file name.
    /// With <paramref name="commit"/> = false the durable file is written but NOT committed
    /// to Git — callers batch commits at bounded points (§6.7: "conversations/transcripts:
    /// at conversation close or in bounded batches"); <see cref="CommitPendingAsync"/> (or
    /// startup reconciliation) flushes whatever is left uncommitted.
    /// </summary>
    public async Task<VaultWriteResult> WriteRecordAsync(
        string relativePath, string content, string commitMessage,
        string? expectedHash = null, bool commit = true, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            var fullPath = Resolve(relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

            var currentHash = await CurrentHashAsync(relativePath, ct);

            if (expectedHash is not null && currentHash != expectedHash)
                return new VaultWriteResult(VaultWriteStatus.Conflict, relativePath, currentHash);

            if (currentHash == RecordHashing.Compute(content))
                return new VaultWriteResult(VaultWriteStatus.Unchanged, relativePath, currentHash);

            // Atomic write: unique temp file + rename (§6.7). The Guid suffix keeps
            // concurrent writers from colliding on the temp name.
            var tmp = Path.Combine(
                Path.GetDirectoryName(fullPath)!,
                $"{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
            await File.WriteAllTextAsync(tmp, content, ct);
            await MutateRecordFilesAsync(() => File.Move(tmp, fullPath, overwrite: true), ct);

            if (!commit)
            {
                // Durable file is on disk; the Git commit is deferred to a batch boundary.
                await _hashes.SetAsync(relativePath, RecordHashing.Compute(content), ct);
                return new VaultWriteResult(VaultWriteStatus.Written, relativePath, RecordHashing.Compute(content));
            }

            await Git.AddAllAsync(ct);
            var committed = await Git.CommitAsync(commitMessage, ct);
            await _hashes.SetAsync(relativePath, RecordHashing.Compute(content), ct);

            return new VaultWriteResult(VaultWriteStatus.Written, relativePath, RecordHashing.Compute(content),
                committed ? await LastCommitAsync(ct) : null);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Writes a BINARY record atomically (temp file + rename, same discipline as
    /// <see cref="WriteRecordAsync"/>) — Phase 10E-b attachments (§6.10: the request
    /// data folder's <c>attachments/</c> subfolder is the one place the vault holds
    /// raw bytes). Differences from the text path, both deliberate:
    /// <list type="bullet">
    ///   <item>NO row in the record-hash store: <see cref="DetectExternalChangesAsync"/>
    ///     and <see cref="ReconcileAsync"/> read every tracked path as TEXT — a binary
    ///     record would surface as a phantom "external change" on every startup.
    ///     Attachments are written once and never modified afterwards (§6.10), so they
    ///     need no external-change detection.</item>
    ///   <item>The returned <c>CurrentHash</c> is the SHA-256 of the RAW BYTES (not
    ///     <see cref="RecordHashing"/>, which hashes UTF-8 text) — diagnostics only,
    ///     never stored anywhere.</item>
    ///   <item>No conflict path: attachments are create-only (never modified after
    ///     write — §6.10), and the collision-avoiding writer (RequestAttachments)
    ///     resolves name clashes before calling this.</item>
    /// </list>
    /// With <paramref name="commit"/> = false the durable file is written but NOT
    /// committed to Git — callers batch one commit per request's attachments
    /// ("requests: attachments for &lt;id&gt;"; the startup flush covers the rest).
    /// </summary>
    public async Task<VaultWriteResult> WriteRecordBinaryAsync(
        string relativePath, ReadOnlyMemory<byte> content, string commitMessage,
        bool commit = true, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            var fullPath = Resolve(relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

            var hash = System.Security.Cryptography.SHA256.HashData(content.Span);
            var hashHex = Convert.ToHexString(hash).ToLowerInvariant();

            // Atomic write: unique temp file + rename (the *.tmp pattern is gitignored,
            // so a half-written temp is never committed — same as the text path).
            var tmp = Path.Combine(
                Path.GetDirectoryName(fullPath)!,
                $"{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
            await File.WriteAllBytesAsync(tmp, content, ct);
            await MutateRecordFilesAsync(() => File.Move(tmp, fullPath, overwrite: true), ct);

            if (!commit)
                return new VaultWriteResult(VaultWriteStatus.Written, relativePath, hashHex);

            await Git.AddAllAsync(ct);
            var committed = await Git.CommitAsync(commitMessage, ct);

            return new VaultWriteResult(VaultWriteStatus.Written, relativePath, hashHex,
                committed ? await LastCommitAsync(ct) : null);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Commits any uncommitted durable changes left in the working tree (§6.7: "Git
    /// commits are batched… startup … commits any previously uncommitted durable
    /// changes"). Returns the new commit id, or null when the tree was already clean.
    /// </summary>
    public async Task<string?> CommitPendingAsync(string commitMessage, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            var status = await Git.StatusPorcelainAsync(ct);
            if (status.Count == 0)
                return null;

            await Git.AddAllAsync(ct);
            return await Git.CommitAsync(commitMessage, ct) ? await LastCommitAsync(ct) : null;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Deletes a record and commits the deletion (wiki-inbox discard, template delete).</summary>
    public async Task<bool> DeleteRecordAsync(string relativePath, string commitMessage, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            var fullPath = Resolve(relativePath);
            if (!File.Exists(fullPath))
                return false;

            await MutateRecordFilesAsync(() => File.Delete(fullPath), ct);
            await Git.AddAllAsync(ct);
            var committed = await Git.CommitAsync(commitMessage, ct);
            await _hashes.DeleteAsync(relativePath, ct);
            return committed;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Moves a record to a new vault-relative path in ONE Git commit — the wiki
    /// approval flow's inbox → accepted move (§6.7: "approving … commits the move").
    /// The write follows the same discipline as <see cref="WriteRecordAsync"/> (unique
    /// temp file + rename, in-process write lock); when <paramref name="expectedSourceHash"/>
    /// is given, an externally-edited source surfaces as
    /// <see cref="VaultWriteStatus.Conflict"/> instead of moving a changed file.
    /// Both hash rows are refreshed inside the same lock window — the move never
    /// interleaves with another writer.
    /// </summary>
    /// <returns>Conflict when the target path exists or the source hash mismatched;
    /// throws <see cref="VaultException"/> when the source file is missing.</returns>
    public async Task<VaultWriteResult> MoveRecordAsync(
        string sourceRelativePath,
        string targetRelativePath,
        string targetContent,
        string commitMessage,
        string? expectedSourceHash = null,
        CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            var sourceFull = Resolve(sourceRelativePath);
            if (!File.Exists(sourceFull))
                throw new VaultException($"move source '{sourceRelativePath}' does not exist");

            if (expectedSourceHash is not null)
            {
                var sourceHash = await CurrentHashAsync(sourceRelativePath, ct);
                if (sourceHash != expectedSourceHash)
                    return new VaultWriteResult(VaultWriteStatus.Conflict, sourceRelativePath, sourceHash);
            }

            var targetFull = Resolve(targetRelativePath);
            if (File.Exists(targetFull))
                return new VaultWriteResult(VaultWriteStatus.Conflict, targetRelativePath,
                    await CurrentHashAsync(targetRelativePath, ct));

            // Atomic: temp file + rename into place, then drop the source — the single
            // commit below covers BOTH paths (add -A sees the rename as delete+add).
            Directory.CreateDirectory(Path.GetDirectoryName(targetFull)!);
            var tmp = Path.Combine(
                Path.GetDirectoryName(targetFull)!,
                $"{Path.GetFileName(targetFull)}.{Guid.NewGuid():N}.tmp");
            await File.WriteAllTextAsync(tmp, targetContent, ct);
            await MutateRecordFilesAsync(() =>
            {
                File.Move(tmp, targetFull, overwrite: true);
                File.Delete(sourceFull);
            }, ct);

            await Git.AddAllAsync(ct);
            var committed = await Git.CommitAsync(commitMessage, ct);

            await _hashes.SetAsync(targetRelativePath, RecordHashing.Compute(targetContent), ct);
            await _hashes.DeleteAsync(sourceRelativePath, ct);

            return new VaultWriteResult(VaultWriteStatus.Written, targetRelativePath,
                RecordHashing.Compute(targetContent),
                committed ? await LastCommitAsync(ct) : null);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<string?> ReadRecordAsync(string relativePath, CancellationToken ct = default)
    {
        var fullPath = Resolve(relativePath);
        await _snapshotLock.WaitAsync(ct);
        try
        {
            await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var reader = new StreamReader(stream, leaveOpen: true);
            return await reader.ReadToEndAsync(ct);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        finally { _snapshotLock.Release(); }
    }

    private async Task MutateRecordFilesAsync(Action mutation, CancellationToken ct)
    {
        await _snapshotLock.WaitAsync(ct);
        try { mutation(); }
        finally { _snapshotLock.Release(); }
    }

    /// <summary>
    /// Detects records whose on-disk content differs from the last hash Eva recorded —
    /// i.e. external edits that must be reconciled instead of silently overwritten.
    /// </summary>
    public async Task<IReadOnlyList<string>> DetectExternalChangesAsync(CancellationToken ct = default)
    {
        var changed = new List<string>();
        foreach (var (path, hash) in await _hashes.GetAllAsync(ct))
        {
            var current = await CurrentHashAsync(path, ct);
            if (current != hash)
                changed.Add(path);
        }
        return changed;
    }

    /// <summary>
    /// Re-reads externally changed records, refreshes the hashes and commits the
    /// reconciliation so the vault and the index agree again (§6.7 startup reconciliation).
    /// Records deleted externally lose their hash row (no endless reconcile commits).
    /// </summary>
    public async Task<IReadOnlyList<string>> ReconcileAsync(CancellationToken ct = default)
    {
        var changed = await DetectExternalChangesAsync(ct);
        foreach (var path in changed)
        {
            if (await CurrentHashAsync(path, ct) is { } hash)
                await _hashes.SetAsync(path, hash, ct);
            else
                await _hashes.DeleteAsync(path, ct); // removed externally — forget it
        }

        if (changed.Count > 0)
        {
            await Git.AddAllAsync(ct);
            await Git.CommitAsync($"reconcile: external vault changes ({changed.Count})", ct);
        }
        return changed;
    }

    /// <summary>Hash of the current disk content of a record (null when missing).</summary>
    public async Task<string?> CurrentHashAsync(string relativePath, CancellationToken ct = default)
    {
        var text = await ReadRecordAsync(relativePath, ct);
        return text is null ? null : RecordHashing.Compute(text);
    }

    private async Task<string?> LastCommitAsync(CancellationToken ct)
    {
        var log = await Git.LogOnelineAsync(1, ct);
        return log.FirstOrDefault();
    }
}
