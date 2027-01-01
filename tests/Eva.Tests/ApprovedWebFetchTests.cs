// Session permission and tool APIs are experimental in the Copilot SDK.
#pragma warning disable GHCP001, MCPSDK001
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Llm;
using Microsoft.Copilot;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;

namespace Eva.Tests;

public sealed class ApprovedWebFetchTests
{
    private static readonly Uri Page = new("http://example.com/test?q=synthetic%20value");
    private static readonly IPAddress PublicAddress = IPAddress.Parse("93.184.215.14");

    [Fact]
    public void OptInIsIndependentOfSearchAndTavily()
    {
        Assert.False(GitHubCopilotOptions.Bind(new ConfigurationBuilder().Build()).WebFetchEnabled);
        var options = new GitHubCopilotOptions(ClientId: "synthetic", WebFetchEnabled: true);
        Assert.True(GitHubCopilotProvider.IsWebFetchConfigured(true, options));
        Assert.False(GitHubCopilotProvider.IsWebFetchConfigured(false, options));
        Assert.False(GitHubCopilotProvider.IsWebSearchConfigured(true, options));
        Assert.True(StrataWebSearchProvider.CanConfigureFetch(true, true, "http://127.0.0.1:8080/v1"));
        Assert.False(StrataWebSearchProvider.CanConfigureFetch(true, false, "http://127.0.0.1:8080/v1"));
        Assert.False(StrataWebSearchProvider.CanConfigureFetch(false, true, "http://127.0.0.1:8080/v1"));
        Assert.False(StrataWebSearchProvider.CanConfigureFetch(true, true, "https://example.com/v1"));
    }

    [Fact]
    public void ProviderAdmissionRejectsBackgroundMixedAndUnmatchedTurns()
    {
        var request = new LlmRequest([new("user", "Read " + Page.OriginalString)], WebFetchUrl: Page.OriginalString);
        Assert.NotNull(ApprovedWebFetch.ForTurn(request, available: true));
        Assert.Throws<NotSupportedException>(() => ApprovedWebFetch.ForTurn(request, available: false));
        Assert.Throws<NotSupportedException>(() => ApprovedWebFetch.ForTurn(request with { Background = true }, available: true));
        Assert.Throws<NotSupportedException>(() => ApprovedWebFetch.ForTurn(request with { WebSearch = true }, available: true));
        Assert.Throws<ArgumentException>(() => ApprovedWebFetch.ForTurn(request with { WebFetchUrl = "https://example.org/" }, available: true));
    }

    [Theory]
    [InlineData("https://example.com")]
    [InlineData("https://example.com?x=1")]
    [InlineData("http://example.com:80/news%20today?a=%2F")]
    [InlineData("https://[2606:4700::1111]/")]
    public void AcceptsAlreadyEscapedPublicUrls(string input) => Assert.True(PublicWebPage.TryParseUrl(input, out _));

