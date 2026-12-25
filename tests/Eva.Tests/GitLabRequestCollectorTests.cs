using System.Net;
using System.Text;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Requests;

namespace Eva.Tests;

/// <summary>
/// Wave 7a (§14.1 row 7) — the <c>gitlab</c> collector adapter: the staleness watch
/// (old unmerged MRs + old branches per configured project), the client-side age
/// filter (a server that ignores <c>created_before</c> must not file fresh items),
/// the default-branch exclusion, the stable externalIds
/// (<c>gitlab:mr:&lt;project&gt;:&lt;iid&gt;</c> / <c>gitlab:branch:&lt;project&gt;:&lt;name&gt;</c>),
/// the per-project failure isolation and the unavailable discipline. All through the
/// canned fake seam — no network, no credentials (§13 MockProvider discipline).
/// </summary>
public sealed class GitLabRequestCollectorTests
{
    private static TaskTypeConfig Config(
        string projects = GitLabCollectorFake.ProjectPath, string? ageDays = null)
    {
        var settings = new Dictionary<string, string> { ["projects"] = projects };
        if (ageDays is not null)
            settings["ageDays"] = ageDays;
        return new TaskTypeConfig("GitLab", "gitlab", 120, settings);
    }

    private static GitLabRequestCollector NewCollector(
        HttpMessageHandler handler, ISecretStore? secrets = null) =>
        new(secrets ?? new GitLabCollectorFake.FakeSecretStore(), handler);

    // -- the canned mapping: stale MR + stale branch, fresh filtered -------------------------------------

