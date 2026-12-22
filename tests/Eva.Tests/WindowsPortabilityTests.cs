using System.Diagnostics;
using Eva.Backend.Services.Models;
using Eva.Backend.Services.Processes;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Wiki;

namespace Eva.Tests;

/// <summary>Regressions for the Phase-7 Windows switch: line endings, path guards,
/// executable resolution.</summary>
public sealed class WindowsPortabilityTests : IDisposable
{
    private readonly TempDirectory _dir = new("eva-portability");

    public void Dispose() => TestDirectory.Delete(_dir.Root);

    [Fact]
    public async Task Vault_CloneWithAutocrlf_KeepsRecordBytes()
    {
        var vault = new VaultStore(_dir.Combine("vault"));
        await vault.EnsureRepositoryAsync();
        await vault.WriteRecordAsync("todos/a.md", "---\nid: a\n---\nbody\n", "add");

        var clone = _dir.Combine("clone");
        var psi = new ProcessStartInfo("git");
        foreach (var argument in new[] { "clone", "-q", "-c", "core.autocrlf=true", vault.RootPath, clone })
            psi.ArgumentList.Add(argument);
        using var git = Process.Start(psi)!;
        await git.WaitForExitAsync();

        Assert.Equal(0, git.ExitCode);
        Assert.Equal("---\nid: a\n---\nbody\n", await File.ReadAllTextAsync(Path.Combine(clone, "todos", "a.md")));
    }

    [Fact]
    public void Resolve_AcceptsRootWithTrailingSeparator()
    {
        var vault = new VaultStore(_dir.Root + Path.DirectorySeparatorChar);

        Assert.Equal(_dir.Combine("a.md"), vault.Resolve("a.md"));
    }

    [Theory]
    [InlineData("../outside.md")]
    [InlineData("/etc/passwd")]
    public void Resolve_RejectsEscapes(string path) =>
        Assert.Throws<VaultException>(() => new VaultStore(_dir.Root).Resolve(path));

    [WindowsTheory] // ordinary file names elsewhere
    [InlineData(@"C:\Windows\win.ini")]
    [InlineData(@"\\server\share\x.md")]
    [InlineData(@"..\outside.md")]
    [InlineData(@"\rooted.md")]
    public void Resolve_RejectsWindowsEscapes(string path) =>
        Assert.Throws<VaultException>(() => new VaultStore(_dir.Root).Resolve(path));

    [Theory]
    [InlineData(@"wiki/inbox\x.md")]
    [InlineData(@"wiki/..\todos\x.md")]
    [InlineData("wiki/../todos/x.md")]
    [InlineData("wiki/Inbox/x.md")]
    [InlineData("wiki/inbox./x.md")]
    [InlineData("wiki/x.md:stream")]
    public void EnsureAcceptedPath_RejectsAliases(string path) =>
        Assert.Throws<VaultException>(() => WikiVaultService.EnsureAcceptedPath(path));

    [WindowsFact]
    public void LlamaServerResolver_CompletesExeExtension()
    {
        var binary = _dir.Combine("llama-server.exe");
        File.WriteAllText(binary, "");

        Assert.Equal(binary, LlamaServerPathResolver.Resolve(_dir.Combine("llama-server"), seedDir: null));
    }

    [WindowsTheory]
    [InlineData(".cmd")]
    [InlineData(".bat")]
    public void LlamaServerResolver_RejectsBatchFiles(string extension)
    {
        var script = _dir.Combine("llama-server" + extension);
        File.WriteAllText(script, "@exit /b 0");

        Assert.False(ProcessPathResolver.IsExecutable(script));
        Assert.NotEqual(script, LlamaServerPathResolver.Resolve(script, seedDir: null));
    }

    [WindowsFact]
    public async Task ManagedProcessHost_RefusesBatchFiles()
    {
        var script = _dir.Combine("server.cmd");
        File.WriteAllText(script, "@exit /b 0");
        await using var host = new ManagedProcessHost(new ManagedProcessOptions
        {
            Name = "batch",
            FileName = script,
            BuildArguments = (_, _) => [],
            HealthPath = null,
        });

        var ex = await Assert.ThrowsAsync<ManagedProcessException>(() => host.EnsureRunningAsync());

        Assert.Contains("refusing", ex.Message);
    }
}
