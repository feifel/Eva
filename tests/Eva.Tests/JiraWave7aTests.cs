using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Jira;
using Eva.Backend.Services.Requests;

namespace Eva.Tests;

/// <summary>
/// Wave 7a (§14.1 row 7) — the JIRA client + the <c>jira</c> collector adapter:
/// auth modes (Cloud Basic / Server Bearer, secret-store resolved, never logged),
/// the separate Cloud and Data Center search contracts, the
/// unavailable discipline (missing credentials / 401 / 403 →
/// <see cref="JiraCollectorUnavailableException"/>, the collector service's throttle
/// owns it), the config-driven saved views (JSON map + flat <c>view.&lt;key&gt;</c>
/// entries), the cross-view merge (one issue in two views files ONCE carrying both),
/// the field mapping (summary/status/assignee/issuetype/project + ADF description
/// extraction) and the bounded pagination. All through the canned fake seam — no
/// network, no credentials (§13 MockProvider discipline).
/// </summary>
public sealed class JiraWave7aTests
{
    // -- JiraClient: auth modes ----------------------------------------------------------------------

    /// <summary>A capturing transport: records (method, path, Authorization header)
    /// per request and answers with a canned (status, body) pair per path predicate.</summary>
    private sealed class CapturingHandler(params (string PathContains, HttpStatusCode Status, string Body)[] routes)
        : HttpMessageHandler
    {
        public List<(string Method, string Path, string? Authorization, string Query, string? Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add((request.Method.Method, path,
                request.Headers.Authorization?.ToString(), request.RequestUri.Query,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));

            foreach (var (pathContains, status, body) in routes)
            {
                if (path.Contains(pathContains, StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(status)
                    {
                        Content = new StringContent(body, Encoding.UTF8, "application/json"),
                    };
                }
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{\"error\":\"fake: unknown route\"}",
                    Encoding.UTF8, "application/json"),
            };
        }
    }

    private const string EmptySearchAnswer = """{"issues":[],"maxResults":50,"startAt":0,"total":0}""";

    [Fact]
    public async Task JiraClient_CloudMode_SendsBasicAuthFromTheSecretStore()
    {
        var handler = new CapturingHandler(("/rest/api/3/search/jql", HttpStatusCode.OK, EmptySearchAnswer));
        using var client = new JiraClient(new JiraOptions(), new JiraCollectorFake.FakeSecretStore(), handler);

        await client.SearchAsync("project = MP", 0, 50);

        var call = Assert.Single(handler.Calls);
        Assert.Equal("POST", call.Method);
        Assert.Equal("/rest/api/3/search/jql", call.Path);
        var expected = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            JiraCollectorFake.Email + ":" + JiraCollectorFake.Pat));
        Assert.Equal("Basic " + expected, call.Authorization);
    }

    [Fact]
    public async Task JiraClient_ServerMode_SendsBearerWithV2AndKeepsTheContextPath()
    {
        var handler = new CapturingHandler(("/jira/rest/api/2/search", HttpStatusCode.OK, EmptySearchAnswer));
        using var client = new JiraClient(
            new JiraOptions { AuthMode = JiraAuthMode.Server, BaseUrl = "https://jira.example.test/jira" },
            new PatOnlySecretStore(), handler);

        await client.SearchAsync("project = MP", 12, 50);

        var call = Assert.Single(handler.Calls);
        Assert.Equal("Bearer " + JiraCollectorFake.Pat, call.Authorization);
        Assert.Equal("GET", call.Method);
        Assert.Equal("/jira/rest/api/2/search", call.Path);
        Assert.Contains("jql=project%20%3D%20MP&startAt=12&maxResults=50&fields=", call.Query);
        Assert.Null(call.Body);
    }

    [Fact]
    public async Task JiraClient_MissingPat_ThrowsUnavailable_WithoutACall()
    {
        var handler = new CapturingHandler();
        var client = new JiraClient(new JiraOptions(), new EmptySecretStore(), handler);

        await Assert.ThrowsAsync<JiraCollectorUnavailableException>(
            () => client.SearchAsync("project = MP", 0, 50));
        Assert.Empty(handler.Calls); // the honest "not configured" state fails BEFORE the network
    }

    [Fact]
    public async Task JiraClient_CloudMode_MissingEmail_ThrowsUnavailable()
    {
        var handler = new CapturingHandler();
        var client = new JiraClient(new JiraOptions(), new PatOnlySecretStore(), handler);

        await Assert.ThrowsAsync<JiraCollectorUnavailableException>(
            () => client.SearchAsync("project = MP", 0, 50));
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task JiraClient_RefusedCredentials_ThrowUnavailable()
    {
        var handler = new CapturingHandler(("rest/api/3/search", HttpStatusCode.Unauthorized, "{}"));
        var client = new JiraClient(new JiraOptions(), new JiraCollectorFake.FakeSecretStore(), handler);

        var ex = await Assert.ThrowsAsync<JiraCollectorUnavailableException>(
            () => client.SearchAsync("project = MP", 0, 50));
        Assert.Contains("401", ex.Message, StringComparison.Ordinal);
        Assert.Equal("/rest/api/3/search/jql", Assert.Single(handler.Calls).Path);
    }

    [Fact]
    public async Task JiraClient_ServerError_ThrowsApiException_WithTheStatusOnly()
    {
        var handler = new CapturingHandler(("rest/api/3/search", HttpStatusCode.InternalServerError,
            "{\"secret\":\"leak-me\"}"));
        var client = new JiraClient(new JiraOptions(), new JiraCollectorFake.FakeSecretStore(), handler);

        var ex = await Assert.ThrowsAsync<JiraApiException>(
            () => client.SearchAsync("project = MP", 0, 50));
        Assert.Equal(500, ex.StatusCode);
        Assert.DoesNotContain("leak-me", ex.Message, StringComparison.Ordinal); // status-only (§9)
    }

    [Fact]
    public async Task JiraClient_CloudSearch_SendsTheCursorAndNeverAnOffset()
    {
        var handler = new CapturingHandler(("/rest/api/3/search/jql", HttpStatusCode.OK, EmptySearchAnswer));
        using var client = new JiraClient(new JiraOptions(), new JiraCollectorFake.FakeSecretStore(), handler);

        await client.SearchAsync("project = MP", 0, 50);
        await client.SearchAsync("project = MP", 50, 50, nextPageToken: "opaque/+?=");

        Assert.Collection(handler.Calls,
            first => Assert.False(JsonNode.Parse(first.Body!)!.AsObject().ContainsKey("nextPageToken")),
            next => Assert.Equal("opaque/+?=", (string?)JsonNode.Parse(next.Body!)!["nextPageToken"]));
        Assert.All(handler.Calls, call =>
        {
            Assert.Equal("POST", call.Method);
            Assert.Equal("/rest/api/3/search/jql", call.Path);
            var body = JsonNode.Parse(call.Body!)!.AsObject();
            Assert.Equal("project = MP", (string?)body["jql"]);
            Assert.Equal(50, (int?)body["maxResults"]);
            Assert.Contains("description", body["fields"]!.AsArray().Select(field => (string?)field));
            Assert.False(body.ContainsKey("startAt"));
        });
    }

    [Theory]
    [InlineData(JiraAuthMode.Server, "/rest/api/2", null)]
    [InlineData(JiraAuthMode.Cloud, "/rest/api/3", "cloud-account-id")]
    public async Task JiraClient_LookupsUseTheConfiguredApiVersion(
        JiraAuthMode mode, string path, string? accountId)
    {
        var handler = new CapturingHandler(
            (path + "/issue/MP-1", HttpStatusCode.OK, """{"id":"123"}"""),
            (path + "/myself", HttpStatusCode.OK, accountId is null
                ? """{"key":"server-user-key","name":"server-user"}"""
                : """{"accountId":"cloud-account-id"}"""));
        using var client = new JiraClient(new JiraOptions { AuthMode = mode },
            new JiraCollectorFake.FakeSecretStore(), handler);

        Assert.Equal("123", (string?)(await client.GetIssueAsync("MP-1"))["id"]);
        Assert.Equal(accountId, await client.GetMyAccountIdAsync());
        Assert.Equal(new[] { path + "/issue/MP-1", path + "/myself" }, handler.Calls.Select(c => c.Path));
    }

    [Theory]
    [InlineData(JiraAuthMode.Server, "/rest/api/2/search", HttpStatusCode.NotFound)]
    [InlineData(JiraAuthMode.Cloud, "/rest/api/3/search/jql", HttpStatusCode.BadRequest)]
    public async Task JiraClient_Search_DoesNotTryAnotherEndpoint(
        JiraAuthMode mode, string path, HttpStatusCode status)
    {
        var handler = new CapturingHandler((path, status, "{}"));
        using var client = new JiraClient(new JiraOptions { AuthMode = mode },
            new JiraCollectorFake.FakeSecretStore(), handler);

        var ex = await Assert.ThrowsAsync<JiraApiException>(
            () => client.SearchAsync("project = MP", 0, 50));

        Assert.Equal((int)status, ex.StatusCode);
        Assert.Equal(path, Assert.Single(handler.Calls).Path);
    }

    // -- JiraCollectorSettings: the config contract -------------------------------------------------------

    [Fact]
    public void ParseViews_MergesFlatKeysAndTheJsonMap_WithTheMapWinning()
    {
        var settings = new Dictionary<string, string>
        {
            ["view.flat-only"] = "jql from the flat key",
            ["views"] = """{"map-view":"jql from the map","shared":"map wins over flat"}""",
            // A conflicting flat key under the same name as a map entry — the map wins.
        };
        var views = JiraCollectorSettings.ParseViews(settings, out var error);

        Assert.Null(error);
        Assert.Equal(3, views.Count);
        Assert.Equal("jql from the flat key", views["flat-only"]);
        Assert.Equal("jql from the map", views["map-view"]);
        Assert.Equal("map wins over flat", views["shared"]);
    }

    [Fact]
    public void ParseViews_InvalidJson_DegradesToTheFlatKeysWithAnError()
    {
        var settings = new Dictionary<string, string>
        {
            ["view.flat"] = "jql ok",
            ["views"] = "{not json",
        };
        var views = JiraCollectorSettings.ParseViews(settings, out var error);

        Assert.NotNull(error);
        Assert.Single(views); // the flat key survives the degraded map
        Assert.Equal("jql ok", views["flat"]);
    }

    [Fact]
    public void ParseViews_NonObjectJson_ReportsTheError()
    {
        var views = JiraCollectorSettings.ParseViews(
            new Dictionary<string, string> { ["views"] = "[1,2,3]" }, out var error);

        Assert.NotNull(error);
        Assert.Empty(views);
    }

    [Fact]
    public void MatchesAuthMode_DisallowsOverridesAndTypos()
    {
        Assert.False(JiraCollectorSettings.MatchesAuthMode(
            new Dictionary<string, string> { ["authMode"] = "server" }, JiraAuthMode.Cloud));
        Assert.True(JiraCollectorSettings.MatchesAuthMode(
            new Dictionary<string, string> { ["authMode"] = "CLOUD" }, JiraAuthMode.Cloud));
        Assert.True(JiraCollectorSettings.MatchesAuthMode(new Dictionary<string, string>(), JiraAuthMode.Server));
        Assert.False(JiraCollectorSettings.MatchesAuthMode(
            new Dictionary<string, string> { ["authMode"] = "serve" }, JiraAuthMode.Server));
    }

    [Fact]
    public void TryResolveBaseUrl_RequiresMatchToLocalSite()
    {
        Assert.True(JiraCollectorSettings.TryResolveBaseUrl(new Dictionary<string, string>(),
            "https://jira.bottomline.tech", out var resolved, out _));
        Assert.Equal("https://jira.bottomline.tech", resolved);

        Assert.True(JiraCollectorSettings.TryResolveBaseUrl(
            new Dictionary<string, string> { ["baseUrl"] = "https://JIRA.BOTTOMLINE.tech:443/" },
            "https://jira.bottomline.tech", out resolved, out _));
        Assert.Equal("https://jira.bottomline.tech", resolved);

        Assert.False(JiraCollectorSettings.TryResolveBaseUrl(
            new Dictionary<string, string> { ["baseUrl"] = "not a url" },
            "https://jira.bottomline.tech", out _, out var error));
        Assert.NotNull(error);
    }

    [Theory]
    [InlineData("http://jira.example.test/jira")]
    [InlineData("http://localhost.example.test")]
    [InlineData("http://user@localhost.example.test")]
    [InlineData("https://user:secret@jira.example.test")]
    [InlineData("https://jira.example.test/jira?query=1")]
    [InlineData("https://jira.example.test/jira#fragment")]
    public async Task CredentialedClientsAndCollector_RejectUnsafeBaseUrls(string baseUrl)
    {
        var secrets = new UnexpectedSecretStore();
        var handler = new CapturingHandler();
        using var jira = new JiraClient(new JiraOptions { BaseUrl = baseUrl }, secrets, handler);
        using var tempo = new TempoClient(new TempoOptions { BaseUrl = baseUrl }, secrets, handler);
        Assert.False(jira.IsConfigured());
        var jiraError = await Assert.ThrowsAsync<JiraCollectorUnavailableException>(() => jira.GetMyAccountIdAsync());
        var tempoError = await Assert.ThrowsAsync<JiraCollectorUnavailableException>(() => tempo.SearchWorklogsAsync("2026-12-25", "2026-12-25"));
        Assert.DoesNotContain(baseUrl, jiraError.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(baseUrl, tempoError.Message, StringComparison.Ordinal);

        var collector = new JiraRequestCollector(new JiraOptions(), secrets, handler);
        var config = new TaskTypeConfig("JiraTickets", "jira", 60,
            new Dictionary<string, string> { ["baseUrl"] = baseUrl, ["view.v"] = "project = MP" });
        Assert.Empty((await collector.CollectAsync(config)).Items);
        Assert.Empty(handler.Calls);
    }

    [Theory]
    [InlineData("baseUrl", "https://unrelated.example.test/jira")]
    [InlineData("baseUrl", "https://jira.example.test:8443/jira")]
    [InlineData("baseUrl", "https://jira.example.test/other")]
    [InlineData("authMode", "server")]
    public async Task VaultJiraConfig_CannotRetargetSiteCredentials(string key, string value)
    {
        var transport = new CapturingHandler();
        var collector = new JiraRequestCollector(new JiraOptions { BaseUrl = "https://jira.example.test/jira" },
            new UnexpectedSecretStore(), transport);
        var config = new TaskTypeConfig("AnotherJiraType", "jira", 60,
            new Dictionary<string, string> { [key] = value, ["view.v"] = "project = MP" });

        Assert.Empty((await collector.CollectAsync(config)).Items);
        Assert.Empty(transport.Calls);
    }

    [Fact]
    public async Task TempoClient_OnlyReadsDedicatedSecret_AndUsesTheCloudQueryContract()
    {
        var transport = new CapturingHandler(("/4/worklogs", HttpStatusCode.OK, "{}"));
        var secrets = new TempoOnlySecretStore();
        using var client = new TempoClient(new TempoOptions(), secrets, transport);
        await Assert.ThrowsAsync<JiraCollectorUnavailableException>(() => client.SearchWorklogsAsync("2026-12-25", "2026-12-26"));
        Assert.Empty(transport.Calls);

        secrets.Token = "synthetic-tempo";
        await client.SearchWorklogsAsync("2026-12-25", "2026-12-26");
        var call = Assert.Single(transport.Calls);
        Assert.Equal("GET", call.Method);
        Assert.Equal("Bearer synthetic-tempo", call.Authorization);
        Assert.Equal("?from=2026-12-25&to=2026-12-26", call.Query);
    }

    [Theory]
    [InlineData("http://127.0.0.1:5080/jira")]
    [InlineData("http://[::1]:5080/jira")]
    [InlineData("http://localhost:5080/jira")]
    public void Collector_AllowsPlaintextLoopbackFixtures(string baseUrl)
    {
        Assert.True(JiraCollectorSettings.TryResolveBaseUrl(new Dictionary<string, string>(),
            baseUrl, out var effective, out _));
        Assert.Equal(baseUrl, effective);
    }

    [Fact]
    public async Task JiraClient_DefaultTransport_DoesNotFollowRedirect()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = new JiraClient(new JiraOptions
        {
            AuthMode = JiraAuthMode.Server,
            BaseUrl = $"http://127.0.0.1:{port}/jira",
        }, new PatOnlySecretStore());

        var serving = ServeRedirectAsync();
        try
        {
            var error = await Assert.ThrowsAsync<JiraApiException>(() => client.GetMyAccountIdAsync(ct.Token));
            Assert.Equal(302, error.StatusCode);
        }
        finally { await serving; }

        async Task ServeRedirectAsync()
        {
            using var peer = await listener.AcceptTcpClientAsync(ct.Token);
            await using var stream = peer.GetStream();
            using var reader = new StreamReader(stream, leaveOpen: true);
            Assert.Equal("GET /jira/rest/api/2/myself HTTP/1.1", await reader.ReadLineAsync(ct.Token));
            var headers = new List<string>();
            while (await reader.ReadLineAsync(ct.Token) is { Length: > 0 } line)
                headers.Add(line);
            Assert.Contains(headers, h => h.StartsWith("Authorization: Bearer ", StringComparison.OrdinalIgnoreCase));
            await stream.WriteAsync("HTTP/1.1 302 Found\r\nLocation: /redirected\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), ct.Token);
        }
    }

    // -- JiraRequestCollector: the canned mapping + the merge -----------------------------------------------

    private static TaskTypeConfig ConfigWithViews(params (string Key, string Jql)[] views) =>
        new("JiraTickets", "jira", 60,
            views.ToDictionary(v => "view." + v.Key, v => v.Jql, StringComparer.Ordinal));

    [Fact]
    public async Task Collector_MapsEveryCannedField_AndCarriesTheViewsMarker()
    {
        var handler = new JiraCollectorFake.Handler();
        var collector = new JiraRequestCollector(new JiraOptions(),
            new JiraCollectorFake.FakeSecretStore(), handler);

        var result = await collector.CollectAsync(ConfigWithViews(("veracode-open", "project = MP")));

        Assert.Equal(2, result.Items.Count);

        var first = result.Items.Single(i => i.ExternalId == "jira:EVA-101");
        Assert.Equal("Veracode scan findings for the Q1 release", first.Subject);
        Assert.Equal("Alice Manager", first.SenderName);
        Assert.Equal("https://jira.bottomline.tech/browse/EVA-101", first.SourceUrl);
        Assert.Equal("jira", first.SourceKind);
        Assert.Equal(new DateTimeOffset(2026, 12, 24, 10, 30, 0, TimeSpan.Zero), first.Timestamp);
        // The Views marker is the FIRST body line (the 7b chip seam survives truncation).
        Assert.StartsWith("Views: veracode-open\n", first.Body, StringComparison.Ordinal);
        Assert.Contains("Status: In Progress", first.Body, StringComparison.Ordinal);
        Assert.Contains("Type: Task", first.Body, StringComparison.Ordinal);
        Assert.Contains("Project: MP", first.Body, StringComparison.Ordinal);
        // The ADF description was extracted (paragraph + bullet list).
        Assert.Contains("The Veracode scan flagged three high findings.", first.Body, StringComparison.Ordinal);
        Assert.Contains("Fix the SQL injection in the export module.", first.Body, StringComparison.Ordinal);

        var second = result.Items.Single(i => i.ExternalId == "jira:EVA-102");
        Assert.Equal("Roadmap: Q1 planning board refresh", second.Subject);
        Assert.Null(second.SenderName); // unassigned → no sender
        Assert.Contains("Status: To Do", second.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Collector_SameIssueInTwoViews_FilesOnce_CarryingBothViews()
    {
        // The canned answer is the SAME for every JQL — two configured views "match"
        // both issues → exactly ONE item per issue, carrying BOTH view keys.
        var handler = new JiraCollectorFake.Handler();
        var collector = new JiraRequestCollector(new JiraOptions(),
            new JiraCollectorFake.FakeSecretStore(), handler);

        var result = await collector.CollectAsync(ConfigWithViews(
            ("veracode-open", "project = MP AND labels = Veracode"),
            ("mp-unassigned", "project = MP AND assignee is EMPTY")));

        Assert.Equal(2, result.Items.Count); // NOT 4 — the merge is by issue key
        var first = result.Items.Single(i => i.ExternalId == "jira:EVA-101");
        var viewsLine = (first.Body ?? string.Empty).Split('\n')[0];
        Assert.Contains("veracode-open", viewsLine, StringComparison.Ordinal);
        Assert.Contains("mp-unassigned", viewsLine, StringComparison.Ordinal);
        // The search ran once per view (bounded pagination: short page → stop).
        Assert.Equal(2, handler.Calls.Count(c => c.Contains("rest/api/3/search", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Collector_NoViews_IsAnEmptyResult_WithoutACall()
    {
        var handler = new JiraCollectorFake.Handler();
        var collector = new JiraRequestCollector(new JiraOptions(),
            new JiraCollectorFake.FakeSecretStore(), handler);

        var result = await collector.CollectAsync(
            new TaskTypeConfig("JiraTickets", "jira", 60, new Dictionary<string, string>()));

        Assert.Empty(result.Items);
        Assert.Empty(handler.Calls); // the invalid config is logged + skipped, never polled
    }

    [Fact]
    public async Task Collector_InvalidViewsJson_IsAnEmptyResult_WithoutACall()
    {
        var handler = new JiraCollectorFake.Handler();
        var collector = new JiraRequestCollector(new JiraOptions(),
            new JiraCollectorFake.FakeSecretStore(), handler);

        var result = await collector.CollectAsync(new TaskTypeConfig("JiraTickets", "jira", 60,
            new Dictionary<string, string> { ["views"] = "{broken" }));

        Assert.Empty(result.Items);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task Collector_MissingCredentials_ThrowUnavailable()
    {
        var handler = new JiraCollectorFake.Handler();
        var collector = new JiraRequestCollector(new JiraOptions(), new EmptySecretStore(), handler);

        await Assert.ThrowsAsync<JiraCollectorUnavailableException>(
            () => collector.CollectAsync(ConfigWithViews(("v", "project = MP"))));
        Assert.Empty(handler.Calls); // fails BEFORE the network — the honest state
    }

    [Fact]
    public async Task Collector_MatchingVaultUrl_UsesLocalSiteAndContextPathInBrowserLink()
    {
        var handler = new JiraCollectorFake.Handler();
        var collector = new JiraRequestCollector(new JiraOptions { BaseUrl = "https://jira.internal.example/jira" },
            new JiraCollectorFake.FakeSecretStore(), handler);

        var result = await collector.CollectAsync(new TaskTypeConfig("JiraTickets", "jira", 60,
            new Dictionary<string, string>
            {
                ["view.v"] = "project = MP",
                ["baseUrl"] = "https://JIRA.internal.example:443/jira/",
            }));

        var item = Assert.Single(result.Items, i => i.ExternalId == "jira:EVA-101");
        Assert.Equal("https://jira.internal.example/jira/browse/EVA-101", item.SourceUrl);
    }

    [Fact]
    public async Task Collector_ViewCap_IsBounded()
    {
        // 21 views → capped at MaxViews (20): one search per view, never more.
        var handler = new JiraCollectorFake.Handler();
        var collector = new JiraRequestCollector(new JiraOptions(),
            new JiraCollectorFake.FakeSecretStore(), handler);

        var views = Enumerable.Range(0, 21)
            .Select(i => ($"view{i:D2}", "project = MP"))
            .ToArray();
        var result = await collector.CollectAsync(ConfigWithViews(views));

        Assert.Equal(JiraCollectorSettings.MaxViews,
            handler.Calls.Count(c => c.Contains("rest/api/3/search", StringComparison.Ordinal)));
        Assert.Equal(2, result.Items.Count); // the canned answer is the same for every view
    }

    // -- JiraCollectorSettings: the pagination bounds are documented constants ------------------------------

    [Fact]
    public async Task Collector_ServerSearch_UsesOffsetEvenWhenTheServerCapsPageSize()
    {
        var handler = new PagedSearchHandler(JiraAuthMode.Server,
            """{"issues":[{"key":"MP-1","fields":{"description":"Plain Data Center description"}}],"startAt":0,"maxResults":1,"total":2}""",
            """{"issues":[{"key":"MP-2"}],"startAt":1,"maxResults":1,"total":2}""");
        var collector = new JiraRequestCollector(new JiraOptions { AuthMode = JiraAuthMode.Server }, new PatOnlySecretStore(), handler);

        var results = await collector.CollectAsync(new TaskTypeConfig("AnotherJiraType", "jira", 60,
            new Dictionary<string, string> { ["authMode"] = "server", ["view.v"] = "project = MP" }));

        Assert.Equal(new[] { "jira:MP-1", "jira:MP-2" }, results.Items.Select(i => i.ExternalId));
        Assert.Contains("Plain Data Center description", results.Items[0].Body);
        Assert.Collection(handler.Queries,
            first => Assert.Contains("&startAt=0&", first),
            second => Assert.Contains("&startAt=1&", second));
    }

    [Fact]
    public async Task Collector_CloudSearch_FollowsShortAndEmptyPages_AndStopsAtIsLast()
    {
        var handler = new PagedSearchHandler(JiraAuthMode.Cloud,
            """{"issues":[{"key":"MP-1"}],"isLast":false,"nextPageToken":"page-2"}""",
            """{"issues":[],"isLast":false,"nextPageToken":"page-3"}""",
            """{"issues":[{"key":"MP-2"}],"isLast":true,"nextPageToken":"ignored"}""");
        var collector = new JiraRequestCollector(new JiraOptions(), new JiraCollectorFake.FakeSecretStore(), handler);

        var results = await collector.CollectAsync(ConfigWithViews(("v", "project = MP")));

        Assert.Equal(new[] { "jira:MP-1", "jira:MP-2" }, results.Items.Select(i => i.ExternalId));
        Assert.Equal(new[] { null, "page-2", "page-3" }, handler.Tokens);
    }

    [Fact]
    public async Task Collector_CloudSearch_IsBoundedEvenWhenPagesNeverYieldAnIssue()
    {
        var pages = Enumerable.Range(1, 20).Select(i =>
            $$"""{"issues":[],"isLast":false,"nextPageToken":"page-{{i}}"}""").ToArray();
        var handler = new PagedSearchHandler(JiraAuthMode.Cloud, pages);
        var collector = new JiraRequestCollector(new JiraOptions(), new JiraCollectorFake.FakeSecretStore(), handler);

        var results = await collector.CollectAsync(ConfigWithViews(("v", "project = MP")));

        Assert.Empty(results.Items);
        Assert.Equal(10, handler.Tokens.Count);
    }

    private sealed class PagedSearchHandler(JiraAuthMode mode, params string[] pages) : HttpMessageHandler
    {
        private int _offset;
        public List<string> Queries { get; } = [];
        public List<string?> Tokens { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (mode == JiraAuthMode.Server)
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("/rest/api/2/search", request.RequestUri!.AbsolutePath);
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                Queries.Add(request.RequestUri.Query);
            }
            else
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("/rest/api/3/search/jql", request.RequestUri!.AbsolutePath);
                Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
                Assert.False(body.ContainsKey("startAt"));
                Tokens.Add((string?)body["nextPageToken"]);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(pages[_offset++], Encoding.UTF8, "application/json"),
            };
        }
    }

    [Fact]
    public void PaginationBounds_AreTheDocumentedConstants()
    {
        Assert.Equal(50, JiraCollectorSettings.PageSize);
        Assert.Equal(500, JiraCollectorSettings.MaxIssuesPerView);
        Assert.Equal(20, JiraCollectorSettings.MaxViews);
    }

    private sealed class EmptySecretStore : ISecretStore
    {
        public string? TryRead(string name) => null;
    }

    private sealed class UnexpectedSecretStore : ISecretStore
    {
        public string? TryRead(string name) => throw new InvalidOperationException("Rejected configuration read a secret.");
    }

    private sealed class TempoOnlySecretStore : ISecretStore
    {
        public string? Token { get; set; }

        public string? TryRead(string name) => name == SecretNames.TempoApiToken
            ? Token
            : throw new InvalidOperationException("Tempo tried to read a Jira credential.");
    }

    private sealed class PatOnlySecretStore : ISecretStore
    {
        public string? TryRead(string name) =>
            name == SecretNames.JiraPat ? JiraCollectorFake.Pat : null;
    }
}
