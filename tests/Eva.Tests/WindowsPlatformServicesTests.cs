using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Llm;
using Eva.Backend.Services.Processes;
using Eva.Backend.Services.Secrets;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Worklog;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Tests;

/// <summary>
/// Phase 7: secret precedence, Credential Manager, clipboard/URL opener (native effects
/// replaced — the real clipboard and browser are never touched), job object, data paths.
/// </summary>
[Collection("SerialEnv")]
[SupportedOSPlatform("windows")] // Windows-only members are reached through [WindowsFact] only
public sealed class WindowsPlatformServicesTests
{
    private sealed class StubSecretStore(string? value) : ISecretStore
    {
        public string? TryRead(string name) => name == SecretNames.OpenAiCompatApiKey ? value : null;
    }

    [Fact]
    public void Factories_ReturnThePlatformImplementations()
    {
        var logging = NullLoggerFactory.Instance;
        var clipboard = ActionPlatformFactory.CreateClipboard(logging);
        var opener = ActionPlatformFactory.CreateUrlOpener(logging);
        var secrets = SecretStoreFactory.Create(logging);

        if (OperatingSystem.IsWindows())
        {
            Assert.IsType<WindowsClipboardProvider>(clipboard);
            Assert.IsType<WindowsUrlOpener>(opener);
            Assert.IsType<WindowsCredentialSecretStore>(secrets);
        }
        else
        {
            Assert.IsType<NullSecretStore>(secrets);
            if (OperatingSystem.IsLinux())
            {
                Assert.IsType<LinuxClipboardProvider>(clipboard);
                Assert.IsType<LinuxUrlOpener>(opener);
            }
        }
    }

    [WindowsFact]
    public void Worklog_Production_ReportsNoWindow_AndSaysWhy()
    {
        var platform = WorklogPlatformFactory.Create(new ConfigurationBuilder().Build());

        Assert.False(platform.Foreground.TryGetForeground(out var title, out var process));
        Assert.Null(title);
        Assert.Null(process);
        Assert.False(platform.Environment.CaptureAvailable);
        Assert.Equal(WorklogPlatformFactory.WindowsUnavailableReason, platform.Environment.Reason);
    }

    [WindowsFact]
    public void Worklog_E2eSeam_SuppliesTheConfiguredWindow_OnlyWhenEnabled()
    {
        var values = new Dictionary<string, string?>
        {
            ["worklog:e2e:windowTitle"] = "QA window",
            ["worklog:e2e:processName"] = "qa",
        };
        IForegroundWindowProvider Create() => WorklogPlatformFactory.Create(
            new ConfigurationBuilder().AddInMemoryCollection(values).Build()).Foreground;

        Assert.False(Create().TryGetForeground(out _, out _));
        values["worklog:e2e:enabled"] = "true";
        Assert.True(Create().TryGetForeground(out var title, out var process));
        Assert.Equal(("QA window", "qa"), (title, process));
    }

