// The SDK marks session filesystem, permission, plugin and MCP APIs as experimental.
#pragma warning disable GHCP001, MCPSDK001
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Eva.Backend.Services.Llm;
using Eva.Backend.Services.Processes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Tests;

/// <summary>Needs the installed Copilot CLI; opt in with EVA_TEST_COPILOT_CLI=1.</summary>
internal sealed class CopilotCliFactAttribute : FactAttribute
{
    public CopilotCliFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("EVA_TEST_COPILOT_CLI") != "1")
            Skip = "Set EVA_TEST_COPILOT_CLI=1 (needs the Copilot CLI; no sign-in, no real model)";
    }
}

public sealed class CopilotRuntimeTests
{
    private static readonly CopilotTurn Turn = new("system", "prompt", null, "token");

    [Fact]
    public async Task SessionOptions_AreLockedDown()
    {
        var options = SdkCopilotRuntime.SessionOptions(Turn, "work", "eva-1");

        Assert.Equal("eva-1", options.SessionId);
        Assert.Empty(options.Tools!.AvailableTools!);
        Assert.Empty(options.Mcp!.Servers!);
        Assert.Contains("github-mcp-server", options.Mcp.DisabledServers!);
        Assert.Empty(options.Plugins!.Directories!);
        Assert.False(options.Extensions!.Enabled);
        Assert.False(options.Skills!.Enabled);
        Assert.False(options.Hooks!.EnableHostHooks);
        Assert.False(options.Hooks.EnableRepositoryHooks);
        Assert.False(options.EnableConfigDiscovery);
        Assert.True(options.Instructions!.SkipCustomInstructions);
        Assert.False(options.State!.EnableCrossSessionStore);
        Assert.False(options.GitHub!.TelemetryEnabled);
#pragma warning disable GHCP001, MCPSDK001
        var decision = await options.Permissions!.OnRequest!(null!, null!);
        Assert.Contains("Reject", decision.GetType().Name);
    }

