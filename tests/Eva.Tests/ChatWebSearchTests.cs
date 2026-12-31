#pragma warning disable GHCP001, MCPSDK001
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Llm;
using Microsoft.Copilot;
using Microsoft.Extensions.Configuration;

namespace Eva.Tests;

public sealed class ChatWebSearchTests
{
    private static readonly LlmRequest UserTurn = new([new("user", "search for public facts")]);

    [Fact]
    public async Task GitHub_RequiresWindowsConfigAndToken_AndUsesSeparateRuntimeOnlyOnOptIn()
    {
        Assert.False(GitHubCopilotOptions.Bind(new ConfigurationBuilder().Build()).WebSearchEnabled);
        var options = new GitHubCopilotOptions(ClientId: "test-client", BackgroundCalls: true, WebSearchEnabled: true);
        Assert.False(GitHubCopilotProvider.IsWebSearchConfigured(windows: false, options));
        Assert.False(GitHubCopilotProvider.IsWebSearchConfigured(windows: true, options with { ClientId = null }));
        Assert.False(GitHubCopilotProvider.IsWebSearchConfigured(windows: true, options with { WebSearchEnabled = false }));

        var plain = new RecordingRuntime();
        var search = new RecordingRuntime();
        var secrets = new MemorySecretStore();
        using var auth = new GitHubAuthService(options, secrets, new ScriptedHttp());
        var provider = new GitHubCopilotProvider(options, auth, plain, search);
        Assert.False(provider.SupportsWebSearch);
        await Assert.ThrowsAsync<NotSupportedException>(() => provider.CompleteAsync(UserTurn with { WebSearch = true }));
        secrets.Write(SecretNames.GitHubCopilotTokens, """{"AccessToken":"synthetic-token"}""");
        var normal = await provider.CompleteAsync(UserTurn);
        Assert.Equal("fake answer", normal.Text);
        Assert.False(Assert.Single(plain.Turns).WebSearch);
        Assert.Empty(search.Turns);

        await Assert.ThrowsAsync<NotSupportedException>(() => provider.CompleteAsync(UserTurn with
        {
            WebSearch = true, Background = true,
        }));
        await Assert.ThrowsAsync<NotSupportedException>(() => provider.CompleteAsync(UserTurn with
        {
            WebSearch = true, Attachments = [new LlmAttachment("image", ImageBytes: [1])],
        }));
        Assert.Empty(search.Turns);
        Assert.Equal(OperatingSystem.IsWindows(), provider.SupportsWebSearch);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("fake answer", (await provider.CompleteAsync(UserTurn with { WebSearch = true })).Text);
            var turn = Assert.Single(search.Turns);
            Assert.True(turn.WebSearch);
            Assert.Equal("synthetic-token", turn.Token);
            Assert.Null(turn.Byok);
        }
        else
        {
            await Assert.ThrowsAsync<NotSupportedException>(() => provider.CompleteAsync(UserTurn with { WebSearch = true }));
            Assert.Empty(search.Turns);
        }
        Assert.Single(plain.Turns);
    }

    [Theory]
    [InlineData("GitHub Copilot CLI 1.0.130-12.\r\nRun 'copilot update' to check for updates.", true)]
    [InlineData("GitHub Copilot CLI 1.0.130-13.", false)]
    [InlineData("GitHub Copilot CLI 1.0.131.", false)]
    [InlineData("wrong CLI 1.0.130-12.", false)]
    public void GitHub_RequiresTheExactlyQualifiedCli(string stdout, bool qualified) =>
        Assert.Equal(qualified, CopilotSearchCliQualification.IsQualified(stdout));

    [WindowsFact]
    public async Task GitHub_SearchRefreshErrorsNeverReachTheClientVerbatim()
    {
        var options = new GitHubCopilotOptions(ClientId: "test-client", WebSearchEnabled: true);
        var runtime = new RecordingRuntime();
        var secrets = ExpiredGitHubToken();
        using var auth = new GitHubAuthService(options, secrets, new ScriptedHttp()
        {
            OnRequest = () => throw new HttpRequestException("synthetic sensitive diagnostic"),
        });
        var provider = new GitHubCopilotProvider(options, auth, new RecordingRuntime(), runtime);
        var failure = await Assert.ThrowsAsync<GitHubAuthException>(
            () => provider.CompleteAsync(UserTurn with { WebSearch = true }));
        Assert.DoesNotContain("sensitive", failure.ToString());
        Assert.Empty(runtime.Turns);
    }

    [WindowsFact]
    public async Task GitHub_SearchRefreshHasItsOwnBudgetButRetainsLateRotatedToken()
    {
        var options = new GitHubCopilotOptions(ClientId: "test-client", WebSearchEnabled: true);
        var runtime = new RecordingRuntime();
        var handler = new SlowGitHubRefresh();
        using var auth = new GitHubAuthService(options, ExpiredGitHubToken(), handler);
        var provider = new GitHubCopilotProvider(options, auth, new RecordingRuntime(), runtime)
        {
            SearchTokenTimeout = TimeSpan.FromMilliseconds(50),
        };
        await Assert.ThrowsAsync<TimeoutException>(() => provider.CompleteAsync(UserTurn with { WebSearch = true }));
        Assert.Empty(runtime.Turns);
        handler.Release.TrySetResult();
        Assert.Equal("rotated-token", await auth.GetAccessTokenAsync());
        Assert.Equal(1, handler.Calls);
    }

    private static MemorySecretStore ExpiredGitHubToken()
    {
        var secrets = new MemorySecretStore();
        secrets.Write(SecretNames.GitHubCopilotTokens,
            """{"AccessToken":"old-token","RefreshToken":"refresh","ExpiresAt":"2000-01-01T00:00:00+00:00"}""");
        return secrets;
    }

    private sealed class SlowGitHubRefresh : HttpMessageHandler
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            await Release.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"access_token":"rotated-token","expires_in":28800}"""),
            };
        }
    }

    [Fact]
    public void Strata_RequiresOptInKeyAndLoopbackOnLinux()
    {
        const string local = "http://127.0.0.1:8080/v1";
        Assert.True(StrataWebSearchProvider.CanConfigure(true, true, local, true));
        Assert.False(StrataWebSearchProvider.CanConfigure(false, true, local, true));
        Assert.False(StrataWebSearchProvider.CanConfigure(true, false, local, true));
        Assert.False(StrataWebSearchProvider.CanConfigure(true, true, local, false));
        Assert.False(StrataWebSearchProvider.CanConfigure(true, true, "https://example.com/v1", true));
        Assert.False(StrataWebSearchProvider.CanConfigure(true, true, "http://127.0.0.1:8080/v1?foo=bar", true));
    }

    [Fact]
    public async Task Strata_DefaultTurnsStayPlain_AndSearchDoesNotFallBack()
    {
        var runtime = new RecordingRuntime();
        using var tavily = new TavilySearchClient("synthetic-secret", new ScriptedHttp());
        using var http = new ScriptedHttp("""{"model":"strata","choices":[{"message":{"content":"direct HTTP answer"}}]}""");
        var options = new OpenAiCompatOptions("http://127.0.0.1:8080/v1", Model: "strata");
        var plain = new OpenAiCompatProvider(options, http);
        var provider = new StrataWebSearchProvider(plain, options, runtime, tavily);
        Assert.Equal("direct HTTP answer", (await provider.CompleteAsync(UserTurn)).Text);
        Assert.Empty(runtime.Turns);
        if (OperatingSystem.IsLinux())
        {
            Assert.Equal("fake answer", (await provider.CompleteAsync(UserTurn with { WebSearch = true })).Text);
            var turn = Assert.Single(runtime.Turns);
            Assert.Null(turn.Token);
            Assert.Null(turn.Byok!.ApiKey);
        }
        else
        {
            await Assert.ThrowsAsync<NotSupportedException>(() => provider.CompleteAsync(UserTurn with { WebSearch = true }));
            Assert.Empty(runtime.Turns);
        }
        await Assert.ThrowsAsync<NotSupportedException>(() => plain.CompleteAsync(UserTurn with { WebSearch = true }));
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task GitHub_SdkAllowlistUsesWorkingMcpName_AndRetainsManualReject()
    {
        var turn = new CopilotTurn("system", "prompt", null, "synthetic-token", WebSearch: true);
        var session = SdkCopilotRuntime.SessionOptions(turn, "work", "eva-test");
        SdkCopilotRuntime.ConfigureSearch(session, turn, CopilotRuntimeProfile.GitHubSearch, default);

        Assert.Empty(SdkCopilotRuntime.CliArguments(CopilotRuntimeProfile.GitHubSearch));
        Assert.Equal(["--disable-builtin-mcps"], SdkCopilotRuntime.CliArguments(CopilotRuntimeProfile.Plain));
        Assert.Equal(["--disable-builtin-mcps"], SdkCopilotRuntime.CliArguments(CopilotRuntimeProfile.StrataSearch));
        Assert.Equal(["github-mcp-server/web_search"], session.Tools!.AvailableTools);
        Assert.Equal(["web_search"], session.GitHub!.Mcp!.AdditionalTools);
        Assert.Empty(session.Mcp!.DisabledServers!);
        Assert.Empty(session.Mcp.Servers!);
        Assert.False(session.Tools.LargeOutput!.Enabled);
        Assert.False(session.EnableConfigDiscovery);
        Assert.Equal(PermissionMode.Manual, session.Permissions!.Mode);
        var decision = await session.Permissions.OnRequest!(new PermissionRequestCustomTool
        {
            ToolName = "web_search", ToolDescription = "test",
        }, null!);
        Assert.Contains("Reject", decision.GetType().Name);
    }

    [Fact]
    public void Strata_ApprovesOnlyExactTypedToolName()
    {
        Assert.Contains("Approve", SdkCopilotRuntime.SearchPermission(new PermissionRequestCustomTool
        {
            ToolName = SdkCopilotRuntime.StrataToolName, ToolDescription = "test",
        }).GetType().Name);
        Assert.Contains("Reject", SdkCopilotRuntime.SearchPermission(new PermissionRequestCustomTool
        {
            ToolName = "EVA_WEB_SEARCH", ToolDescription = "test",
        }).GetType().Name);
        Assert.Contains("Reject", SdkCopilotRuntime.SearchPermission(null!).GetType().Name);
    }

    [Fact]
    public async Task Tavily_SendsOnlyBoundedBasicQueryToFixedHttpsEndpoint_AndDropsExtras()
    {
        var handler = new RecordingTavilyHandler("""
            {"answer":"do not forward","results":[
              {"title":"bad","url":"file:///tmp/test","content":"bad"},
              {"title":"one","url":"https://one.test/","content":"snippet","raw_content":"do not forward"},
              {"title":"two","url":"https://two.test/"},
              {"title":"three","url":"https://three.test/"},
              {"title":"four","url":"https://four.test/"}]}
            """);
        using var client = new TavilySearchClient("synthetic-secret", handler);

        var hits = await client.SearchAsync("  public fact  ", default);
        Assert.Equal(["one", "two", "three"], hits.Select(x => x.Title));
        Assert.Equal("snippet", hits[0].Snippet);
        Assert.Equal("https://api.tavily.com/search", handler.Uri);
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal("Bearer synthetic-secret", handler.Authorization);
        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Equal("public fact", body.RootElement.GetProperty("query").GetString());
        Assert.Equal("basic", body.RootElement.GetProperty("search_depth").GetString());
        Assert.Equal(3, body.RootElement.GetProperty("max_results").GetInt32());
        Assert.All(body.RootElement.EnumerateObject().Where(p => p.Name.StartsWith("include_", StringComparison.Ordinal)),
            p => Assert.False(p.Value.GetBoolean()));
        Assert.DoesNotContain("synthetic-secret", handler.Body!);
        await Assert.ThrowsAsync<ArgumentException>(() => client.SearchAsync("new\nline", default));
        await Assert.ThrowsAsync<ArgumentException>(() => client.SearchAsync(new string('x', 401), default));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Tavily_RejectsOversizedResponse()
    {
        using var client = new TavilySearchClient("synthetic-secret", new RecordingTavilyHandler(new string('x', 140_000)));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.SearchAsync("public fact", default));
    }

    private sealed class RecordingTavilyHandler(string body) : HttpMessageHandler
    {
        public string? Uri { get; private set; }
        public string? Authorization { get; private set; }
        public HttpMethod? Method { get; private set; }
        public string? Body { get; private set; }
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Uri = request.RequestUri!.AbsoluteUri;
            Authorization = request.Headers.Authorization?.ToString();
            Method = request.Method;
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }

    private sealed class RecordingRuntime : ICopilotRuntime
    {
        public List<CopilotTurn> Turns { get; } = [];
        public bool IsAvailable => true;

        public async IAsyncEnumerable<string> StreamAsync(CopilotTurn turn, [EnumeratorCancellation] CancellationToken ct)
        {
            Turns.Add(turn);
            await Task.Yield();
            yield return "fake answer";
        }
    }
}
