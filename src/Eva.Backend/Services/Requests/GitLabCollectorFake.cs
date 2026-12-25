using System.Net;
using System.Text;
using Eva.Backend.Abstractions;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// Config-gated FAKE for the GitLab collector (Wave-7a, §13 MockProvider discipline,
/// the graphFake/jiraFake precedent): deterministic canned project/MR/branch answers
/// served through a fake secret store + a fake <see cref="HttpMessageHandler"/>.
/// Nothing leaves the machine, no credentials needed, STABLE externalIds the harness
/// can assert on (<c>gitlab:mr:fake/proj:7</c>,
/// <c>gitlab:branch:fake/proj:feature/old-thing</c>). Wired ONLY when
/// <c>requests:collectors:gitlabFake:enabled=true</c>
/// (<see cref="RequestOptions.GitLabFakeEnabled"/>, Program.cs DI). DEFAULT OFF —
/// production always uses the real client + the credential store; real GitLab
/// traffic is verified on Windows (§14.1 row 7).
///
/// <para>The canned answers include ONE FRESH MR and ONE FRESH branch next to the
/// stale ones — the adapter's client-side staleness filter must drop them (the fake
/// proves the filter even against a server that ignores <c>created_before</c>).</para>
/// </summary>
public static class GitLabCollectorFake
{
    /// <summary>The fake PAT the fake secret store serves (never logged anywhere).</summary>
    public const string Pat = "fake-gitlab-pat";

    /// <summary>The canned project path the fake answers for (config projects list).</summary>
    public const string ProjectPath = "fake/proj";

    /// <summary>Stable externalIds of the canned stale items (harness assertions).</summary>
    public const string StaleMrExternalId = "gitlab:mr:fake/proj:7";
    public const string StaleBranchExternalId = "gitlab:branch:fake/proj:feature/old-thing";

    /// <summary>
    /// The fake secret store: serves only the GitLab PAT. Tests reuse it as-is; the
    /// real store is NEVER consulted on the fake seam.
    /// </summary>
    public sealed class FakeSecretStore : ISecretStore
    {
        public string? TryRead(string name) =>
            name == SecretNames.GitLabPat ? Pat : null;
    }

    /// <summary>
    /// The canned GitLab answers, routed by path (records every call for assertions;
    /// deterministic — no clock dependence beyond the adapter's own cutoff). NOT
    /// sealed: tests subclass it to reroute individual endpoints (failure-path
    /// coverage — e.g. a 401 everywhere, a 404 project).
    /// </summary>
    public class Handler : HttpMessageHandler
    {
        /// <summary>Every request "method path" the collector called (unescaped).</summary>
        public List<string> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery;
            Calls.Add(request.Method.Method + " " + Uri.UnescapeDataString(path));

            var (status, body) = Route(request, path);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }

        // NOT sealed per route: `Route` is virtual so tests can subclass and reroute
        // individual endpoints (the failure-path seam — same discipline as the JIRA
        // fakes). The C1 regression tests use exactly that seam.
        protected virtual (HttpStatusCode, string) Route(HttpRequestMessage request, string path)
        {
            // Project resolution (the config's "fake/proj", URL-encoded by the client).
            if (path.Contains("api/v4/projects/fake%2Fproj", StringComparison.OrdinalIgnoreCase))
                return (HttpStatusCode.OK,
                    """
                    {"id":42,"default_branch":"main","web_url":"https://gitlab.example.com/fake/proj"}
                    """);

            if (path.Contains("/merge_requests", StringComparison.OrdinalIgnoreCase))
            {
                // Source-MR lookup for a branch (the bounded per-branch query) — no
                // open MR for the stale branch, one for completeness on others.
                if (path.Contains("source_branch=feature%2Fold-thing", StringComparison.OrdinalIgnoreCase) ||
                    path.Contains("source_branch=", StringComparison.OrdinalIgnoreCase))
                    return (HttpStatusCode.OK, "[]");

                // The MR list: ONE stale (files) + ONE fresh (the client-side filter
                // must drop it — stable dates far outside any sensible ageDays).
                return (HttpStatusCode.OK,
                    """
                    [
                      {"iid":7,"title":"Refactor the export pipeline","state":"opened",
                       "created_at":"2026-11-01T09:00:00.000Z",
                       "author":{"name":"Bob Builder"},
                       "description":"The export module needs a rewrite before the Q2 release."},
                      {"iid":8,"title":"Fresh MR — must never file","state":"opened",
                       "created_at":"2099-12-24T09:00:00.000Z",
                       "author":{"name":"Carol Coder"},"description":null}
                    ]
                    """);
            }

            if (path.Contains("/repository/branches/", StringComparison.OrdinalIgnoreCase) &&
                path.Contains("/commits", StringComparison.OrdinalIgnoreCase))
            {
                // Review C1 (Wave-7a fixes): the adapter MUST NOT call the fictional
                // branch-scoped commits path — it is not a real GitLab endpoint on
                // every deployment. The fake 404s it PROVEN: a collector that still
                // queries it fails loudly here instead of passing against a fake that
                // serves a shape real GitLab never sends.
                return (HttpStatusCode.NotFound,
                    """
                    {"message":"404 Branch Not Found"}
                    """);
            }

            if (path.Contains("/branches", StringComparison.OrdinalIgnoreCase))
            {
                // The REAL branch-list shape (GitLab REST v4 embeds each branch's
                // commit object — review C1): main (default — never stale), old-thing
                // (stale embedded commit), recent (fresh — the staleness filter must
                // drop it). The adapter reads staleness from `commit`, NOT from a
                // per-branch commits query.
                return (HttpStatusCode.OK,
                    """
                    [
                      {"name":"main","commit":{"id":"aaa111","committed_date":"2026-12-24T10:00:00.000Z","author_name":"Bob Builder","committer_name":"Bob Builder"}},
                      {"name":"feature/old-thing","commit":{"id":"abc123","committed_date":"2026-11-15T14:00:00.000Z","author_name":"Bob Builder","committer_name":"Bob Builder"}},
                      {"name":"feature/recent","commit":{"id":"def456","committed_date":"2099-12-24T14:00:00.000Z","author_name":"Carol Coder","committer_name":"Carol Coder"}}
                    ]
                    """);
            }

            return (HttpStatusCode.NotFound,
                """
                {"message":"404 Not Found"}
                """);
        }
    }
}