    [Fact]
    public async Task Collector_FilesTheStaleMr_AndTheStaleBranch_FreshOnesNeverFile()
    {
        var handler = new GitLabCollectorFake.Handler();
        var collector = NewCollector(handler);

        var result = await collector.CollectAsync(Config());

        Assert.Equal(2, result.Items.Count); // the fresh MR (iid 8) + fresh branch are filtered

        var mr = result.Items.Single(i => i.ExternalId == GitLabCollectorFake.StaleMrExternalId);
        Assert.Equal("Refactor the export pipeline", mr.Subject);
        Assert.Equal("Bob Builder", mr.SenderName);
        Assert.Equal("https://gitlab.example.com/fake/proj/-/merge_requests/7", mr.SourceUrl);
        Assert.Equal("gitlab", mr.SourceKind);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 9, 0, 0, TimeSpan.Zero), mr.Timestamp);
        Assert.StartsWith("Views: old-mrs\n", mr.Body, StringComparison.Ordinal); // the 7b chip seam
        Assert.Contains("State: opened", mr.Body, StringComparison.Ordinal);
        Assert.Contains("The export module needs a rewrite", mr.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Fresh MR", string.Concat(result.Items.Select(i => i.Subject)));

        var branch = result.Items.Single(i => i.ExternalId == GitLabCollectorFake.StaleBranchExternalId);
        Assert.Equal("Stale branch feature/old-thing", branch.Subject);
        Assert.Equal("Bob Builder", branch.SenderName);
        Assert.Equal("https://gitlab.example.com/fake/proj/-/tree/feature/old-thing", branch.SourceUrl);
        Assert.StartsWith("Views: old-branches\n", branch.Body, StringComparison.Ordinal);
        Assert.Contains("Last commit: 2026-11-15", branch.Body, StringComparison.Ordinal);
        // The bounded per-branch source-MR query ran and found no open MR — no MR note.
        Assert.DoesNotContain("open MR !", branch.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Collector_NeverFilesTheDefaultBranch()
    {
        var handler = new GitLabCollectorFake.Handler();
        var collector = NewCollector(handler);

        var result = await collector.CollectAsync(Config());

        Assert.DoesNotContain(result.Items, i => i.Subject.Contains("main", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Collector_ProjectResolutionRunsFirst_ThenMrAndBranchQueries()
    {
        var handler = new GitLabCollectorFake.Handler();
        var collector = NewCollector(handler);

        await collector.CollectAsync(Config());

        // NOTE: the fake records UNESCAPED paths (Uri.UnescapeDataString) — the wire
        // path is the URL-encoded project id (the client escapes it).
        Assert.Contains(handler.Calls, c => c.Contains("api/v4/projects/fake/proj", StringComparison.Ordinal));
        Assert.Contains(handler.Calls, c => c.Contains("/merge_requests", StringComparison.Ordinal));
        Assert.Contains(handler.Calls, c => c.Contains("/branches", StringComparison.Ordinal));
        // Review C1 (Wave-7a fixes): the per-branch /repository/branches/{name}/commits
        // query is GONE — the last commit rides the BRANCH-LIST answer's embedded
        // `commit` object. The adapter must NEVER query the fictional path (it is not
        // a real GitLab endpoint on every deployment and halving the calls is the
        // cheaper shape too).
        Assert.DoesNotContain(handler.Calls, c => c.Contains("/repository/branches/", StringComparison.Ordinal));
        Assert.DoesNotContain(handler.Calls, c => c.Contains("/commits", StringComparison.Ordinal));
    }

    // -- review C1 regression pins ------------------------------------------------------------------------

    [Fact]
    public async Task Collector_BranchListFailure_StillFilesTheMrItems()
    {
        // C1 (the defect class): a branch-phase failure must NEVER drop the project's
        // already-collected MRs — the branch view runs in its OWN try/catch and
        // degrades to "nothing this poll" (logged, retried next poll).
        var handler = new BranchListFailingFake();
        var collector = NewCollector(handler);

        var result = await collector.CollectAsync(Config());

        var mr = Assert.Single(result.Items, i => i.ExternalId == GitLabCollectorFake.StaleMrExternalId);
        Assert.Equal("Refactor the export pipeline", mr.Subject);
        Assert.DoesNotContain(result.Items, i => i.ExternalId.StartsWith("gitlab:branch:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Collector_RealShapeBranchList_ServesEmbeddedCommits_TheFictionalPathIs404()
    {
        // C1 (the proof): the fake serves the REAL branch-list shape (embedded commit
        // objects) and 404s the fictional branch-scoped commits path — a collector
        // that still queried it would fail loudly instead of passing against a fake
        // that served a shape real GitLab never sends.
        var handler = new GitLabCollectorFake.Handler();
        var collector = NewCollector(handler);

        var result = await collector.CollectAsync(Config());

        // The stale branch files FROM the embedded commit (the list answer alone).
        var branch = Assert.Single(result.Items, i => i.ExternalId == GitLabCollectorFake.StaleBranchExternalId);
        Assert.Contains("Last commit: 2026-11-15", branch.Body, StringComparison.Ordinal);

        // The adapter never called the fictional path …
        Assert.DoesNotContain(handler.Calls, c => c.Contains("/repository/branches/", StringComparison.Ordinal));

        // … and the fake PROVES the path is not a real shape: it 404s it (the
        // protected seam is probed through a subclass).
        var probe = new RouteProbe();
        var fictional = new HttpRequestMessage(HttpMethod.Get,
            "https://gitlab.test/api/v4/projects/42/repository/branches/feature%2Fold-thing/commits?per_page=1");
        var (status, _) = probe.RouteFor(fictional, fictional.RequestUri!.PathAndQuery);
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    /// <summary>Exposes the fake's protected routing seam for direct assertions.</summary>
    private sealed class RouteProbe : GitLabCollectorFake.Handler
    {
        public (HttpStatusCode, string) RouteFor(HttpRequestMessage request, string path) =>
            Route(request, path);
    }

    /// <summary>C1 seam subclass: the branch LIST answers 500 (the MR queries stay
    /// healthy) — the branch view fails, the MRs must still file.</summary>
    private sealed class BranchListFailingFake : GitLabCollectorFake.Handler
    {
        protected override (HttpStatusCode, string) Route(HttpRequestMessage request, string path)
        {
            if (path.Contains("/branches", StringComparison.OrdinalIgnoreCase) &&
                !path.Contains("/repository/branches/", StringComparison.OrdinalIgnoreCase))
                return (HttpStatusCode.InternalServerError, """{"message":"branch list boom"}""");
            return base.Route(request, path);
        }
    }

    // -- the age threshold --------------------------------------------------------------------------------

    [Theory]
    [InlineData(null, 30)]          // absent → the documented default
    [InlineData("", 30)]
    [InlineData("abc", 30)]         // invalid → the honest default
    [InlineData("0", 30)]           // non-positive → the honest default
    [InlineData("-5", 30)]
    [InlineData("7", 7)]
    [InlineData(" 45 ", 45)]        // trimmed
    public void ResolveAgeDays_HonoursTheConfig_OrTheDefault(string? raw, int expected)
    {
        var settings = new Dictionary<string, string>();
        if (raw is not null)
            settings["ageDays"] = raw;
        Assert.Equal(expected, GitLabCollectorSettings.ResolveAgeDays(settings));
    }

    [Fact]
    public async Task Collector_HugeAgeDays_PutsTheCutoffInThePast_FilingNothing()
    {
        // ageDays 36500 → the cutoff lands in ~1899: EVERY canned item (2026/2099)
        // is younger than the cutoff → nothing files. The filter is genuinely
        // date-driven, not a canned list.
        var handler = new GitLabCollectorFake.Handler();
        var collector = NewCollector(handler);

        var result = await collector.CollectAsync(Config(ageDays: "36500"));

        Assert.Empty(result.Items);
    }

    // -- config gates + isolation ---------------------------------------------------------------------------

    [Fact]
    public async Task Collector_NoProjects_IsAnEmptyResult_WithoutACall()
    {
        var handler = new GitLabCollectorFake.Handler();
        var collector = NewCollector(handler);

        var result = await collector.CollectAsync(
            new TaskTypeConfig("GitLab", "gitlab", 120, new Dictionary<string, string>()));

        Assert.Empty(result.Items);
        Assert.Empty(handler.Calls); // the invalid config is logged + skipped, never polled
    }

    [Fact]
    public async Task Collector_MissingPat_ThrowsUnavailable_WithoutACall()
    {
        var handler = new GitLabCollectorFake.Handler();
        var collector = NewCollector(handler, new EmptySecretStore());

        await Assert.ThrowsAsync<GitLabCollectorUnavailableException>(
            () => collector.CollectAsync(Config()));
        Assert.Empty(handler.Calls); // fails BEFORE the network — the honest state
    }

    [Fact]
    public async Task Collector_RefusedCredentials_ThrowUnavailable()
    {
        var collector = NewCollector(new RefusingHandler());

        var ex = await Assert.ThrowsAsync<GitLabCollectorUnavailableException>(
            () => collector.CollectAsync(Config()));
        Assert.Contains("403", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Collector_UnknownProject_IsSkipped_ThePassKeepsRunning()
    {
        // Per-project isolation: the 404 on the project resolution is logged + skipped;
        // no exception escapes (a broken project never sinks the poll, §6.10).
        var collector = NewCollector(new Project404Handler());

        var result = await collector.CollectAsync(Config());

        Assert.Empty(result.Items);
    }

    [Fact]
    public void ParseProjects_SplitsAndTrims_TheCommaList()
    {
        Assert.Equal(
            ["group/one", "group/two"],
            GitLabCollectorSettings.ParseProjects(new Dictionary<string, string>
                { ["projects"] = " group/one , group/two " }));
        Assert.Empty(GitLabCollectorSettings.ParseProjects(new Dictionary<string, string>()));
        Assert.Empty(GitLabCollectorSettings.ParseProjects(
            new Dictionary<string, string> { ["projects"] = " , " }));
    }

    // -- failure-path handlers ---------------------------------------------------------------------------

    private sealed class EmptySecretStore : ISecretStore
    {
        public string? TryRead(string name) => null;
    }

    private sealed class RefusingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("{\"message\":\"403 Forbidden\"}", Encoding.UTF8, "application/json"),
            });
    }

    private sealed class Project404Handler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{\"message\":\"404 Project Not Found\"}",
                    Encoding.UTF8, "application/json"),
            });
        }
    }
}