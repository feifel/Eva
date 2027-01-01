using System.Diagnostics;
using Eva.Backend.Services.Storage.Vault;

namespace Eva.Tests;

/// <summary>
/// Interop between the in-process libgit2 client (LibGit2Sharp) and the real git CLI:
/// a repo created by either side must be fully readable/writable by the other. The
/// vault is user-visible, and every pre-existing vault (the live one included) was
/// created by the CLI — both directions are pinned here by running the actual `git`
/// binary against the same working directory. Requires the git CLI on PATH
/// (test-only dependency — the product itself no longer spawns git).
/// </summary>
public sealed class GitVaultClientInteropTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eva-interop-{Guid.NewGuid():N}");
    private readonly GitVaultClient _git;

    public GitVaultClientInteropTests()
    {
        Directory.CreateDirectory(_root);
        _git = new GitVaultClient(_root);
    }

    public void Dispose() => TestDirectory.Delete(_root);

    private static (int ExitCode, string StdOut, string StdErr) Git(string root, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("git not startable");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, stdout.Result, stderr.Result);
    }

    private static IReadOnlyList<string> NonEmptyLines(string s) =>
        s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static void CliCommit(string root, string message)
    {
        var r = Git(root, "-c", "user.name=Eva", "-c", "user.email=eva@localhost", "commit", "-qm", message);
        Assert.Equal(0, r.ExitCode);
    }
    // -- direction 1: CLI-created repo, libgit2 operations -------------------------------

    [Fact]
    public async Task CliCreatedRepo_LibGit2ReadsAndWrites_It()
    {
        // The user's live vault and every pre-existing rig repo were created by the CLI.
        Assert.Equal(0, Git(_root, "init", "-q").ExitCode);
        await File.WriteAllTextAsync(Path.Combine(_root, "seed.txt"), "seed\n");
        Assert.Equal(0, Git(_root, "add", "-A").ExitCode);
        CliCommit(_root, "seed");

        Assert.True(await _git.IsRepositoryAsync());
        await _git.InitAsync(); // must be a no-op — never re-init over the CLI repo

        var content = "---\nid: x\n---\nbody\n";
        Directory.CreateDirectory(Path.Combine(_root, "todos"));
        await File.WriteAllTextAsync(Path.Combine(_root, "todos", "x.md"), content);
        await _git.AddAllAsync();
        Assert.True(await _git.CommitAsync("todos: add x"));

        // The CLI sees exactly what libgit2 wrote: log line, clean status, commit count.
        var log = Git(_root, "log", "--oneline");
        Assert.Equal(0, log.ExitCode);
        var lines = NonEmptyLines(log.StdOut);
        Assert.Matches("^[0-9a-f]{7,40} todos: add x$", lines[0]);
        var status = Git(_root, "status", "--porcelain");
        Assert.Equal(0, status.ExitCode);
        Assert.Equal(string.Empty, status.StdOut.Trim());
        Assert.Equal("2", Git(_root, "rev-list", "--count", "HEAD").StdOut.Trim());
        Assert.Equal(2, await _git.CommitCountAsync());
    }

    // -- direction 2: libgit2-created repo, CLI reads and verifies -----------------------

    [Fact]
    public async Task LibGit2CreatedRepo_IsARealRepoTheCliReads()
    {
        await _git.InitAsync();
        Assert.True(Directory.Exists(Path.Combine(_root, ".git")));

        // The vault always ships `* -text` (VaultStore bootstrap) — with it, neither
        // CLI nor libgit2 may rewrite line endings (the box default is autocrlf=true).
        await File.WriteAllTextAsync(Path.Combine(_root, ".gitattributes"), "* -text\n");
        var content = "line1\nline2\n";
        Directory.CreateDirectory(Path.Combine(_root, "todos"));
        await File.WriteAllTextAsync(Path.Combine(_root, "todos", "y.md"), content);
        await _git.AddAllAsync();
        Assert.True(await _git.CommitAsync("todos: add y"));

        var log = Git(_root, "log", "--oneline");
        Assert.Matches("^[0-9a-f]{7,40} todos: add y$", NonEmptyLines(log.StdOut)[0]);
        var show = Git(_root, "show", "HEAD:todos/y.md");
        Assert.Equal(0, show.ExitCode);
        Assert.Equal(content, show.StdOut); // byte-identical: no CRLF rewrite, no mangling
        Assert.Equal(string.Empty, Git(_root, "status", "--porcelain").StdOut.Trim());
        Assert.Equal(1, await _git.CommitCountAsync());
    }
    // -- porcelain parity across the dirty-state matrix ----------------------------------

    [Fact]
    public async Task StatusPorcelain_MatchesTheCli_ForDirtyStates()
    {
        Assert.Equal(0, Git(_root, "init", "-q").ExitCode);
        await File.WriteAllTextAsync(Path.Combine(_root, "a.txt"), "a\n");
        await File.WriteAllTextAsync(Path.Combine(_root, "b.txt"), "b\n");
        await File.WriteAllTextAsync(Path.Combine(_root, "e.txt"), "e\n");
        Assert.Equal(0, Git(_root, "add", "-A").ExitCode);
        CliCommit(_root, "seed");

        // Dirty states: unstaged modification, unstaged deletion, untracked file,
        // untracked directory, staged addition, staged rename.
        await File.AppendAllTextAsync(Path.Combine(_root, "a.txt"), " mod\n");
        File.Delete(Path.Combine(_root, "b.txt"));
        await File.WriteAllTextAsync(Path.Combine(_root, "c.txt"), "new\n");
        Directory.CreateDirectory(Path.Combine(_root, "nested", "deep"));
        await File.WriteAllTextAsync(Path.Combine(_root, "nested", "deep", "x.txt"), "nd\n");
        await File.WriteAllTextAsync(Path.Combine(_root, "d.txt"), "staged\n");
        Assert.Equal(0, Git(_root, "add", "d.txt").ExitCode);
        Assert.Equal(0, Git(_root, "mv", "e.txt", "renamed.txt").ExitCode);

        var cli = Git(_root, "status", "--porcelain");
        Assert.Equal(0, cli.ExitCode);
        var cliLines = NonEmptyLines(cli.StdOut);
        var libLines = await _git.StatusPorcelainAsync();

        // Exact parity for every staged/unstaged state, rename detection included.
        Assert.Contains(" M a.txt", libLines);
        Assert.Contains(" D b.txt", libLines);
        Assert.Contains("A  d.txt", libLines);
        Assert.Contains("R  e.txt -> renamed.txt", libLines);

        // Untracked: the CLI collapses a fully-untracked directory into one `?? dir/`
        // entry; libgit2 lists every untracked FILE. Same dirty information, finer
        // granularity — expand the CLI's directory entries and compare the sets.
        var cliUntracked = ExpandUntrackedDirs(_root, cliLines);
        var libUntracked = libLines
            .Where(l => l.StartsWith("?? ", StringComparison.Ordinal))
            .Select(l => l[3..])
            .ToHashSet(StringComparer.Ordinal);
        Assert.Equal(cliUntracked, libUntracked);

        // Clean tree: both sides agree after one commit sweeps everything.
        await _git.AddAllAsync();
        Assert.True(await _git.CommitAsync("chore: sweep"));
        Assert.Empty(await _git.StatusPorcelainAsync());
        Assert.Equal(string.Empty, Git(_root, "status", "--porcelain").StdOut.Trim());
    }

    /// <summary>CLI `?? path` entries: a trailing-slash entry is a collapsed directory —
    /// expand it to the file paths libgit2 would report individually.</summary>
    private static HashSet<string> ExpandUntrackedDirs(string root, IReadOnlyList<string> cliLines)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in cliLines)
        {
            if (!line.StartsWith("?? ", StringComparison.Ordinal))
                continue;
            var path = line[3..];
            if (path.EndsWith("/", StringComparison.Ordinal))
            {
                var full = Path.Combine(root, path.TrimEnd('/'));
                foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
                    result.Add(Path.GetRelativePath(root, file).Replace('\\', '/'));
            }
            else
            {
                result.Add(path);
            }
        }
        return result;
    }
    // -- freshness: external CLI commits are visible to the next libgit2 operation ------

    [Fact]
    public async Task ExternalCliCommit_IsVisibleToTheNextLibGit2Operation()
    {
        await _git.InitAsync();
        await File.WriteAllTextAsync(Path.Combine(_root, ".gitattributes"), "* -text\n");
        await File.WriteAllTextAsync(Path.Combine(_root, "f.txt"), "1\n");
        await _git.AddAllAsync();
        Assert.True(await _git.CommitAsync("first"));
        Assert.Equal(1, await _git.CommitCountAsync());

        // An external tool (the user's git CLI) commits — the per-operation Repository
        // must see it on the NEXT call, not a cached in-memory view.
        await File.WriteAllTextAsync(Path.Combine(_root, "f.txt"), "2\n");
        Assert.Equal(0, Git(_root, "add", "-A").ExitCode);
        var r = Git(_root, "-c", "user.name=External", "-c", "user.email=ext@localhost", "commit", "-qm", "external");
        Assert.Equal(0, r.ExitCode);

        Assert.Equal(2, await _git.CommitCountAsync());
        Assert.Contains(await _git.LogOnelineAsync(5), l => l.EndsWith(" external", StringComparison.Ordinal));
        Assert.Empty(await _git.StatusPorcelainAsync());
    }

    // -- "nothing to commit" parity -------------------------------------------------------

    [Fact]
    public async Task CommitAsync_WithNothingToCommit_ReturnsFalse()
    {
        await _git.InitAsync();

        // Unborn HEAD, nothing staged — `git commit` exits 1 with "nothing to commit"
        // (and must NOT create an empty root commit).
        Assert.False(await _git.CommitAsync("nothing"));
        Assert.Equal(0, await _git.CommitCountAsync());
        Assert.Empty(await _git.LogOnelineAsync());
        Assert.NotEqual(0, Git(_root, "rev-list", "--count", "HEAD").ExitCode); // unborn HEAD

        await File.WriteAllTextAsync(Path.Combine(_root, "g.txt"), "g\n");
        await _git.AddAllAsync();
        Assert.True(await _git.CommitAsync("first"));

        // Same tree again — libgit2 raises EmptyCommitException; the CLI exited 1.
        Assert.False(await _git.CommitAsync("again"));
        Assert.Equal(1, await _git.CommitCountAsync());
    }

    // -- IsRepositoryAsync: exact-root semantics (the qa/out/ regression guard) ----------

    [Fact]
    public async Task IsRepositoryAsync_OnlyTrueAtTheExactRoot()
    {
        // No directory at all — must not throw, must be false.
        Assert.False(await new GitVaultClient(Path.Combine(_root, "missing")).IsRepositoryAsync());

        // Plain directory, no repo.
        Assert.False(await _git.IsRepositoryAsync());

        // Repo rooted at _root.
        await _git.InitAsync();
        Assert.True(await _git.IsRepositoryAsync());

        // A SUBDIRECTORY of the repo must NOT claim the parent repo — a vault there
        // gets its own repo instead of committing into the parent.
        var sub = Path.Combine(_root, "nested");
        Directory.CreateDirectory(sub);
        Assert.False(await new GitVaultClient(sub).IsRepositoryAsync());

        // Case-insensitive comparison on Windows (kept from the CLI wrapper).
        if (OperatingSystem.IsWindows())
            Assert.True(await new GitVaultClient(_root.ToUpperInvariant()).IsRepositoryAsync());
    }

    // -- .gitignore discipline: ignored files are never staged/committed -------------------

    [Fact]
    public async Task AddAll_RespectsGitignore()
    {
        await _git.InitAsync();
        await File.WriteAllTextAsync(Path.Combine(_root, ".gitignore"), "*.tmp\n.eva/\n");
        await File.WriteAllTextAsync(Path.Combine(_root, "keep.txt"), "keep\n");
        await File.WriteAllTextAsync(Path.Combine(_root, "skip.tmp"), "skip\n");
        Directory.CreateDirectory(Path.Combine(_root, ".eva"));
        await File.WriteAllTextAsync(Path.Combine(_root, ".eva", "index.sqlite"), "cache\n");

        await _git.AddAllAsync();
        Assert.True(await _git.CommitAsync("chore: seed"));

        // Ignored files stay invisible on both sides…
        Assert.Empty(await _git.StatusPorcelainAsync());
        Assert.Equal(string.Empty, Git(_root, "status", "--porcelain").StdOut.Trim());

        // …and the commit contains only the non-ignored files.
        var tracked = Git(_root, "ls-tree", "-r", "--name-only", "HEAD").StdOut.Trim();
        Assert.Contains("keep.txt", tracked);
        Assert.DoesNotContain("skip.tmp", tracked);
        Assert.DoesNotContain(".eva/index.sqlite", tracked);
    }
}
