using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Jira;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// Config-gated FAKE for the JIRA collector + the <c>jira.create_issue</c> handler +
/// the Tempo submission (Wave-7a, §13 MockProvider discipline + the graphFake
/// precedent): deterministic canned JIRA answers served through a fake secret store +
/// a fake <see cref="HttpMessageHandler"/>. Nothing leaves the machine, no credentials
/// needed, stable issue keys the harness can assert on. Wired ONLY when
/// <c>requests:collectors:jiraFake:enabled=true</c>
/// (<see cref="RequestOptions.JiraFakeEnabled"/>, Program.cs DI swaps the real client
/// for these). DEFAULT OFF — production always uses the real
/// <see cref="JiraClient"/>/<see cref="TempoClient"/> + the credential store. Real
/// JIRA/Tempo traffic is verified on Windows (§14.1 row 7); this seam exists for xUnit
/// + the EvaApiFactory host + the QA harness.
/// </summary>
public static class JiraCollectorFake
{
    /// <summary>The fake PAT the fake secret store serves (never logged anywhere).</summary>
    public const string Pat = "fake-jira-pat";

    /// <summary>The fake Cloud account e-mail.</summary>
    public const string Email = "fake@example.com";

    /// <summary>Stable issue keys of the canned search results (harness assertions).</summary>
    public const string FirstIssueKey = "EVA-101";
    public const string SecondIssueKey = "EVA-102";

    /// <summary>The deterministic key a canned Jira issue create returns.</summary>
    public const string CreatedIssueKey = "EVAFAKE-1";

    /// <summary>The deterministic numeric issue id (Tempo's issueId input).</summary>
    public const long CreatedIssueId = 10001;

    /// <summary>
    /// The fake secret store: serves synthetic Jira and dedicated Tempo credentials.
    /// The real store is never consulted on the fake seam.
    /// </summary>
    public sealed class FakeSecretStore : ISecretStore
    {
        public string? TryRead(string name) => name switch
        {
            SecretNames.JiraPat => Pat,
            SecretNames.JiraEmail => Email,
            SecretNames.TempoApiToken => "fake-tempo-token",
            _ => null,
        };
    }

    /// <summary>
    /// The canned JIRA answers, routed by path (records every call for assertions;
    /// deterministic — no clock dependence). The search answer is the SAME for every
    /// JQL (a fixed two-issue page) — the multi-view merge is proven by configuring two
    /// views in xUnit (both views "match" the same canned issues → one item per issue
    /// carrying both views). NOT sealed: tests subclass it to reroute individual
    /// endpoints (failure-path coverage — e.g. a 401 everywhere, a 500 on issue
    /// create).
    /// </summary>
    public class Handler : HttpMessageHandler
    {
        /// <summary>Every request "method path" the collector called (unescaped).</summary>
        public List<string> Calls { get; } = [];

        /// <summary>The bodies of the canned issue-create calls (JSON text).</summary>
        public List<string> CreatedIssues { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add(request.Method.Method + " " + Uri.UnescapeDataString(path));

            var (status, body) = Route(request, path);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }

        // m3 (Wave-7a review): the advertised subclass seam, now USED — `Route` is
        // virtual so failure-path tests can reroute individual endpoints (a 500 on
        // issue lookup, a 500 on create, …).
        protected virtual (HttpStatusCode, string) Route(HttpRequestMessage request, string path)
        {
            if (request.Method == HttpMethod.Post && path.EndsWith("/rest/api/3/search/jql", StringComparison.Ordinal))
                return (HttpStatusCode.OK, "{\"issues\":" + SearchIssuesJson + ",\"isLast\":true}");

            if (request.Method == HttpMethod.Get && path.EndsWith("/rest/api/2/search", StringComparison.Ordinal))
            {
                var issues = JsonNode.Parse(SearchIssuesJson)!.AsArray();
                var fields = issues[0]!["fields"]!.AsObject();
                fields["description"] = "The Veracode scan flagged three high findings.\n" +
                    "Fix the SQL injection in the export module.";
                return (HttpStatusCode.OK, "{\"issues\":" + issues.ToJsonString() + ",\"maxResults\":50,\"startAt\":0,\"total\":2}");
            }

            if (request.Method == HttpMethod.Post &&
                (path.EndsWith("/rest/api/3/issue", StringComparison.Ordinal) ||
                 path.EndsWith("/rest/api/2/issue", StringComparison.Ordinal)))
            {
                // Issue create (jira.create_issue) — deterministic key + id; the body
                // is recorded for assertions.
                CreatedIssues.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                var id = CreatedIssueId.ToString(CultureInfo.InvariantCulture);
                var created = new JsonObject
                {
                    ["id"] = id,
                    ["key"] = CreatedIssueKey,
                    ["self"] = request.RequestUri!.GetLeftPart(UriPartial.Path) + "/" + id,
                };
                return (HttpStatusCode.Created, created.ToJsonString());
            }

            if (request.Method == HttpMethod.Get &&
                (path.Contains("/rest/api/3/issue/", StringComparison.Ordinal) ||
                 path.Contains("/rest/api/2/issue/", StringComparison.Ordinal)))
            {
                // Issue lookup (Tempo's issueId resolution) — a deterministic numeric id.
                var lookup = new JsonObject
                {
                    ["id"] = CreatedIssueId.ToString(CultureInfo.InvariantCulture),
                    ["key"] = FirstIssueKey,
                };
                return (HttpStatusCode.OK, lookup.ToJsonString());
            }

            if (path.EndsWith("/rest/api/2/myself", StringComparison.Ordinal))
                return (HttpStatusCode.OK, """{"name":"fake-user","key":"fake-user-key"}""");

            if (path.EndsWith("/rest/api/3/myself", StringComparison.Ordinal))
                return (HttpStatusCode.OK,
                    """
                    {"accountId":"fake-jira-account","displayName":"Fake User"}
                    """);

            return (HttpStatusCode.NotFound,
                """
                {"errorMessages":["fake: unknown route"],"errors":{}}
                """);
        }

