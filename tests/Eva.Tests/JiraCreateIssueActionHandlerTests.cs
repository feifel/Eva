using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Jira;
using Eva.Backend.Services.Requests;

namespace Eva.Tests;

/// <summary>
/// Wave 7a (§14.1 row 7, §6.8) — the <c>jira.create_issue</c> handler: the payload
/// contract (title required, body/issuetype/labels/project optional), the config-bound
/// default project, the honest outcomes (not-configured / JIRA refused / transient
/// error — never a fake success) and the real create path through the fake seam.
/// </summary>
public sealed class JiraCreateIssueActionHandlerTests
{
    private static (JiraCreateIssueActionHandler Handler, JiraCollectorFake.Handler Transport) Build(
        JiraOptions? options = null, ISecretStore? secrets = null)
    {
        var transport = new JiraCollectorFake.Handler();
        var client = new JiraClient(options ?? new JiraOptions(),
            secrets ?? new JiraCollectorFake.FakeSecretStore(), transport);
        return (new JiraCreateIssueActionHandler(client, options ?? new JiraOptions()), transport);
    }

    private static ActionProposal Proposal(Dictionary<string, string> context, string id = "action-1") =>
        new(id, JiraCreateIssueActionHandler.HandlerId, "Create the issue", null, context);

    // -- the happy path --------------------------------------------------------------------------------

    [Theory]
    [InlineData(JiraAuthMode.Server, "POST /rest/api/2/issue")]
    [InlineData(JiraAuthMode.Cloud, "POST /rest/api/3/issue")]
    public async Task CreateIssue_HonourablePayload_CreatesTheIssue_WithEveryField(JiraAuthMode mode, string endpoint)
    {
        var (handler, transport) = Build(new JiraOptions { AuthMode = mode });

        var outcome = await handler.ExecuteAsync(Proposal(new()
        {
            ["title"] = "Export module: SQL injection in the report query",
            ["body"] = "First line.\n\nSecond line.",
            ["issuetype"] = "Bug",
            ["labels"] = "veracode, security, q1",
        }));

        Assert.True(outcome.Success);
        Assert.Contains(JiraCollectorFake.CreatedIssueKey, outcome.ResultText, StringComparison.Ordinal);
        Assert.Contains("project MP", outcome.ResultText, StringComparison.Ordinal); // the config default
        Assert.Equal(endpoint, Assert.Single(transport.Calls));

        var created = Assert.Single(transport.CreatedIssues);
        var fields = JsonNode.Parse(created)!["fields"]!.AsObject();
        Assert.Equal("MP", (string)fields["project"]!["key"]!);
        Assert.Equal("Export module: SQL injection in the report query", (string)fields["summary"]!);
        Assert.Equal("Bug", (string)fields["issuetype"]!["name"]!);
        // m1 (Wave-7a review): the body rides the description WITH the idempotency
        // marker (eva-action:<proposal id>) — a retry duplicate is findable.
        var marker = JiraTempoSubmitActionHandler.MarkerPrefix + "action-1";
        if (mode == JiraAuthMode.Server)
        {
            Assert.Equal("First line.\n\nSecond line.\n" + marker, (string)fields["description"]!);
        }
        else
        {
            var doc = fields["description"]!.AsObject();
            Assert.Equal("doc", (string?)doc["type"]);
            Assert.Equal(1, (int?)doc["version"]);
            Assert.Collection(doc["content"]!.AsArray(),
                p => CheckAdfParagraph(p!, "First line."),
                p => Assert.Equal("paragraph", (string?)p!["type"]), // blank line
                p => CheckAdfParagraph(p!, "Second line."),
                p => CheckAdfParagraph(p!, marker));
        }
        var labels = fields["labels"]!.AsArray();
        Assert.Equal(["veracode", "security", "q1"], labels.Select(l => l!.GetValue<string>()));
    }

    private static void CheckAdfParagraph(JsonNode paragraph, string expected)
    {
        Assert.Equal("paragraph", (string?)paragraph["type"]);
        var text = Assert.Single(paragraph["content"]!.AsArray());
        Assert.Equal("text", (string?)text!["type"]);
        Assert.Equal(expected, (string?)text["text"]);
    }