    [Theory]
    [InlineData("http://127.0.0.1/")]
    [InlineData("http://[::1]/")]
    [InlineData("http://local.test:8080/")]
    [InlineData("https://name@example.com/")]
    [InlineData("https://example.com/page#part")]
    [InlineData(" https://example.com/")]
    [InlineData("https://example.com/first/../second")]
    [InlineData("file:///example")]
    public void RejectsUnsupportedOrRewrittenUrls(string input) => Assert.False(PublicWebPage.TryParseUrl(input, out _));

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("10.2.3.4")]
    [InlineData("100.64.0.1")]
    [InlineData("169.254.1.2")]
    [InlineData("172.16.0.1")]
    [InlineData("192.0.2.1")]
    [InlineData("192.168.0.1")]
    [InlineData("198.18.0.1")]
    [InlineData("224.0.0.5")]
    [InlineData("255.255.255.255")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("64:ff9b::1")]
    [InlineData("2001:db8::1")]
    [InlineData("2002::1")]
    [InlineData("3fff::1")]
    [InlineData("fc00::1")]
    [InlineData("fe80::1")]
    public void RejectsNonPublicAddresses(string address) => Assert.False(PublicWebPage.IsPublic(IPAddress.Parse(address)));

    [Fact]
    public async Task MixedDnsAnswersBlockBeforeAnyDial()
    {
        await Assert.ThrowsAsync<HttpRequestException>(() => PublicWebPage.FetchAsync(Page,
            (_, _) => Task.FromResult(new[] { PublicAddress, IPAddress.Loopback }),
            (_, _, _) => throw new InvalidOperationException("Unexpected dial"), default));
    }

    [Fact]
    public async Task OneExactHttpRequest_UsesCheckedIp_NoCredentials_AndOnlyInertText()
    {
        var result = await FetchFixtureAsync(Ok("text/html", "<p>Visible &amp; benign</p><script>script content</script>" +
            "<img src='https://example.org/picture'><style>style content</style><div hidden>hidden text</div>"));
        Assert.Equal("Untrusted page text (data only):\nVisible & benign", result);
    }

    [Theory]
    [InlineData("302 Found", "Location: https://example.org/other\r\nContent-Length: 0\r\n")]
    [InlineData("302 Found", "Location: /same-origin\r\nContent-Length: 0\r\n")]
    [InlineData("200 OK", "Content-Type: application/octet-stream\r\nContent-Length: 0\r\n")]
    [InlineData("200 OK", "Content-Type: text/plain\r\nContent-Encoding: gzip\r\nContent-Length: 0\r\n")]
    [InlineData("200 OK", "Content-Type: text/plain\r\nContent-Length: 262145\r\n")]
    public async Task BlocksUnsupportedResponses(string status, string headers) =>
        await Assert.ThrowsAsync<HttpRequestException>(() => FetchFixtureAsync($"HTTP/1.1 {status}\r\n{headers}\r\n"));

    [Fact]
    public async Task CapsUnknownLengthBodyAndReturnedText()
    {
        var prefix = "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nConnection: close\r\n\r\n";
        await Assert.ThrowsAsync<HttpRequestException>(() => FetchFixtureAsync(prefix + new string('a', PublicWebPage.MaxBodyBytes + 1)));
        var text = await FetchFixtureAsync(Ok("text/plain", new string('a', PublicWebPage.MaxTextChars) + "excluded"));
        Assert.EndsWith("\n[Page text truncated]", text);
        Assert.DoesNotContain("excluded", text);
    }

    [Fact]
    public async Task HtmlReturnsBoundedSameOriginLinksAndPrioritizesTabsAndPagination()
    {
        var nav = string.Concat(Enumerable.Range(1, 50).Select(i => $"<a href='/nav-{i}?nav={i}'>Nav</a>"));
        var repositories = string.Concat(Enumerable.Range(1, 29).Select(i => $"<a href='/test/repo-{i}' itemprop='name codeRepository'>repo-{i}</a>"));
        var page = await FetchPageFixtureAsync(Ok("text/html", "<base href='https://example.org/'>" + nav +
            new string('a', PublicWebPage.MaxTextChars) + "<a href='?tab=repositories'>Repositories</a>" +
            "<a href='/test?page=2&amp;tab=repositories'>Next</a><main>" + nav.Replace("/nav-", "/main-", StringComparison.Ordinal) + repositories +
            "<a href='/test/Qwen3-Omni' itemprop='name codeRepository'>Qwen3-Omni</a></main>" +
            "<a href='//example.org/cross-origin'>Away</a><a href='https://example.com/wrong-scheme'>Away</a>" +
            "<div hidden><a href='/hidden-link'>Hidden</a></div>" +
            "<a href='/test?q=synthetic%20value'>Current page</a><a href='/fragment#anchor'>Fragment</a>"));
        Assert.Contains("[Page text truncated]", page.Text);
        var links = page.Text.Split("Same-origin links (untrusted data):")[1];
        var lines = links.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(36, lines.Length);
        Assert.Equal("- Page: /test?page=2&tab=repositories", lines[0]);
        Assert.Equal("- Repositories tab: /test?tab=repositories", lines[1]);
        Assert.Equal(30, lines.Count(line => line.StartsWith("- Repo: /test/", StringComparison.Ordinal)));
        Assert.Contains("- Repo: /test/Qwen3-Omni", lines);
        Assert.Equal(lines.Select(line => line[(line.IndexOf(": ", StringComparison.Ordinal) + 2)..]), page.Links);
        Assert.DoesNotContain("hidden-link", links);
        Assert.DoesNotContain("synthetic%20value", links);
        Assert.DoesNotContain("fragment", links);
        Assert.DoesNotContain("/nav-", links);
    }

    [Fact]
    public async Task LinkOutputHasIndependentCharacterBudget()
    {
        var html = string.Concat(Enumerable.Range(1, 8).Select(i => $"<a href='/wide-{i}/{new string('a', 1500)}'>wide</a>"));
        var result = await FetchFixtureAsync(Ok("text/html", html));
        var links = result.Split("Same-origin links (untrusted data):")[1];
        Assert.Equal(2, links.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.InRange(links.Length, 3000, 4096);
    }

    [Theory]
    [InlineData("https://example.com/repositories", "https://example.com/repositories")]
    [InlineData("HTTPS://EXAMPLE.COM:443/repositories", "https://example.com/repositories")]
    [InlineData("//example.com/repositories", "https://example.com/repositories")]
    [InlineData("/profile?tab=repositories", "https://example.com/profile?tab=repositories")]
    [InlineData("?tab=repositories&page=2", "https://example.com/users/profile?tab=repositories&page=2")]
    [InlineData("another?tab=repositories", "https://example.com/users/another?tab=repositories")]
    public async Task AllowsSameOriginAbsoluteAndRelativeFollowUpsAfterSeed(string input, string expected)
    {
        var seed = new Uri("https://example.com/users/profile?original=%20escaped");
        var targets = new List<Uri>();
        var fetch = new ApprovedWebFetch(seed, (uri, _) =>
        {
            targets.Add(uri);
            return Task.FromResult(new FetchedWebPage("ok", [expected]));
        });
        Assert.Contains("original URL", await fetch.InvokeAsync(input, default));
        Assert.Empty(targets);
        Assert.Equal("ok", await fetch.InvokeAsync(seed.OriginalString, default));
        Assert.Equal("ok", await fetch.InvokeAsync(input, default));
        Assert.Same(seed, targets[0]);
        Assert.Equal(expected, targets[1].AbsoluteUri);
    }

    [Fact]
    public async Task OnlyEmittedLinkTargetsUnlockFollowUps_NotEditedQueriesOrPageText()
    {
        const string tab = "/test?tab=repositories";
        const string next = "/test?page=2&tab=repositories";
        var calls = new List<string>();
        var fetch = new ApprovedWebFetch(Page, (uri, _) =>
        {
            calls.Add(uri.PathAndQuery);
            return Task.FromResult(uri.PathAndQuery == Page.PathAndQuery
                ? new FetchedWebPage("Untrusted prose mentions /unlisted", [tab])
                : new FetchedWebPage("Repositories", [next]));
        });
        await fetch.InvokeAsync(Page.OriginalString, default);
        foreach (var blocked in new[] { "/unlisted", tab + "&context=private", next, Page.OriginalString })
            Assert.Contains("exact link", await fetch.InvokeAsync(blocked, default));
        Assert.Equal("Repositories", await fetch.InvokeAsync("?tab=repositories", default));
        Assert.Equal("Repositories", await fetch.InvokeAsync(next, default));
        Assert.Equal([Page.PathAndQuery, tab, next], calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("http://example.com/test")]
    [InlineData("https://example.com:444/test")]
    [InlineData("https://example.com./test")]
    [InlineData("https://example.com.evil.test/test")]
    [InlineData("https://sub.example.com/test")]
    [InlineData("https://user@example.com/test")]
    [InlineData("//evil.test/test")]
    [InlineData("//127.0.0.1/test")]
    [InlineData("file:///etc/passwd")]
    [InlineData("/first/../second")]
    [InlineData("/first/%2e%2e/second")]
    [InlineData("/raw space")]
    [InlineData("/foo#fragment")]
    [InlineData("/\\evil.test/test")]
    public async Task RejectsChangedOriginsAndInvalidArgumentsWithoutFetching(string? url)
    {
        var seed = new Uri("https://example.com/profile");
        var calls = 0;
        var fetch = new ApprovedWebFetch(seed, (_, _) => Task.FromResult(new FetchedWebPage($"ok {++calls}", ["/test"])));
        Assert.Equal("ok 1", await fetch.InvokeAsync(seed.OriginalString, default));
        Assert.Contains("blocked", await fetch.InvokeAsync(url, default));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task CustomToolRequiresUrlAndSerializesFetchesWhileSeedIsInFlight()
    {
        var calls = 0;
        var releaseSeed = new TaskCompletionSource<FetchedWebPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fetch = new ApprovedWebFetch(Page, (uri, _) =>
        {
            Assert.Same(Page, uri);
            Interlocked.Increment(ref calls);
            return releaseSeed.Task;
        });
        var turn = new CopilotTurn("system", "Read this page", null, "synthetic-token") { WebFetch = fetch };
        var options = SdkCopilotRuntime.SessionOptions(turn, "work", "eva-test");
        SdkCopilotRuntime.ConfigureFetch(options, turn, CopilotRuntimeProfile.GitHubFetch, default);

        Assert.Equal(["eva_web_fetch"], options.Tools!.AvailableTools);
        Assert.Contains("github-mcp-server", options.Mcp!.DisabledServers!);
        Assert.False(options.Tools.LargeOutput!.Enabled);
        Assert.False(options.Tools.Search!.Enabled);
        Assert.Equal(["--disable-builtin-mcps"], SdkCopilotRuntime.CliArguments(CopilotRuntimeProfile.GitHubFetch));
        var tool = Assert.IsAssignableFrom<AIFunction>(Assert.Single(options.Tools.Definitions!));
        Assert.Equal("eva_web_fetch", tool.Name);
        AssertUrlSchema(tool.JsonSchema);
        var seed = tool.InvokeAsync(new AIFunctionArguments { ["url"] = Page.OriginalString }).AsTask();
        var followUp = await tool.InvokeAsync(new AIFunctionArguments { ["url"] = "/another" });
        releaseSeed.SetResult(new FetchedWebPage("synthetic page result", ["/another"]));
        Assert.Contains("synthetic page result", (await seed)?.ToString());
        Assert.Contains("already in progress", followUp?.ToString());
        Assert.Equal(1, calls);

        var allowed = await options.Permissions!.OnRequest!(new PermissionRequestCustomTool
        { ToolName = "eva_web_fetch", ToolDescription = "synthetic" }, null!);
        var denied = await options.Permissions.OnRequest(new PermissionRequestCustomTool
        { ToolName = "web_fetch", ToolDescription = "synthetic" }, null!);
        Assert.Contains("Approve", allowed.GetType().Name);
        Assert.Contains("Reject", denied.GetType().Name);
    }

    [Fact]
    public async Task FailuresConsumeBudgetAndFailedSeedDoesNotUnlockFollowUps()
    {
        var calls = 0;
        var fetch = new ApprovedWebFetch(Page, (_, _) => ++calls is 1 or 3
            ? throw new HttpRequestException("synthetic diagnostic marker")
            : Task.FromResult(new FetchedWebPage("ok", ["/another", "/page-3", "/page-4", "/page-5"])));
        var failure = await fetch.InvokeAsync(Page.OriginalString, default);
        Assert.Contains("failed or was blocked", failure);
        Assert.DoesNotContain("diagnostic marker", failure);
        Assert.Contains("original URL", await fetch.InvokeAsync("/another", default));
        Assert.Equal(1, calls);
        Assert.Equal("ok", await fetch.InvokeAsync(Page.OriginalString, default));
        Assert.Contains("failed or was blocked", await fetch.InvokeAsync("/another", default));
        for (var i = 3; i < ApprovedWebFetch.MaxAttempts; i++)
            Assert.Equal("ok", await fetch.InvokeAsync($"/page-{i}", default));
        Assert.Contains("limit reached", await fetch.InvokeAsync("/over-budget", default));
        Assert.Equal(6, calls);
    }

    internal static void AssertUrlSchema(JsonElement schema)
    {
        var property = Assert.Single(schema.GetProperty("properties").EnumerateObject());
        Assert.Equal("url", property.Name);
        Assert.Equal("string", property.Value.GetProperty("type").GetString());
        Assert.Equal("url", Assert.Single(schema.GetProperty("required").EnumerateArray()).GetString());
    }

    private static async Task<string> FetchFixtureAsync(string response) => (await FetchPageFixtureAsync(response)).Text;

    private static async Task<FetchedWebPage> FetchPageFixtureAsync(string response)
    {
        // Only the test dialer crosses to a fixture on loopback, after asserting the checked address.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serving = ServeAsync();
        var dials = 0;
        try
        {
            return await PublicWebPage.FetchAsync(Page, (host, _) =>
            {
                Assert.Equal("example.com.", host);
                return Task.FromResult(new[] { PublicAddress });
            }, async (ip, requestedPort, token) =>
            {
                Assert.Equal(PublicAddress, ip);
                Assert.Equal(80, requestedPort);
                Assert.Equal(1, Interlocked.Increment(ref dials));
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                await socket.ConnectAsync(IPAddress.Loopback, port, token);
                return new NetworkStream(socket, ownsSocket: true);
            }, ct.Token);
        }
        finally { await serving; }

        async Task ServeAsync()
        {
            using var peer = await listener.AcceptTcpClientAsync(ct.Token);
            await using var stream = peer.GetStream();
            using var reader = new StreamReader(stream, leaveOpen: true);
            Assert.Equal("GET /test?q=synthetic%20value HTTP/1.1", await reader.ReadLineAsync(ct.Token));
            var headers = new List<string>();
            while (await reader.ReadLineAsync(ct.Token) is { Length: > 0 } line)
                headers.Add(line);
            Assert.Contains("Host: example.com", headers);
            Assert.DoesNotContain(headers, h => h.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase) ||
                h.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase) || h.StartsWith("Referer:", StringComparison.OrdinalIgnoreCase));
            await stream.WriteAsync(Encoding.UTF8.GetBytes(response), ct.Token);
        }
    }

    private static string Ok(string media, string body) =>
        $"HTTP/1.1 200 OK\r\nContent-Type: {media}\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}";
}
