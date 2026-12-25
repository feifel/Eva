using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Wiki;

namespace Eva.Tests;

/// <summary>
/// The Wave-6 WorkLogSubmission action handlers (§16 row 1092): jira.tempo.submit is
/// an HONEST STUB until the JIRA wave (§14.1 row 7 — real payload validation, then a
/// failed outcome naming the missing adapter, never a fake success); worklog.report
/// creates a REAL accepted wiki entry for target "wiki" (the end-to-end proof path)
/// and an honest stub for "easystep" until that adapter lands.
/// </summary>
public sealed class WorkLogSubmissionHandlerTests : IDisposable
{
    private readonly WorkLogSubmissionTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static ActionProposal Proposal(string handlerId, Dictionary<string, string> context,
        string id = "action-1") =>
        new(id, handlerId, "Wave 6 action", null, context);

    // -- jira.tempo.submit ---------------------------------------------------------------------

    [Fact]
    public async Task JiraTempoSubmit_HonourablePayload_BooksTheHonestWave7Failure()
    {
        var handler = new JiraTempoSubmitActionHandler();
        var outcome = await handler.ExecuteAsync(Proposal(handler.Id, new()
        {
            ["day"] = "2026-12-25",
            ["tickets"] = "EVA-4711",
            ["entries"] = "# Worklog submission — 2026-12-25\n| a | b |",
        }));

        Assert.False(outcome.Success); // never a fake Tempo submission
        Assert.Equal(JiraTempoSubmitActionHandler.NotAvailableError, outcome.Error);
        Assert.Null(outcome.ResultText);
    }

    [Fact]
    public async Task JiraTempoSubmit_MissingDayOrEntries_FailsValidation()
    {
        var handler = new JiraTempoSubmitActionHandler();

        var noDay = await handler.ExecuteAsync(Proposal(handler.Id, new()
        {
            ["entries"] = "| a | b |",
        }));
        Assert.False(noDay.Success);
        Assert.Contains("day", noDay.Error, StringComparison.Ordinal);

        var noEntries = await handler.ExecuteAsync(Proposal(handler.Id, new()
        {
            ["day"] = "2026-12-25",
        }));
        Assert.False(noEntries.Success);
        Assert.Contains("entries", noEntries.Error, StringComparison.Ordinal);
    }

    // -- worklog.report --------------------------------------------------------------------------

