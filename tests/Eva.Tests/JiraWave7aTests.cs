using System.Net;
using System.Text;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Jira;
using Eva.Backend.Services.Requests;

namespace Eva.Tests;

/// <summary>
/// Wave 7a (§14.1 row 7) — the JIRA client + the <c>jira</c> collector adapter:
/// auth modes (Cloud Basic / Server Bearer, secret-store resolved, never logged),
/// the search fallback (GET /search → POST /search/jql on 404/405/410), the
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
        public List<(string Method, string Path, string? Authorization)> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add((request.Method.Method, path,
                request.Headers.Authorization?.ToString()));

            foreach (var (pathContains, status, body) in routes)
            {
                if (path.Contains(pathContains, StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(status)
                    {
                        Content = new StringContent(body, Encoding.UTF8, "application/json"),
                    });
                }
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{\"error\":\"fake: unknown route\"}",
                    Encoding.UTF8, "application/json"),
            });
        }
    }

    private const string EmptySearchAnswer = """{"issues":[],"maxResults":50,"startAt":0,"total":0}""";

    [Fact]
    public async Task JiraClient_CloudMode_SendsBasicAuthFromTheSecretStore()
    {
        var handler = new CapturingHandler(("rest/api/3/search", HttpStatusCode.OK, EmptySearchAnswer));
        var client = new JiraClient(new JiraOptions(), new JiraCollectorFake.FakeSecretStore(), handler);

        await client.SearchAsync("project = MP", 0, 50);

        var call = Assert.Single(handler.Calls);
        Assert.Equal("GET", call.Method);
        var expected = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            JiraCollectorFake.Email + ":" + JiraCollectorFake.Pat));
        Assert.Equal("Basic " + expected, call.Authorization);
    }

    [Fact]
    public async Task JiraClient_ServerMode_SendsBearerPat()
    {
        var handler = new CapturingHandler(("rest/api/3/search", HttpStatusCode.OK, EmptySearchAnswer));
        var client = new JiraClient(
            new JiraOptions { AuthMode = JiraAuthMode.Server },
            new JiraCollectorFake.FakeSecretStore(), handler);

        await client.SearchAsync("project = MP", 0, 50);

        Assert.Equal("Bearer " + JiraCollectorFake.Pat,
            Assert.Single(handler.Calls).Authorization);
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

    // -- JiraClient: the search fallback (documented Wave-7a deviation) --------------------------------

    [Fact]
    public async Task JiraClient_Search_FallsBackToJqlPost_WhenGetSearchIsGone()
    {
        // The Data Center shape: GET /search answered 404 → POST /search/jql.
        var handler = new CapturingHandler(
            ("rest/api/3/search/jql", HttpStatusCode.OK, EmptySearchAnswer),
            ("rest/api/3/search", HttpStatusCode.NotFound, "{}"));
        var client = new JiraClient(new JiraOptions(), new JiraCollectorFake.FakeSecretStore(), handler);

        await client.SearchAsync("project = MP", 0, 50);

        Assert.Equal(2, handler.Calls.Count);
        Assert.Equal("GET", handler.Calls[0].Method);
        // AbsolutePath carries no query string — the GET-search shape is asserted on
        // the path alone; the fallback POST carries the JQL in its body.
        Assert.EndsWith("rest/api/3/search", handler.Calls[0].Path, StringComparison.Ordinal);
        Assert.Equal("POST", handler.Calls[1].Method);
        Assert.Contains("rest/api/3/search/jql", handler.Calls[1].Path);
    }

    [Fact]
    public async Task JiraClient_Search_KeepsTheGetAnswer_WhenItWorks()
    {
        var handler = new CapturingHandler(("rest/api/3/search", HttpStatusCode.OK, EmptySearchAnswer));
        var client = new JiraClient(new JiraOptions(), new JiraCollectorFake.FakeSecretStore(), handler);

        var answer = await client.SearchAsync("project = MP", 0, 50);

        Assert.Single(handler.Calls); // no fallback needed
        Assert.NotNull(answer["issues"]);
    }

    [Fact]
    public async Task JiraClient_Search_BadRequest400_DoesNotFallBackToTheJqlPost()
    {
        // m5 (Wave-7a review): ONLY 404/405/410 fall back to POST /search/jql — a 400
        // (bad JQL) is the caller's problem and must surface as-is, never retried
        // against the other endpoint shape.
        var handler = new CapturingHandler(("rest/api/3/search", HttpStatusCode.BadRequest, "{}"));
        var client = new JiraClient(new JiraOptions(), new JiraCollectorFake.FakeSecretStore(), handler);

        var ex = await Assert.ThrowsAsync<JiraApiException>(
            () => client.SearchAsync("project = MP", 0, 50));

        Assert.Equal(400, ex.StatusCode);
        Assert.Single(handler.Calls); // the GET only — NO POST fallback
    }

    [Fact]
    public async Task JiraClient_Search_Unauthorized401_DoesNotFallBackToTheJqlPost()
    {
        // m5: 401/403 are credential states (JiraCollectorUnavailableException) —
        // they must NOT trigger the endpoint-shape fallback either.
        var handler = new CapturingHandler(("rest/api/3/search", HttpStatusCode.Unauthorized, "{}"));
        var client = new JiraClient(new JiraOptions(), new JiraCollectorFake.FakeSecretStore(), handler);

        await Assert.ThrowsAsync<JiraCollectorUnavailableException>(
            () => client.SearchAsync("project = MP", 0, 50));

        Assert.Single(handler.Calls); // the GET only — NO POST fallback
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
    public void ResolveAuthMode_SettingsOverrideBeatsTheAppDefault()
    {
        Assert.Equal(JiraAuthMode.Server, JiraCollectorSettings.ResolveAuthMode(
            new Dictionary<string, string> { ["authMode"] = "server" }, JiraAuthMode.Cloud));
        Assert.Equal(JiraAuthMode.Cloud, JiraCollectorSettings.ResolveAuthMode(
            new Dictionary<string, string> { ["authMode"] = "CLOUD" }, JiraAuthMode.Cloud));
        Assert.Equal(JiraAuthMode.Server, JiraCollectorSettings.ResolveAuthMode(
            new Dictionary<string, string>(), JiraAuthMode.Server)); // absent → the app default
    }

    [Fact]
    public void TryResolveBaseUrl_SettingsOverride_OrAppDefault_HttpsOnly()
    {
        Assert.True(JiraCollectorSettings.TryResolveBaseUrl(new Dictionary<string, string>(),
            "https://jira.bottomline.tech", out var resolved, out _));
        Assert.Equal("https://jira.bottomline.tech", resolved);

        Assert.True(JiraCollectorSettings.TryResolveBaseUrl(
            new Dictionary<string, string> { ["baseUrl"] = "https://jira.example.com" },
            "https://jira.bottomline.tech", out resolved, out _));
        Assert.Equal("https://jira.example.com", resolved);

        Assert.False(JiraCollectorSettings.TryResolveBaseUrl(
            new Dictionary<string, string> { ["baseUrl"] = "not a url" },
            "https://jira.bottomline.tech", out _, out var error));
        Assert.NotNull(error);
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
    public async Task Collector_PerTaskTypeBaseUrlOverride_SteersTheBrowserLink()
    {
        var handler = new JiraCollectorFake.Handler();
        var collector = new JiraRequestCollector(new JiraOptions(),
            new JiraCollectorFake.FakeSecretStore(), handler);

        var result = await collector.CollectAsync(new TaskTypeConfig("JiraTickets", "jira", 60,
            new Dictionary<string, string>
            {
                ["view.v"] = "project = MP",
                ["baseUrl"] = "https://jira.internal.example",
            }));

        var item = Assert.Single(result.Items, i => i.ExternalId == "jira:EVA-101");
        Assert.Equal("https://jira.internal.example/browse/EVA-101", item.SourceUrl);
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

    private sealed class PatOnlySecretStore : ISecretStore
    {
        public string? TryRead(string name) =>
            name == SecretNames.JiraPat ? JiraCollectorFake.Pat : null;
    }
}