    [Fact]
    public void ChildEnvironment_DropsRedirectsAndTokens_KeepsProxy()
    {
        var parent = new[]
        {
            "COPILOT_HOME", "COPILOT_PROVIDER_BASE_URL", "COPILOT_ALLOW_ALL", "OTEL_EXPORTER_OTLP_ENDPOINT",
            "GH_HOST", "GH_TOKEN", "GITHUB_TOKEN", "NODE_OPTIONS", "HTTPS_PROXY", "NO_PROXY", "PATH",
            "TAVILY_API_KEY",
        }.Select(k => KeyValuePair.Create(k, "x"));

        var environment = SdkCopilotRuntime.ChildEnvironment(parent, "tmpdir");

        Assert.Equal(
            ["COPILOT_AUTO_UPDATE", "COPILOT_TELEMETRY_DISABLED", "HTTPS_PROXY", "NO_PROXY", "PATH", "TEMP", "TMP", "TMPDIR"],
            environment.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("tmpdir", environment["TEMP"]);
        var strata = SdkCopilotRuntime.ChildEnvironment(parent.Append(KeyValuePair.Create("OPENAI_API_KEY", "x")),
            "tmpdir", CopilotRuntimeProfile.StrataSearch);
        Assert.DoesNotContain("HTTPS_PROXY", strata.Keys);
        Assert.DoesNotContain("OPENAI_API_KEY", strata.Keys);
    }

    [CopilotCliFact]
    public async Task InstalledCli_ByokKeylessCompletionsExecutesOnlyFakeSearchTool()
    {
        const string canary = "EVASYNTHETICSEARCH123";
        var dir = Directory.CreateTempSubdirectory("eva-copilot-search-").FullName;
        var tavilyHttp = new ScriptedHttp("""
            {"results":[{"title":"Synthetic result","url":"https://example.com/","content":"Found the synthetic thing"}]}
            """);
        using var tavily = new TavilySearchClient("synthetic-secret", tavilyHttp);
        using var model = new FakeModel(() => FilesContaining(dir, canary), (index, _) => index == 1
            ? """
              {"role":"assistant","tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"eva_web_search","arguments":"{\"query\":\"EVASYNTHETICSEARCH123\"}"}}]}
              """
            : """{"role":"assistant","content":"fake sourced answer"}""");
        try
        {
            var linux = OperatingSystem.IsLinux();
            await using var runtime = new SdkCopilotRuntime(
                new GitHubCopilotOptions(IdleTimeoutSeconds: 30), dir, NullLogger.Instance,
                linux ? CopilotRuntimeProfile.StrataSearch : CopilotRuntimeProfile.Plain);
            var turn = new CopilotTurn("Search for public information", canary, null, null, WebSearch: linux)
            {
                Byok = linux ? new OpenAiCompatOptions(model.Url, Model: "private/strata") : null,
                Tavily = linux ? tavily : null,
            };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            // Linux exercises production admission and the relay lifecycle. Windows uses
            // only a session fixture to exercise the SDK protocol without enabling Tavily.
            await using var relay = linux ? null : await StrataOpenAiRelay.StartAsync(
                new OpenAiCompatOptions(model.Url, Model: "private/strata"), timeout.Token);
            if (relay is not null)
            {
                runtime.ConfigureSession = options => SdkCopilotRuntime.ConfigureSearch(options, turn with
                {
                    Byok = new OpenAiCompatOptions(relay.BaseUrl, ApiKey: relay.Key, Model: "private/strata"),
                    Tavily = tavily,
                }, CopilotRuntimeProfile.StrataSearch, timeout.Token);
            }

            var answer = new StringBuilder();
            await foreach (var delta in runtime.StreamAsync(turn, timeout.Token))
                answer.Append(delta);

            Assert.Equal("fake sourced answer", answer.ToString());
            Assert.Contains(canary, Assert.Single(tavilyHttp.Requests));
            Assert.Contains("Found the synthetic thing", model.LastBody);
            Assert.DoesNotContain("synthetic-secret", model.LastBody);
            Assert.All(model.Requests, request =>
            {
                Assert.Equal("/v1/chat/completions", request.Path);
                Assert.Null(request.Authorization);
                using var body = JsonDocument.Parse(request.Body);
                Assert.Equal("private/strata", body.RootElement.GetProperty("model").GetString());
                var tool = Assert.Single(body.RootElement.GetProperty("tools").EnumerateArray());
                Assert.Equal("eva_web_search", tool.GetProperty("function").GetProperty("name").GetString());
            });
            Assert.Empty(model.OnDiskDuringTurn);
            Assert.Empty(FilesContaining(dir, canary));
            Assert.False((await (await runtime.GetClientAsync(timeout.Token)).GetAuthStatusAsync()).IsAuthenticated);
        }
        finally
        {
            TestDirectory.Delete(dir);
        }
    }

    [CopilotCliFact]
    public async Task InstalledCli_ExposesOnlyHostedFetchAndRunsItAgainstSyntheticData()
    {
        const string canary = "EVASYNTHETICFETCH123";
        var dir = Directory.CreateTempSubdirectory("eva-copilot-fetch-").FullName;
        using var model = new FakeModel(() => FilesContaining(dir, canary), (index, _) => index switch
        {
            1 => """
                 {"role":"assistant","tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"eva_web_fetch","arguments":"{\"url\":\"https://example.com/test\"}"}}]}
                 """,
            2 => """
                 {"role":"assistant","tool_calls":[{"index":0,"id":"call_2","type":"function","function":{"name":"eva_web_fetch","arguments":"{\"url\":\"?tab=repositories\"}"}}]}
                 """,
            3 => """
                 {"role":"assistant","tool_calls":[{"index":0,"id":"call_3","type":"function","function":{"name":"eva_web_fetch","arguments":"{\"url\":\"/test?page=2&tab=repositories\"}"}}]}
                 """,
            _ => """{"role":"assistant","content":"fake page answer"}""",
        });
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var linux = OperatingSystem.IsLinux();
            if (!linux && !OperatingSystem.IsWindows())
                return;
            var byok = new OpenAiCompatOptions(model.Url, Model: "private/strata");
            var calls = 0;
            const string url = "https://example.com/test";
            var fetch = new ApprovedWebFetch(new Uri(url), (uri, _) =>
            {
                var call = Interlocked.Increment(ref calls);
                Assert.Equal(url + (call switch { 1 => "", 2 => "?tab=repositories", _ => "?page=2&tab=repositories" }), uri.OriginalString);
                return Task.FromResult(call switch
                {
                    1 => new FetchedWebPage(canary + "-1\n- Repositories tab: /test?tab=repositories", ["/test?tab=repositories"]),
                    2 => new FetchedWebPage(canary + "-2\n- Page: /test?page=2&tab=repositories", ["/test?page=2&tab=repositories"]),
                    _ => new FetchedWebPage(canary + "-3", []),
                });
            });
            var turn = new CopilotTurn("Read the linked page", $"Summarize {url}", null, linux ? null : "synthetic-token")
            {
                Byok = linux ? byok : null,
                WebFetch = fetch,
            };
            await using var runtime = new SdkCopilotRuntime(new GitHubCopilotOptions(IdleTimeoutSeconds: 30), dir,
                NullLogger.Instance, linux ? CopilotRuntimeProfile.StrataFetch : CopilotRuntimeProfile.GitHubFetch);
            // On Windows replace just the inference transport (before session creation) so
            // the shipping GitHubFetch setup is exercised without sending any credentials.
            await using var relay = linux ? null : await StrataOpenAiRelay.StartAsync(byok, timeout.Token);
            if (relay is not null)
                runtime.ConfigureSession = options =>
                {
                    options.GitHub!.Token = null;
                    SdkCopilotRuntime.ConfigureByok(options, byok with { BaseUrl = relay.BaseUrl, ApiKey = relay.Key });
                };

            var answer = new StringBuilder();
            await foreach (var delta in runtime.StreamAsync(turn, timeout.Token))
                answer.Append(delta);

            Assert.Equal("fake page answer", answer.ToString());
            Assert.Equal(3, calls);
            Assert.Contains(canary + "-1", model.LastBody);
            Assert.Contains(canary + "-2", model.LastBody);
            Assert.Contains(canary + "-3", model.LastBody);
            Assert.Equal(4, model.Requests.Count);
            Assert.All(model.Requests, request =>
            {
                Assert.Null(request.Authorization);
                using var body = JsonDocument.Parse(request.Body);
                var tool = Assert.Single(body.RootElement.GetProperty("tools").EnumerateArray());
                var function = tool.GetProperty("function");
                Assert.Equal("eva_web_fetch", function.GetProperty("name").GetString());
                ApprovedWebFetchTests.AssertUrlSchema(function.GetProperty("parameters"));
            });
            Assert.Empty(model.OnDiskDuringTurn);
            Assert.Empty(FilesContaining(dir, canary));
        }
        finally
        {
            TestDirectory.Delete(dir);
        }
    }