    [Fact]
    public async Task WorkLogReport_WikiTarget_CreatesARealAcceptedEntry()
    {
        var handler = new WorkLogReportActionHandler(_rig.Wiki);
        var outcome = await handler.ExecuteAsync(Proposal(handler.Id, new()
        {
            ["day"] = "2026-12-25",
            ["target"] = "wiki",
            ["title"] = "Worklog 2026-12-25",
            ["entries"] = "# Worklog submission — 2026-12-25\n\n| Started | Ended |\n",
        }));

        Assert.True(outcome.Success);
        Assert.False(string.IsNullOrWhiteSpace(outcome.ResultText));

        var entries = await _rig.Wiki.ListAsync(null, null, null, CancellationToken.None);
        var entry = Assert.Single(entries);
        Assert.Equal("Worklog 2026-12-25", entry.Title);
        Assert.Contains("worklog", entry.Tags);
        Assert.Equal(WikiSource.Manual, entry.Source);
        Assert.Equal("worklog submission 2026-12-25 (action-1)", entry.SourceContext); // provenance (§6.7) + the §6.10 idempotency key (m3)
        Assert.Contains("Worklog submission", entry.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkLogReport_Rerun_SameActionId_ReturnsTheSameEntry_NoDuplicate()
    {
        // m3 (Wave-6 review): a host kill between CreateAsync and the outcome apply
        // must not double-create the report on retry. The action id IS the §6.10
        // idempotency key — the handler stamps it into the provenance and RETURNS an
        // existing entry carrying exactly that source_context instead of filing a
        // second one.
        var handler = new WorkLogReportActionHandler(_rig.Wiki);
        var context = new Dictionary<string, string>
        {
            ["day"] = "2026-12-25",
            ["target"] = "wiki",
            ["title"] = "Worklog 2026-12-25",
            ["entries"] = "# Worklog submission — 2026-12-25\n\n| Started | Ended |\n",
        };

        var first = await handler.ExecuteAsync(Proposal(handler.Id, context, "req-1/action-1"));
        var second = await handler.ExecuteAsync(Proposal(handler.Id, context, "req-1/action-1"));

        Assert.True(first.Success);
        Assert.True(second.Success);
        // Same entry id in both outcomes — the second call returned the existing one.
        Assert.Equal(first.ResultText, second.ResultText);

        var entries = await _rig.Wiki.ListAsync(null, null, null, CancellationToken.None);
        Assert.Single(entries); // NO duplicate despite two invocations with the same action id
        Assert.Equal("worklog submission 2026-12-25 (req-1/action-1)", entries[0].SourceContext);
    }

    [Fact]
    public async Task WorkLogReport_DifferentActionId_CreatesASecondEntry()
    {
        // The idempotency key is the ACTION id — a genuinely different action must
        // still file its own report (the guard must not collapse distinct work).
        var handler = new WorkLogReportActionHandler(_rig.Wiki);
        var context = new Dictionary<string, string>
        {
            ["day"] = "2026-12-25",
            ["target"] = "wiki",
            ["title"] = "Worklog 2026-12-25",
            ["entries"] = "# Worklog submission — 2026-12-25\n\n| Started | Ended |\n",
        };

        await handler.ExecuteAsync(Proposal(handler.Id, context, "req-1/action-1"));
        await handler.ExecuteAsync(Proposal(handler.Id, context, "req-1/action-2"));

        var entries = await _rig.Wiki.ListAsync(null, null, null, CancellationToken.None);
        Assert.Equal(2, entries.Count);
        Assert.Contains(entries, e => e.SourceContext == "worklog submission 2026-12-25 (req-1/action-1)");
        Assert.Contains(entries, e => e.SourceContext == "worklog submission 2026-12-25 (req-1/action-2)");
    }

    [Fact]
    public async Task WorkLogReport_EasyStepTarget_BooksTheHonestStubFailure()
    {
        var handler = new WorkLogReportActionHandler(_rig.Wiki);
        var outcome = await handler.ExecuteAsync(Proposal(handler.Id, new()
        {
            ["day"] = "2026-12-25",
            ["target"] = "easystep",
            ["entries"] = "| a | b |",
        }));

        Assert.False(outcome.Success); // never a fake EasyStep submission
        Assert.Equal(WorkLogReportActionHandler.EasyStepNotAvailableError, outcome.Error);
        Assert.Empty(await _rig.Wiki.ListAsync(null, null, null, CancellationToken.None));
    }

    [Fact]
    public async Task WorkLogReport_UnknownTarget_FailsValidation()
    {
        var handler = new WorkLogReportActionHandler(_rig.Wiki);
        var outcome = await handler.ExecuteAsync(Proposal(handler.Id, new()
        {
            ["day"] = "2026-12-25",
            ["target"] = "jira",
            ["entries"] = "| a | b |",
        }));

        Assert.False(outcome.Success);
        Assert.Contains("jira", outcome.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkLogReport_MissingDayOrTargetOrEntries_FailsValidation()
    {
        var handler = new WorkLogReportActionHandler(_rig.Wiki);

        var noDay = await handler.ExecuteAsync(Proposal(handler.Id, new()
        {
            ["target"] = "wiki",
            ["entries"] = "| a |",
        }));
        Assert.False(noDay.Success);
        Assert.Contains("day", noDay.Error, StringComparison.Ordinal);

        var noTarget = await handler.ExecuteAsync(Proposal(handler.Id, new()
        {
            ["day"] = "2026-12-25",
            ["entries"] = "| a |",
        }));
        Assert.False(noTarget.Success);
        Assert.Contains("target", noTarget.Error, StringComparison.Ordinal);

        var noEntries = await handler.ExecuteAsync(Proposal(handler.Id, new()
        {
            ["day"] = "2026-12-25",
            ["target"] = "wiki",
        }));
        Assert.False(noEntries.Success);
        Assert.Contains("entries", noEntries.Error, StringComparison.Ordinal);
    }
}

/// <summary>
/// The E2E-gated collect seam (POST /api/requests/worklog-submission/collect):
/// DEFAULT OFF → 404, the seam is not production surface (§9/§13 discipline). The
/// ENABLED path is proven end-to-end by the qa harness (worklog-submission-e2e),
/// which drives the real app with requests:e2e:enabled=true.
/// </summary>
[Collection("eva-api")]
public sealed class WorkLogSubmissionEndpointTests
{
    private readonly HttpClient _client;

    public WorkLogSubmissionEndpointTests(EvaApiFactory factory)
    {
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task CollectEndpoint_GateOff_Return404()
    {
        var response = await _client.PostAsJsonAsync(
            "/api/requests/worklog-submission/collect", new { force = true });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Contains("requests:e2e:enabled",
            doc.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
    }
}
