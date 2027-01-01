using LibGit2Sharp;

namespace Eva.Backend.Services.Storage.Vault;

/// <summary>
/// In-process Git client for the durable vault (§6.7). Replaces the `git` CLI process
/// spawns (measured ~180 ms floor per spawn on the dev machine; a committed write cost
/// three spawns — add, commit and the HEAD-hash read) with libgit2 via LibGit2Sharp.
/// The vault's on-disk contract is unchanged: plain files plus a real .git repository
/// that the git CLI reads and writes identically (proven by GitVaultClientInteropTests).
/// <para>
/// <b>Threading:</b> libgit2's Repository is NOT thread-safe, so every operation opens
/// its own Repository instance and disposes it before returning. VaultStore serializes
/// writes with <c>_writeLock</c>, but the read methods (StatusPorcelain/CommitCount/
/// LogOneline) are public and can be called concurrently from other code paths. A fresh
/// instance per operation also guarantees freshness: each call re-reads index, refs and
/// HEAD from disk, so git-CLI operations interleaved from outside are always visible —
/// a cached instance would hold a stale in-memory index (LibGit2Sharp only reloads it
/// inside RetrieveStatus). Opening a small repository costs well under a millisecond,
/// still two orders of magnitude below a process spawn.
/// </para>
/// <para>
/// The commit identity is pinned locally (Eva / eva@localhost), exactly like the old
/// <c>git -c user.name=… -c user.email=…</c> invocation — no global git config required.
/// Cancellation tokens are accepted for API compatibility but not plumbed through: the
/// libgit2 calls are synchronous, in-process and short (no native cancel API).
/// </para>
/// </summary>
public sealed class GitVaultClient
{
    private const string AuthorName = "Eva";
    private const string AuthorEmail = "eva@localhost";

    /// <summary>
    /// <c>git log --oneline</c> abbreviation: git's auto length has a floor of 7 hex
    /// chars and only grows for very large repositories — vault history stays far below
    /// that, so a fixed 7 matches the CLI output the tests and the sync API observe.
    /// </summary>
    private const int OnelineAbbrevLength = 7;

    public string RootPath { get; }

    public GitVaultClient(string rootPath) => RootPath = rootPath;