    [CopilotCliFact]
    public async Task InstalledCli_ChecksExactSearchVersionWithoutAuthentication()
    {
        if (!OperatingSystem.IsWindows())
            return; // Only the Windows GitHub-search runtime requires this build.
        var dir = Directory.CreateTempSubdirectory("eva-copilot-version-").FullName;
        try
        {
            var cli = Environment.GetEnvironmentVariable("COPILOT_CLI_PATH") ??
                (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                    .Select(path => Path.Combine(path, "copilot.exe")).First(File.Exists);
            var env = SdkCopilotRuntime.ChildEnvironment(Environment.GetEnvironmentVariables()
                .Cast<System.Collections.DictionaryEntry>()
                .Select(e => KeyValuePair.Create((string)e.Key, (string)e.Value!)), dir);
            await CopilotSearchCliQualification.VerifyAsync(cli, dir, dir, env, default);
        }
        finally
        {
            TestDirectory.Delete(dir);
        }
    }

    [Fact]
    public async Task Cleanup_RunsEveryStep_WhenOneFailsOrHangs()
    {
        var ran = new List<int>();

        await SdkCopilotRuntime.RunCleanupAsync(NullLogger.Instance, TimeSpan.FromMilliseconds(100),
            _ => throw new IOException("lost"),
            _ => Task.Delay(Timeout.Infinite, CancellationToken.None),
            _ => { ran.Add(3); return Task.CompletedTask; });

        Assert.Equal([3], ran);
    }

    [Fact]
    public async Task Deltas_FailOnSilence_AndOnLostConnection()
    {
        var channel = Channel.CreateUnbounded<string?>();
        async Task Drain(Func<CancellationToken, Task> ping, TimeSpan idle)
        {
            await foreach (var _ in SdkCopilotRuntime.ReadDeltasAsync(
                channel.Reader, ping, idle, default, TimeSpan.FromMilliseconds(20)))
            {
            }
        }

        await Assert.ThrowsAsync<TimeoutException>(
            () => Drain(_ => Task.CompletedTask, TimeSpan.FromMilliseconds(100)));
        await Assert.ThrowsAsync<IOException>(
            () => Drain(_ => throw new IOException("gone"), TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public async Task Deltas_DoesNotYieldAlreadyQueuedTextAfterCancellation()
    {
        var channel = Channel.CreateUnbounded<string?>();
        channel.Writer.TryWrite("first");
        channel.Writer.TryWrite("already queued");
        channel.Writer.TryComplete();
        using var deadline = new CancellationTokenSource();
        await using var deltas = SdkCopilotRuntime.ReadDeltasAsync(channel.Reader,
            _ => Task.CompletedTask, TimeSpan.FromMinutes(1), deadline.Token).GetAsyncEnumerator();
        Assert.True(await deltas.MoveNextAsync());
        Assert.Equal("first", deltas.Current);
        deadline.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => deltas.MoveNextAsync().AsTask());
    }

    [Fact]
    public void Sweep_EmptiesOnlyEvasCopilotDirectories()
    {
        var dir = Directory.CreateTempSubdirectory("eva-sweep-").FullName;
        try
        {
            var leftover = Path.Combine(dir, "copilot", "home", "session-state", "x", "events.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(leftover)!);
            File.WriteAllText(leftover, "chat");
            File.WriteAllText(Path.Combine(dir, "keep.txt"), "keep");

            new SdkCopilotRuntime(new GitHubCopilotOptions(), dir, NullLogger.Instance).SweepLeftovers();

            Assert.False(File.Exists(leftover));
            Assert.True(File.Exists(Path.Combine(dir, "keep.txt")));
        }
        finally
        {
            TestDirectory.Delete(dir);
        }
    }

    /// <summary>
    /// The real CLI against a loopback fake model (BYOK, Copilot API disabled): no account,
    /// no real model. Proves what reaches the model and what reaches the disk.
    /// </summary>
    [CopilotCliFact]
    public async Task InstalledCli_WritesNoChatText_AndExposesNothing()
    {
        const string canary = "EVACANARY7f3a9c";
        var dir = Directory.CreateTempSubdirectory("eva-copilot-").FullName;
        using var model = new FakeModel(() => FilesContaining(dir, canary));
        try
        {
            await using var runtime = new SdkCopilotRuntime(
                new GitHubCopilotOptions(IdleTimeoutSeconds: 60), dir, NullLogger.Instance);
            runtime.ConfigureSession = options => UseFakeModel(options, model.Url);

            // A user-level hook in Eva's Copilot home must not run.
            var marker = Path.Combine(dir, "hook-ran");
            var hooks = Directory.CreateDirectory(Path.Combine(dir, "copilot", "home", "hooks")).FullName;
            var command = OperatingSystem.IsWindows()
                ? $"Set-Content -Path '{marker}' -Value 1" : $"touch '{marker}'";
            File.WriteAllText(Path.Combine(hooks, "eva.json"), System.Text.Json.JsonSerializer.Serialize(new
            {
                version = 1,
                hooks = new
                {
                    sessionStart = new[] { new { type = "command", bash = command, powershell = command } },
                    userPromptSubmitted = new[] { new { type = "command", bash = command, powershell = command } },
                },
            }));

            var answer = new StringBuilder();
            await foreach (var delta in runtime.StreamAsync(
                new CopilotTurn($"system {canary}", $"prompt {canary}", null, null), default))
                answer.Append(delta);

            Assert.Equal("fake answer", answer.ToString());
            Assert.Contains(canary, model.LastBody);
            Assert.DoesNotContain("\"tools\":[{", model.LastBody);
            Assert.True(model.OnDiskDuringTurn.Count == 0, "during turn: " + string.Join("; ", model.OnDiskDuringTurn));
            Assert.Empty(FilesContaining(dir, canary));
            Assert.False(File.Exists(marker), "a user hook ran");

            var client = await runtime.GetClientAsync(default);
            Assert.False((await client.GetAuthStatusAsync()).IsAuthenticated);
            if (OperatingSystem.IsWindows())
                Assert.Contains(System.Diagnostics.Process.GetProcessesByName("copilot"),
                    ChildProcessJob.Shared.Contains);

#pragma warning disable GHCP001, MCPSDK001
            var options = SdkCopilotRuntime.SessionOptions(
                new CopilotTurn("s", "p", null, null), dir, "eva-inspect");
            options.State!.CreateSessionFsProvider = _ => new RamSessionFs(dir);
            UseFakeModel(options, model.Url);
            await using var session = await client.CreateSessionAsync(options);
            await session.Rpc.Tools.InitializeAndValidateAsync();
            Assert.Empty((await session.Rpc.Tools.GetCurrentMetadataAsync()).Tools ?? []);
            Assert.All((await session.Rpc.Mcp.ListAsync()).Servers,
                s => Assert.True(s.Status.ToString() is "disabled" or "not_configured", $"MCP {s.Name}: {s.Status}"));
            Assert.Empty((await session.Rpc.Skills.ListAsync()).Skills);
            Assert.Empty((await session.Rpc.Plugins.ListAsync()).Plugins);
            await SdkCopilotRuntime.DeleteSessionAsync(client, "eva-inspect", default);
        }
        finally
        {
            TestDirectory.Delete(dir);
        }
    }

    private static void UseFakeModel(Microsoft.Copilot.CreateSessionOptions options, string url)
    {
#pragma warning disable GHCP001, MCPSDK001
        options.GitHub!.Capi = new() { Enabled = false };
        options.Inference = new()
        {
            Providers = [new() { Name = "fake", Type = "openai", BaseUrl = url, ApiKey = "none" }],
            Models = [new() { Id = "m", Provider = "fake" }],
            DefaultProvider = "fake",
        };
        options.Model = "fake/m";
    }

    private static List<string> FilesContaining(string root, string text)
    {
        var needles = new[] { Encoding.UTF8.GetBytes(text), Encoding.Unicode.GetBytes(text) };
        var found = new List<string>();
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(f => !f.EndsWith(".hold", StringComparison.Ordinal))) // exclusive lock markers
        {
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                if (needles.Any(n => copy.ToArray().AsSpan().IndexOf(n) >= 0))
                    found.Add(Path.GetRelativePath(root, file));
            }
            catch (IOException)
            {
                found.Add("unreadable: " + Path.GetRelativePath(root, file)); // never pass silently
            }
        }
        return found;
    }

    /// <summary>Minimal OpenAI-compatible streaming endpoint on 127.0.0.1.</summary>
    private sealed class FakeModel : IDisposable
    {
        private readonly HttpListener _listener = new();

        public string Url { get; }
        public string LastBody { get; private set; } = "";
        public List<string> OnDiskDuringTurn { get; } = [];
        public List<(string Path, string? Authorization, string Body)> Requests { get; } = [];

        public FakeModel(Func<List<string>> scan, Func<int, string, string>? makeDelta = null)
        {
            for (var attempt = 0; ; attempt++)
            {
                var port = PortAllocator.FindFreePort();
                var prefix = $"http://127.0.0.1:{port}/";
                _listener.Prefixes.Add(prefix);
                try
                {
                    _listener.Start();
                    Url = prefix + "v1";
                    break;
                }
                catch (HttpListenerException ex) when (attempt < 4 && ex.NativeErrorCode is 98 or 10048)
                {
                    _listener.Close();
                    _listener = new HttpListener();
                }
            }
            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    var context = await _listener.GetContextAsync();
                    LastBody = await new StreamReader(context.Request.InputStream).ReadToEndAsync();
                    Requests.Add((context.Request.Url!.AbsolutePath, context.Request.Headers["Authorization"], LastBody));
                    OnDiskDuringTurn.AddRange(scan());
                    context.Response.ContentType = "text/event-stream";
                    var delta = makeDelta?.Invoke(Requests.Count, LastBody)
                        ?? """{"role":"assistant","content":"fake answer"}""";
                    var finish = delta.Contains("\"tool_calls\"", StringComparison.Ordinal) ? "tool_calls" : "stop";
                    var frames =
                        "data: {\"id\":\"1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":" + delta + ",\"finish_reason\":null}]}\n\n" +
                        "data: {\"id\":\"1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"" + finish + "\"}]}\n\n" +
                        "data: [DONE]\n\n";
                    await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(frames));
                    context.Response.Close();
                }
            });
        }

        public void Dispose() => _listener.Close();
    }
}