    [Fact]
    public async Task CreateIssue_Defaults_WhenThePayloadCarriesOnlyATitle()
    {
        var (handler, transport) = Build();

        var outcome = await handler.ExecuteAsync(Proposal(new() { ["title"] = "  Triage the intake  " }));

        Assert.True(outcome.Success);
        var fields = JsonNode.Parse(Assert.Single(transport.CreatedIssues))!["fields"]!.AsObject();
        Assert.Equal("Triage the intake", (string)fields["summary"]!); // trimmed
        Assert.Equal("Task", (string)fields["issuetype"]!["name"]!);    // the documented default
        // m1: even WITHOUT a body the description carries the idempotency marker.
        CheckAdfParagraph(Assert.Single(fields["description"]!["content"]!.AsArray())!,
            JiraTempoSubmitActionHandler.MarkerPrefix + "action-1");
        Assert.Null(fields["labels"]);
    }

    [Fact]
    public async Task CreateIssue_ProjectOverride_WinsOverTheConfigDefault()
    {
        var (handler, transport) = Build();

        await handler.ExecuteAsync(Proposal(new()
        {
            ["title"] = "Something",
            ["project"] = "PLATFORM",
        }));

        var fields = JsonNode.Parse(Assert.Single(transport.CreatedIssues))!["fields"]!.AsObject();
        Assert.Equal("PLATFORM", (string)fields["project"]!["key"]!);
    }

    [Fact]
    public async Task CreateIssue_LongTitle_IsCappedAt255_WithAnEllipsis()
    {
        var (handler, transport) = Build();

        await handler.ExecuteAsync(Proposal(new() { ["title"] = new string('x', 300) }));

        var fields = JsonNode.Parse(Assert.Single(transport.CreatedIssues))!["fields"]!.AsObject();
        var summary = (string)fields["summary"]!;
        Assert.Equal(255, summary.Length);
        Assert.EndsWith("…", summary, StringComparison.Ordinal);
    }

    // -- the validation gates ------------------------------------------------------------------------------

    [Fact]
    public async Task CreateIssue_MissingTitle_FailsValidation()
    {
        var (handler, transport) = Build();

        var outcome = await handler.ExecuteAsync(Proposal(new() { ["body"] = "no title" }));

        Assert.False(outcome.Success);
        Assert.Contains("title", outcome.Error, StringComparison.Ordinal);
        Assert.Empty(transport.CreatedIssues); // nothing was created
    }

    [Fact]
    public async Task CreateIssue_NoProjectAnywhere_FailsHonesty()
    {
        // No payload project AND no config default → the honest "needs a project" outcome.
        var (handler, transport) = Build(options: new JiraOptions { DefaultProject = null });

        var outcome = await handler.ExecuteAsync(Proposal(new() { ["title"] = "Orphan issue" }));

        Assert.False(outcome.Success);
        Assert.Contains("project", outcome.Error, StringComparison.Ordinal);
        Assert.Empty(transport.CreatedIssues);
    }

    // -- the availability discipline -------------------------------------------------------------------------

    [Fact]
    public async Task CreateIssue_NotConfigured_BooksTheHonestFailure()
    {
        var transport = new JiraCollectorFake.Handler();
        var client = new JiraClient(new JiraOptions(), new EmptySecretStore(), transport);
        var handler = new JiraCreateIssueActionHandler(client, new JiraOptions());

        var outcome = await handler.ExecuteAsync(Proposal(new() { ["title"] = "Whatever" }));

        Assert.False(outcome.Success); // never a fake success (§6.8)
        Assert.Contains("not configured", outcome.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(transport.CreatedIssues);
    }

    [Fact]
    public async Task CreateIssue_JiraRefused_BooksTheHonestFailure_WithTheStatus()
    {
        var transport = new RefusingHandler(HttpStatusCode.InternalServerError);
        var client = new JiraClient(new JiraOptions(), new JiraCollectorFake.FakeSecretStore(), transport);
        var handler = new JiraCreateIssueActionHandler(client, new JiraOptions());

        var outcome = await handler.ExecuteAsync(Proposal(new() { ["title"] = "Whatever" }));

        Assert.False(outcome.Success);
        Assert.Contains("500", outcome.Error, StringComparison.Ordinal);
    }

    private sealed class EmptySecretStore : ISecretStore
    {
        public string? TryRead(string name) => null;
    }

    private sealed class RefusingHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent("{\"errorMessages\":[\"boom\"]}",
                    Encoding.UTF8, "application/json"),
            });
    }
}