    /// <summary>
    /// True only when a Git repo is rooted EXACTLY at RootPath. Never use
    /// `--is-inside-work-tree` here: that is true for every subdirectory of any
    /// parent repo (e.g. a vault under qa/out/ inside the source repo), which
    /// would make us commit into the parent repo instead of initializing our own.
    /// libgit2 equivalent: discover upward from RootPath (like `rev-parse
    /// --show-toplevel`, which fails outside a repo) and compare the worktree top
    /// level — case-insensitive on Windows, exactly as the CLI wrapper did.
    /// </summary>
    public async Task<bool> IsRepositoryAsync(CancellationToken ct = default)
    {
        // Discover returns null when no repository exists at or above RootPath (and for
        // paths that do not exist yet); a broken .git surfaces as RepositoryNotFound.
        string? discovered;
        try
        {
            discovered = Repository.Discover(RootPath);
        }
        catch (RepositoryNotFoundException)
        {
            return false;
        }
        if (string.IsNullOrEmpty(discovered))
            return false;

        using var repo = new Repository(discovered);
        if (repo.Info.IsBare)
            return false; // `rev-parse --show-toplevel` fails in a bare repository

        var top = repo.Info.WorkingDirectory;
        if (top.Length == 0)
            return false;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        // Info.WorkingDirectory carries a trailing separator (the CLI's
        // `rev-parse --show-toplevel` did not) — trim both sides before comparing.
        return string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(top)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(RootPath)),
            comparison);
    }

    public async Task InitAsync(CancellationToken ct = default)
    {
        Directory.CreateDirectory(RootPath);
        if (await IsRepositoryAsync(ct))
            return;
        try
        {
            Repository.Init(RootPath);
        }
        catch (Exception ex)
        {
            throw new VaultException($"git init failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Stages the working-tree state of every non-ignored path — the `git add -A`
    /// semantics: additions and modifications are staged, deletions are removed from
    /// the index, ignored files (.gitignore, *.tmp) stay out.
    /// </summary>
    public async Task AddAllAsync(CancellationToken ct = default)
    {
        try
        {
            using var repo = OpenRepository();

            // Default status already reports untracked files; IncludeUntracked is set
            // explicitly so the staging set can never depend on libgit2 flag defaults.
            var status = repo.RetrieveStatus(new StatusOptions { IncludeUntracked = true });
            var paths = status
                .Where(e => e.State != FileStatus.Ignored && e.State != FileStatus.Unaltered)
                .Select(e => e.FilePath)
                .ToList();

            if (paths.Count > 0)
                Commands.Stage(repo, paths); // persists the index to .git/index
        }
        catch (Exception ex)
        {
            throw new VaultException($"git add failed: {ex.Message}");
        }
    }

    /// <summary>Commits staged changes. Returns false when there is nothing to commit.</summary>
    public async Task<bool> CommitAsync(string message, CancellationToken ct = default)
    {
        try
        {
            using var repo = OpenRepository();

            // `git commit` refuses an empty INITIAL commit ("nothing to commit");
            // mirror that instead of creating an empty root commit.
            if (repo.Info.IsHeadUnborn && repo.Index.Count == 0)
                return false;

            var signature = new Signature(AuthorName, AuthorEmail, DateTimeOffset.Now);
            repo.Commit(message, signature, signature, null);
            return true;
        }
        catch (EmptyCommitException)
        {
            // Nothing staged / nothing to commit — the CLI exited 1 with
            // "nothing to commit". Same observable result: false.
            return false;
        }
        catch (Exception ex)
        {
            throw new VaultException($"git commit failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Porcelain status lines ("XY &lt;path&gt;", "" when clean). XY follows the porcelain
    /// v1 contract: X = index-vs-HEAD state, Y = worktree-vs-index state.
    /// Two deliberate differences from the CLI, both unobservable to the vault's callers:
    /// <list type="bullet">
    ///   <item>libgit2 lists every untracked FILE instead of collapsing fully-untracked
    ///     directories into one <c>?? dir/</c> entry — consumers only test membership,
    ///     the <c>??</c> prefix or emptiness, never the collapse (RequestAttachmentTests
    ///     asserts <c>Contains("attachments")</c>, which matches either shape).</item>
    ///   <item>Paths are not C-quoted like porcelain v1 — vault paths are generated
    ///     ASCII-safe identifiers (GUIDs, slugs, task types), never special characters.</item>
    /// </list>
    /// </summary>
    public async Task<IReadOnlyList<string>> StatusPorcelainAsync(CancellationToken ct = default)
    {
        try
        {
            using var repo = OpenRepository();
            var status = repo.RetrieveStatus(new StatusOptions
            {
                IncludeUntracked = true,
                // `git status` detects staged renames by default; mirror that.
                DetectRenamesInIndex = true,
            });

            var lines = new List<string>();
            foreach (var entry in status)
            {
                if (ToPorcelainLine(entry) is { } line)
                    lines.Add(line);
            }
            return lines;
        }
        catch (Exception ex)
        {
            throw new VaultException($"git status failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Number of commits reachable from HEAD; 0 when there are none yet.
    /// CLI-parity surface (the old wrapper's <c>rev-list --count HEAD</c>): no src
    /// caller today — kept for the tests that pin commit-granularity semantics and
    /// any future sync/history use. O(history) enumeration; vault histories stay small.
    /// </summary>
    public async Task<int> CommitCountAsync(CancellationToken ct = default)
    {
        try
        {
            using var repo = OpenRepository();
            if (repo.Info.IsHeadUnborn)
                return 0; // no commits yet — `rev-list --count HEAD` fails the same way

            var count = 0;
            foreach (var _ in repo.Commits)
                count++;
            return count;
        }
        catch (RepositoryNotFoundException)
        {
            return 0; // no repository — the CLI wrapper degraded to 0 as well
        }
        catch (Exception ex)
        {
            throw new VaultException($"git rev-list failed: {ex.Message}");
        }
    }

    /// <summary>
    /// <c>git log --oneline</c> lines: <c>&lt;abbrev&gt; &lt;subject&gt;</c>. Empty when the
    /// repository has no commits yet or no repository exists (the CLI wrapper's
    /// non-zero-exit degradation) — never throws for those two states.
    /// </summary>
    public async Task<IReadOnlyList<string>> LogOnelineAsync(int maxCount = 50, CancellationToken ct = default)
    {
        try
        {
            using var repo = OpenRepository();
            if (repo.Info.IsHeadUnborn)
                return [];

            var lines = new List<string>();
            foreach (var commit in repo.Commits.Take(maxCount))
                lines.Add($"{commit.Sha[..OnelineAbbrevLength]} {commit.MessageShort}");
            return lines;
        }
        catch (RepositoryNotFoundException)
        {
            return [];
        }
        catch (Exception ex)
        {
            throw new VaultException($"git log failed: {ex.Message}");
        }
    }

    private Repository OpenRepository() => new(RootPath);

    private static string? ToPorcelainLine(StatusEntry entry)
    {
        var state = entry.State;
        if ((state & FileStatus.Ignored) != 0)
            return null; // ignored files are not reported (the CLI shows !! only on request)

        const FileStatus IndexStates =
            FileStatus.NewInIndex | FileStatus.ModifiedInIndex | FileStatus.DeletedFromIndex |
            FileStatus.RenamedInIndex | FileStatus.TypeChangeInIndex | FileStatus.Conflicted;

        var indexState = state & IndexStates;

        // Conflicts never arise in the vault (single writer, no merge/rebase paths);
        // porcelain's per-side conflict codes (DD/AU/UA/…) are not derivable from the
        // status bitmask — "UU" is the documented best-effort.
        if ((state & FileStatus.Conflicted) != 0)
            return "UU " + entry.FilePath;

        // Untracked: present in the worktree, nothing staged about it.
        if (indexState == 0 && (state & FileStatus.NewInWorkdir) != 0)
            return "?? " + entry.FilePath;

        var x = indexState switch
        {
            _ when (state & FileStatus.NewInIndex) != 0 => 'A',
            _ when (state & FileStatus.RenamedInIndex) != 0 => 'R',
            _ when (state & FileStatus.ModifiedInIndex) != 0 => 'M',
            _ when (state & FileStatus.DeletedFromIndex) != 0 => 'D',
            _ when (state & FileStatus.TypeChangeInIndex) != 0 => 'T',
            _ => ' ',
        };

        var y = ' ';
        if ((state & FileStatus.ModifiedInWorkdir) != 0) y = 'M';
        else if ((state & FileStatus.DeletedFromWorkdir) != 0) y = 'D';
        else if ((state & FileStatus.TypeChangeInWorkdir) != 0) y = 'T';
        else if ((state & FileStatus.RenamedInWorkdir) != 0) y = 'R';

        // A staged rename renders with both paths, like the CLI's `R  old -> new`
        // (plus the worktree column when the rename also carries a worktree change:
        // `RM old -> new`).
        if ((state & FileStatus.RenamedInIndex) != 0 && entry.HeadToIndexRenameDetails is { } rename)
            return $"{x}{y} {rename.OldFilePath} -> {rename.NewFilePath}";

        if (x == ' ' && y == ' ')
            return null; // unaltered — never reported unless IncludeUnaltered is set

        return $"{x}{y} {entry.FilePath}";
    }
}

public sealed class VaultException(string message) : Exception(message);