    [Theory]
    [InlineData("from-env", "from-store", "from-config", "from-env")]
    [InlineData(null, "from-store", "from-config", "from-store")]
    [InlineData(null, null, "from-config", "from-config")]
    [InlineData(null, null, null, null)]
    public void ApiKey_Precedence_Env_Store_Config(string? env, string? store, string? config, string? expected)
    {
        var variable = $"EVA_TEST_KEY_{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable(variable, env);
        try
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["llm:openaiCompat:apiKeyEnv"] = variable,
                ["llm:openaiCompat:apiKey"] = config,
            }).Build();

            Assert.Equal(expected, LlmProviderFactory.ResolveApiKey(configuration, new StubSecretStore(store)));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [WindowsFact]
    public async Task CredentialStore_ReadsWhatCmdkeyStored()
    {
        // Unique throw-away target: never collides with (or removes) a real key.
        var target = $"Eva/test/{Guid.NewGuid():N}";
        var store = new WindowsCredentialSecretStore();
        Assert.Null(store.TryRead(target));
        try
        {
            await CmdKeyAsync($"/generic:{target}", "/user:eva", "/pass:sk-Test_123-äö");

            Assert.Equal("sk-Test_123-äö", store.TryRead(target));
        }
        finally
        {
            await CmdKeyAsync($"/delete:{target}");
        }
        Assert.Null(store.TryRead(target));
    }

    private static async Task CmdKeyAsync(params string[] arguments)
    {
        var psi = new ProcessStartInfo("cmdkey.exe") { RedirectStandardOutput = true };
        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);
        using var process = Process.Start(psi)!;
        await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
    }

    [WindowsFact]
    public async Task Clipboard_WritesCrlfText_AndReportsFailure()
    {
        string? written = null;
        var ok = await new WindowsClipboardProvider(text => written = text).CopyAsync("a\nb\r\nc");
        var failed = await new WindowsClipboardProvider(_ => throw new Win32Exception(5)).CopyAsync("x");

        Assert.True(ok.Success);
        Assert.Equal("a\r\nb\r\nc", written);
        Assert.False(failed.Success);
        Assert.Contains("clipboard unavailable", failed.Error);
    }

    [WindowsFact]
    public async Task UrlOpener_PassesOnlyTheEncodedUrl_NoArguments()
    {
        ProcessStartInfo? launched = null;
        var opener = new WindowsUrlOpener(psi => launched = psi);

        var outcome = await opener.OpenAsync("https://example.com/a b?q=\"--flag\"&x=1|calc");

        Assert.True(outcome.Success);
        Assert.Equal("https://example.com/a%20b?q=%22--flag%22&x=1%7Ccalc", launched!.FileName);
        Assert.Empty(launched.Arguments);
        Assert.Empty(launched.ArgumentList);
    }

    [WindowsFact]
    public async Task UrlOpener_RejectsNonHttp_WithoutLaunching()
    {
        var launches = 0;
        var opener = new WindowsUrlOpener(_ => launches++);

        foreach (var url in new[] { "file:///C:/Windows/System32/calc.exe", @"C:\Windows\System32\calc.exe",
                     @"\\server\share\x.exe", "javascript:alert(1)", "ms-settings:", "calc" })
            Assert.False((await opener.OpenAsync(url)).Success, url);

        Assert.Equal(0, launches);
    }

    [WindowsFact]
    public async Task Job_Close_KillsAssignedChild()
    {
        using var child = Process.Start(new ProcessStartInfo(FakeChild.Sleep, "60") { CreateNoWindow = true })!;
        var job = new ChildProcessJob();
        job.Assign(child);

        job.Dispose(); // what the OS does when Eva dies

        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [WindowsFact]
    public async Task ManagedProcessHost_ChildJoinsTheSharedJob()
    {
        await using var host = new ManagedProcessHost(new ManagedProcessOptions
        {
            Name = "job-member",
            FileName = FakeChild.Sleep,
            BuildArguments = (_, _) => ["60"],
            HealthPath = null,
        });
        await host.EnsureRunningAsync();

        using var child = Process.GetProcessById(host.ProcessId!.Value);

        Assert.True(ChildProcessJob.Shared.Contains(child));
    }

    [WindowsFact]
    public void DefaultDirectories_FollowSpec69()
    {
        var roaming = Environment.GetEnvironmentVariable("APPDATA")!;
        var local = Environment.GetEnvironmentVariable("LOCALAPPDATA")!;

        Assert.Equal(Path.Combine(roaming, "Eva"), EvaPaths.DefaultConfigDir);
        Assert.Equal(Path.Combine(local, "Eva"), EvaPaths.DefaultDataDir);
    }

    [Fact]
    public void DataFiles_LiveUnderDataDir_ConfigUnderConfigDir()
    {
        var paths = new EvaPaths { ConfigDir = "cfg", DataDir = "data", VaultDir = "vault", Port = 1 };

        Assert.Equal(Path.Combine("cfg", "config.json"), paths.UserConfigPath);
        Assert.Equal(Path.Combine("data", "logs"), paths.LogDir);
        Assert.Equal(Path.Combine("data", "eva-cache.db"), paths.CacheDbPath);
        Assert.Equal(Path.Combine("data", "models"), paths.ModelsDir);
    }
}
