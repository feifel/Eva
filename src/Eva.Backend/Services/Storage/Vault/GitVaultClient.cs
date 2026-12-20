using System.Diagnostics;
using System.Text;

namespace Eva.Backend.Services.Storage.Vault;

/// <summary>
/// Thin wrapper around the `git` CLI (no LibGit2Sharp dependency). All commands run with
/// an explicit repo path and a local identity so no global git config is required.
/// </summary>
public sealed class GitVaultClient
{
    public string RootPath { get; }

    public GitVaultClient(string rootPath) => RootPath = rootPath;

    /// <summary>
    /// True only when a Git repo is rooted EXACTLY at RootPath. Never use
    /// `--is-inside-work-tree` here: that is true for every subdirectory of any
    /// parent repo (e.g. a vault under qa/out/ inside the source repo), which
    /// would make us commit into the parent repo instead of initializing our own.
    /// </summary>
    public async Task<bool> IsRepositoryAsync(CancellationToken ct = default)
    {
        var result = await RunAsync(["rev-parse", "--show-toplevel"], RootPath, ct);
        if (result.ExitCode != 0)
            return false;
        var top = result.StdOut.Trim();
        if (top.Length == 0)
            return false;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(Path.GetFullPath(top), Path.GetFullPath(RootPath), comparison);
    }

    public async Task InitAsync(CancellationToken ct = default)
    {
        Directory.CreateDirectory(RootPath);
        if (await IsRepositoryAsync(ct))
            return;
        var result = await RunAsync(["init"], RootPath, ct);
        if (result.ExitCode != 0)
            throw new VaultException($"git init failed: {result.StdErr}");
    }

    public async Task AddAllAsync(CancellationToken ct = default)
    {
        var result = await RunAsync(["add", "-A"], RootPath, ct);
        if (result.ExitCode != 0)
            throw new VaultException($"git add failed: {result.StdErr}");
    }

    /// <summary>Commits staged changes. Returns false when there is nothing to commit.</summary>
    public async Task<bool> CommitAsync(string message, CancellationToken ct = default)
    {
        var result = await RunAsync(
            ["-c", "user.name=Eva", "-c", "user.email=eva@localhost", "commit", "-m", message],
            RootPath, ct);
        if (result.ExitCode != 0)
        {
            // Nothing staged / nothing to commit → git exits 1 with "nothing to commit".
            if (result.StdOut.Contains("nothing to commit", StringComparison.OrdinalIgnoreCase) ||
                result.StdErr.Contains("nothing to commit", StringComparison.OrdinalIgnoreCase))
                return false;
            throw new VaultException($"git commit failed: {result.StdErr}");
        }
        return true;
    }

    /// <summary>Porcelain status lines ("" when clean).</summary>
    public async Task<IReadOnlyList<string>> StatusPorcelainAsync(CancellationToken ct = default)
    {
        var result = await RunAsync(["status", "--porcelain"], RootPath, ct);
        if (result.ExitCode != 0)
            throw new VaultException($"git status failed: {result.StdErr}");
        return SplitLines(result.StdOut);
    }

    public async Task<int> CommitCountAsync(CancellationToken ct = default)
    {
        var result = await RunAsync(["rev-list", "--count", "HEAD"], RootPath, ct);
        if (result.ExitCode != 0)
            return 0; // no commits yet
        return int.TryParse(result.StdOut.Trim(), out var n) ? n : 0;
    }

    public async Task<IReadOnlyList<string>> LogOnelineAsync(int maxCount = 50, CancellationToken ct = default)
    {
        var result = await RunAsync(["log", $"--max-count={maxCount}", "--oneline"], RootPath, ct);
        return result.ExitCode == 0 ? SplitLines(result.StdOut) : [];
    }

    private static IReadOnlyList<string> SplitLines(string s) =>
        s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunAsync(
        string[] args, string workingDirectory, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        using var process = Process.Start(psi) ?? throw new VaultException("failed to start git");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync(ct);
        return (process.ExitCode, await stdout, await stderr);
    }
}

public sealed class VaultException(string message) : Exception(message);