        /// <summary>
        /// The canned search page: EVA-101 (full ADF description — the extraction path)
        /// + EVA-102 (unassigned, no description). Stable keys/fields for assertions.
        /// </summary>
        private const string SearchIssuesJson = """
        [
          {"key":"EVA-101","id":"10101","self":"https://localhost/rest/api/3/issue/10101",
           "fields":{
             "summary":"Veracode scan findings for the Q1 release",
             "status":{"name":"In Progress"},
             "assignee":{"displayName":"Alice Manager","accountId":"acc-alice"},
             "issuetype":{"name":"Task"},
             "project":{"key":"MP"},
             "updated":"2026-12-24T10:30:00.000+0000",
             "created":"2026-12-20T09:00:00.000+0000",
             "description":{"type":"doc","version":1,"content":[
               {"type":"paragraph","content":[{"type":"text","text":"The Veracode scan flagged three high findings."}]},
               {"type":"bulletList","content":[
                 {"type":"listItem","content":[{"type":"paragraph","content":[{"type":"text","text":"Fix the SQL injection in the export module."}]}]}
               ]}
             ]}}},
          {"key":"EVA-102","id":"10102","self":"https://localhost/rest/api/3/issue/10102",
           "fields":{
             "summary":"Roadmap: Q1 planning board refresh",
             "status":{"name":"To Do"},
             "assignee":null,
             "issuetype":{"name":"Epic"},
             "project":{"key":"MP"},
             "updated":"2026-12-23T16:00:00.000+0000",
             "created":"2026-12-22T08:00:00.000+0000",
             "description":null}
         }]
        """;
    }
}

/// <summary>
/// The config-gated FAKE Tempo client seam (Wave-7a, same flag as
/// <see cref="JiraCollectorFake"/> — <c>requests:collectors:jiraFake:enabled</c>):
/// deterministic worklog answers + a record of every created worklog (the harness
/// asserts the per-ticket grouping end-to-end). The idempotency lookup returns a
/// canned (initially EMPTY) result set — tests seed "already submitted" markers to
/// prove the no-double-submit path.
/// </summary>
public static class TempoClientFake
{
    /// <summary>
    /// The canned Tempo answers. NOT sealed: tests subclass it to reroute endpoints
    /// (failure-path coverage — e.g. a 500 on create; the m3 seam of the Wave-7a
    /// review fixes uses exactly that — the default answers never produce them).
    /// </summary>
    public class Handler : HttpMessageHandler
    {
        /// <summary>Every created worklog body (JSON text) — assertions.</summary>
        public List<string> CreatedWorklogs { get; } = [];

        /// <summary>Every request "method path" seen (assertions).</summary>
        public List<string> Calls { get; } = [];

        /// <summary>Descriptions the canned search answer carries (idempotency input).</summary>
        public List<string> ExistingWorklogDescriptions { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery;
            Calls.Add(request.Method.Method + " " + Uri.UnescapeDataString(path));

            var (status, body) = Route(request, path);
            return Respond(status, body);
        }

        /// <summary>The canned routing — virtual so failure-path tests can subclass
        /// and reroute individual endpoints (the advertised seam, now USED).</summary>
        protected virtual (HttpStatusCode, string) Route(HttpRequestMessage request, string path)
        {
            if (request.Method == HttpMethod.Post &&
                path.Contains("4/worklogs", StringComparison.Ordinal))
            {
                CreatedWorklogs.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                var created = new JsonObject
                {
                    ["id"] = CreatedWorklogs.Count,
                    ["timeSpentSeconds"] = 0,
                };
                return (HttpStatusCode.OK, created.ToJsonString());
            }

            if (request.Method == HttpMethod.Get && path.Contains("4/worklogs", StringComparison.Ordinal))
            {
                var results = new JsonArray();
                foreach (var description in ExistingWorklogDescriptions)
                {
                    results.Add(new JsonObject { ["id"] = 1, ["description"] = description });
                }
                var answer = new JsonObject
                {
                    ["metadata"] = new JsonObject { ["length"] = results.Count },
                    ["results"] = results,
                };
                return (HttpStatusCode.OK, answer.ToJsonString());
            }

            return (HttpStatusCode.NotFound, """{"error":"fake: unknown route"}""");
        }

        private static Task<HttpResponseMessage> Respond(HttpStatusCode status, string body) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
    }
}
