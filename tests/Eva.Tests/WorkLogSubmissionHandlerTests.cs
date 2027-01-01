using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Jira;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Wiki;

namespace Eva.Tests;

/// <summary>
/// The Wave-6 WorkLogSubmission action handlers (§16 row 1092): jira.tempo.submit is a
/// REAL Tempo submission since Wave 7a (§14.1 row 7 — per-ticket worklogs with summed
/// durations, idempotent via the action-id marker, honest outcomes in every branch;
/// the fake seams drive it without credentials); worklog.report creates a REAL accepted
/// wiki entry for target "wiki" (the end-to-end proof path) and an honest stub for
/// "easystep" until that adapter lands.
/// </summary>
public sealed class WorkLogSubmissionHandlerTests : IDisposable
{
    private readonly WorkLogSubmissionTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static ActionProposal Proposal(string handlerId, Dictionary<string, string> context,
        string id = "action-1") =>
        new(id, handlerId, "Wave 6 action", null, context);

    // -- jira.tempo.submit (REAL since Wave 7a) ----------------------------------------------------

    /// <summary>The two-ticket groups payload the producer carries (the authoritative
    /// submission input): EVA-101 = 5400 s over two entries, EVA-102 = 900 s.</summary>
    private const string GroupsJson = """
    [{"ticket":"EVA-101","entries":[
        {"startedAt":"2026-12-25T09:00:00Z","endedAt":"2026-12-25T10:00:00Z","seconds":3600},
        {"startedAt":"2026-12-25T11:00:00Z","endedAt":"2026-12-25T11:30:00Z","seconds":1800}]},
     {"ticket":"EVA-102","entries":[
        {"startedAt":"2026-12-25T13:00:00Z","endedAt":"2026-12-25T13:15:00Z","seconds":900}]}]
    """;

    private static (JiraTempoSubmitActionHandler Handler, TempoClientFake.Handler Tempo,
        JiraCollectorFake.Handler Jira) BuildHandler()
    {
        var jiraTransport = new JiraCollectorFake.Handler();
        var tempoTransport = new TempoClientFake.Handler();
        var secrets = new JiraCollectorFake.FakeSecretStore();
        var jira = new JiraClient(new JiraOptions(), secrets, jiraTransport);
        var tempo = new TempoClient(new TempoOptions(), secrets, tempoTransport);
        return (new JiraTempoSubmitActionHandler(jira, tempo), tempoTransport, jiraTransport);
    }

    [Fact]
    public async Task JiraTempoSubmit_HonourablePayload_SubmitsOneWorklogPerTicket()
    {
        var (handler, tempo, _) = BuildHandler();
        var outcome = await handler.ExecuteAsync(Proposal(handler.Id, new()
        {
            ["day"] = "2026-12-25",
            ["tickets"] = "EVA-101, EVA-102",
            ["unticketed"] = "2",
            ["groups"] = GroupsJson,
            ["entries"] = "# Worklog submission — 2026-12-25\n| a | b |",
        }));

        Assert.True(outcome.Success);
        Assert.Contains("Submitted 2 worklog(s)", outcome.ResultText, StringComparison.Ordinal);
        Assert.Contains("2 unticketed entries skipped", outcome.ResultText, StringComparison.Ordinal);

        Assert.Equal(2, tempo.CreatedWorklogs.Count);
        var first = JsonNode.Parse(tempo.CreatedWorklogs[0])!.AsObject();
        var second = JsonNode.Parse(tempo.CreatedWorklogs[1])!.AsObject();
        // Summed duration per ticket (3600 + 1800 = 5400 for EVA-101).
        Assert.Equal(5400, (int)first["timeSpentSeconds"]!.GetValue<int>());
        Assert.Equal(900, (int)second["timeSpentSeconds"]!.GetValue<int>());
        Assert.Equal("2026-12-25", (string)first["startDate"]!);
        // The idempotency marker + the ticket ride the description — C2 (Wave-7a
        // review): the marker is PER TICKET (eva-action:<id>:<TICKET>) so a partial
        // prior run is detectable per ticket.
        Assert.Contains("eva-action:action-1:EVA-101", (string)first["description"]!);
        Assert.Contains("EVA-101", (string)first["description"]!);
        Assert.Contains("eva-action:action-1:EVA-102", (string)second["description"]!);
        // Tempo v4: the numeric issue id (resolved through JIRA) + the author account.
        Assert.Equal(JiraCollectorFake.CreatedIssueId, first["issueId"]!.GetValue<long>());
        Assert.Equal("fake-jira-account", (string)first["authorAccountId"]!);
    }

    [Fact]
    public async Task JiraTempoSubmit_ServerModeFailsBeforeEitherServiceIsCalled()
    {
        var secrets = new JiraCollectorFake.FakeSecretStore();
        var jiraTransport = new JiraCollectorFake.Handler();
        var tempoTransport = new TempoClientFake.Handler();
        using var jira = new JiraClient(new JiraOptions { AuthMode = JiraAuthMode.Server }, secrets, jiraTransport);
        using var tempo = new TempoClient(new TempoOptions(), secrets, tempoTransport);
        var handler = new JiraTempoSubmitActionHandler(jira, tempo);

        var outcome = await handler.ExecuteAsync(Proposal(handler.Id, new()
        {
            ["day"] = "2026-12-25",
            ["groups"] = GroupsJson,
        }));

        Assert.False(outcome.Success);
        Assert.Contains("Tempo for Jira Server/Data Center is not supported", outcome.Error);
        Assert.Empty(jiraTransport.Calls);
        Assert.Empty(tempoTransport.Calls);
    }

    [Fact]
    public async Task JiraTempoSubmit_WithoutCloudAccountId_DoesNotPostAWorklog()
    {
        var secrets = new JiraCollectorFake.FakeSecretStore();
        var tempoTransport = new TempoClientFake.Handler();
        using var jira = new JiraClient(new JiraOptions(), secrets, new MissingCloudAccountJiraFake());
        using var tempo = new TempoClient(new TempoOptions(), secrets, tempoTransport);
        var handler = new JiraTempoSubmitActionHandler(jira, tempo);

        var outcome = await handler.ExecuteAsync(Proposal(handler.Id, new()
        {
            ["day"] = "2026-12-25",
            ["groups"] = GroupsJson,
        }));

        Assert.False(outcome.Success);
        Assert.Contains("account ID required by Tempo", outcome.Error);
        Assert.StartsWith("GET /4/worklogs?from=", Assert.Single(tempoTransport.Calls));
    }

    private sealed class MissingCloudAccountJiraFake : JiraCollectorFake.Handler
    {
        protected override (HttpStatusCode, string) Route(HttpRequestMessage request, string path) =>
            path.EndsWith("/myself", StringComparison.Ordinal) ? (HttpStatusCode.OK, "{}") : base.Route(request, path);
    }

    [Fact]
    public async Task JiraTempoSubmit_MissingDayOrEntries_FailsValidation()
    {
        var (handler, _, _) = BuildHandler();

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

    [Fact]
    public async Task JiraTempoSubmit_MissingGroups_FailsHonesty()
    {
        var (handler, tempo, _) = BuildHandler();
        var outcome = await handler.ExecuteAsync(Proposal(handler.Id, new()
        {
            ["day"] = "2026-12-25",
            ["entries"] = "| a | b |",
        }));

        Assert.False(outcome.Success);
        Assert.Contains("groups", outcome.Error, StringComparison.Ordinal);
        Assert.Empty(tempo.CreatedWorklogs); // nothing submitted without the payload
    }

    [Fact]
    public async Task JiraTempoSubmit_ZeroDurationTicket_IsSkippedHonestly()
    {
        var (handler, tempo, _) = BuildHandler();
        var groups = """
        [{"ticket":"EVA-101","entries":[{"startedAt":"2026-12-25T09:00:00Z","endedAt":"2026-12-25T09:00:00Z","seconds":0}]},
         {"ticket":"EVA-102","entries":[{"startedAt":"2026-12-25T13:00:00Z","endedAt":"2026-12-25T13:15:00Z","seconds":900}]}]
        """;
        var outcome = await handler.ExecuteAsync(Proposal(handler.Id, new()
        {
            ["day"] = "2026-12-25",
            ["groups"] = groups,
            ["entries"] = "| a | b |",
        }));

        Assert.True(outcome.Success);
        Assert.Contains("skipped 1 ticket(s) with zero/unresolved duration: EVA-101",
            outcome.ResultText, StringComparison.Ordinal);
        // Only the bookable ticket was submitted.
        Assert.Single(tempo.CreatedWorklogs);
        Assert.Contains("EVA-102", tempo.CreatedWorklogs[0]);
    }

    [Fact]
    public async Task JiraTempoSubmit_AllZeroDuration_BooksAFailedNothingBookable()
    {
        var (handler, tempo, _) = BuildHandler();
        var groups = """
        [{"ticket":"EVA-101","entries":[{"startedAt":"2026-12-25T09:00:00Z","endedAt":null,"seconds":0}]}]
        """;
        var outcome = await handler.ExecuteAsync(Proposal(handler.Id, new()
        {
            ["day"] = "2026-12-25",
            ["groups"] = groups,
            ["entries"] = "| a | b |",
        }));

        Assert.False(outcome.Success); // never a fake success
        Assert.Contains("nothing bookable", outcome.Error, StringComparison.Ordinal);
        Assert.Empty(tempo.CreatedWorklogs);
    }

    [Fact]
    public async Task JiraTempoSubmit_Rerun_SameActionId_IsIdempotentNoDoubleSubmit()
    {
        var (handler, tempo, _) = BuildHandler();
        var context = new Dictionary<string, string>
        {
            ["day"] = "2026-12-25",
            ["groups"] = GroupsJson,
            ["entries"] = "| a | b |",
        };

        var first = await handler.ExecuteAsync(Proposal(handler.Id, context, "req-1/action-1"));
        Assert.True(first.Success);
        Assert.Equal(2, tempo.CreatedWorklogs.Count);

        // A prior run's PER-TICKET markers are in the day's worklogs (the fake search
        // answer carries both tickets — C2 granularity) — the re-run detects FULL
        // coverage and submits NOTHING.
        tempo.ExistingWorklogDescriptions.Add(
            "Eva worklog 2026-12-25 for EVA-101 — eva-action:req-1/action-1:EVA-101");
        tempo.ExistingWorklogDescriptions.Add(
            "Eva worklog 2026-12-25 for EVA-102 — eva-action:req-1/action-1:EVA-102");
        var second = await handler.ExecuteAsync(Proposal(handler.Id, context, "req-1/action-1"));

        Assert.True(second.Success);
        Assert.Contains("already submitted", second.ResultText, StringComparison.Ordinal);
        Assert.Equal(2, tempo.CreatedWorklogs.Count); // unchanged — no double submit
    }

    [Fact]
    public async Task JiraTempoSubmit_PartialPriorCoverage_SubmitsOnlyTheUncoveredTicket()
    {
        // C2 (Wave-7a review — the defect class): a prior run landed SOME tickets and
        // a Tempo 5xx dropped the rest. An action-granular coverage check would book
        // a FALSE success "already submitted" while the dropped ticket never lands.
        // The PER-TICKET markers make the gap visible: ONLY the uncovered ticket is
        // submitted on the retry.
        var (handler, tempo, _) = BuildHandler();
        var context = new Dictionary<string, string>
        {
            ["day"] = "2026-12-25",
            ["groups"] = GroupsJson, // EVA-101 + EVA-102
            ["entries"] = "| a | b |",
        };

        tempo.ExistingWorklogDescriptions.Add(
            "Eva worklog 2026-12-25 for EVA-101 — eva-action:req-1/action-1:EVA-101");
        var outcome = await handler.ExecuteAsync(Proposal(handler.Id, context, "req-1/action-1"));

        Assert.True(outcome.Success);
        Assert.Contains("Submitted 1 worklog(s)", outcome.ResultText, StringComparison.Ordinal);
        Assert.Contains("EVA-102", outcome.ResultText, StringComparison.Ordinal);
        Assert.Contains("already submitted in a prior run: EVA-101", outcome.ResultText, StringComparison.Ordinal);
        Assert.Single(tempo.CreatedWorklogs);
        Assert.Contains("eva-action:req-1/action-1:EVA-102", tempo.CreatedWorklogs[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task JiraTempoSubmit_Tempo500OnSecondTicket_FailedOutcomeNamesItWithTheSubmittedList()
    {
        // m3 (Wave-7a review): the fake's advertised subclass seam, USED — the 500 on
        // the second ticket (EVA-102). The failed outcome names the failing ticket
        // AND the submitted list (C2: the durable record tells a retry what landed).
        var tempoTransport = new FailingTempoHandler { FailPostOrdinal = 2 };
        var secrets = new JiraCollectorFake.FakeSecretStore();
        var jira = new JiraClient(new JiraOptions(), secrets, new JiraCollectorFake.Handler());
        var tempo = new TempoClient(new TempoOptions(), secrets, tempoTransport);
        var handler = new JiraTempoSubmitActionHandler(jira, tempo);

        var outcome = await handler.ExecuteAsync(Proposal(handler.Id, new()
        {
            ["day"] = "2026-12-25",
            ["groups"] = GroupsJson, // EVA-101 + EVA-102 — the SECOND create 500s
            ["entries"] = "| a | b |",
        }, "req-1/action-1"));

        Assert.False(outcome.Success); // never a fake success
        Assert.Contains("EVA-102: Tempo:", outcome.Error, StringComparison.Ordinal);
        Assert.Contains("submitted this run: EVA-101", outcome.Error, StringComparison.Ordinal);
        Assert.Single(tempoTransport.CreatedWorklogs); // EVA-101 landed; EVA-102's 500 never records
    }

    [Fact]
    public async Task JiraTempoSubmit_C2Retry_PartialFailureThenRetrySubmitsOnlyTheUncovered()
    {
        // m3/C2 (Wave-7a review — the full scenario): attempt 1 submits A+B, C fails
        // (Tempo 5xx) → the failed outcome names C AND the submitted list → the retry
        // submits ONLY C (the per-ticket markers of A/B are found by the search —
        // the subclassed fake simulates the real persistence) → final outcome complete.
        var tempoTransport = new FailingTempoHandler { FailPostOrdinal = 3 };
        var secrets = new JiraCollectorFake.FakeSecretStore();
        var jira = new JiraClient(new JiraOptions(), secrets, new JiraCollectorFake.Handler());
        var tempo = new TempoClient(new TempoOptions(), secrets, tempoTransport);
        var handler = new JiraTempoSubmitActionHandler(jira, tempo);
        var context = new Dictionary<string, string>
        {
            ["day"] = "2026-12-25",
            ["groups"] = ThreeGroupsJson, // EVA-101 + EVA-102 + EVA-103
            ["entries"] = "| a | b |",
        };

        var first = await handler.ExecuteAsync(Proposal(handler.Id, context, "req-1/action-1"));
        Assert.False(first.Success);
        Assert.Contains("EVA-103: Tempo:", first.Error, StringComparison.Ordinal);
        Assert.Contains("submitted this run: EVA-101, EVA-102", first.Error, StringComparison.Ordinal);
        Assert.Equal(2, tempoTransport.CreatedWorklogs.Count);

        // The retry — the seam stops failing; the search now answers from the worklogs
        // the handler itself created (real persistence): A/B covered, C submitted.
        tempoTransport.FailPostOrdinal = null;
        var second = await handler.ExecuteAsync(Proposal(handler.Id, context, "req-1/action-1"));

        Assert.True(second.Success);
        Assert.Contains("Submitted 1 worklog(s)", second.ResultText, StringComparison.Ordinal);
        Assert.Contains("EVA-103", second.ResultText, StringComparison.Ordinal);
        Assert.Equal(3, tempoTransport.CreatedWorklogs.Count); // 2 + the one retry — nothing doubled
        foreach (var ticket in new[] { "EVA-101", "EVA-102", "EVA-103" })
            Assert.Single(tempoTransport.CreatedWorklogs, body => body.Contains(ticket, StringComparison.Ordinal));
    }

    [Fact]
    public async Task JiraTempoSubmit_UnresolvableIssueKey_FailedOutcomePerTicket()
    {
        // m3 (Wave-7a review): the subclassed JIRA fake 404s the issue lookup — the
        // ticket cannot resolve to Tempo's numeric id → an honest per-ticket failure,
        // nothing booked.
        var tempoTransport = new TempoClientFake.Handler();
        var jiraTransport = new IssueNotFoundJiraFake();
        var secrets = new JiraCollectorFake.FakeSecretStore();
        var jira = new JiraClient(new JiraOptions(), secrets, jiraTransport);
        var tempo = new TempoClient(new TempoOptions(), secrets, tempoTransport);
        var handler = new JiraTempoSubmitActionHandler(jira, tempo);

        var outcome = await handler.ExecuteAsync(Proposal(handler.Id, new()
        {
            ["day"] = "2026-12-25",
            ["groups"] = GroupsJson,
            ["entries"] = "| a | b |",
        }));

        Assert.False(outcome.Success);
        Assert.Contains("issue key not resolvable", outcome.Error, StringComparison.Ordinal);
        Assert.Contains("EVA-101", outcome.Error, StringComparison.Ordinal);
        Assert.Contains("EVA-102", outcome.Error, StringComparison.Ordinal);
        Assert.Empty(tempoTransport.CreatedWorklogs); // nothing booked without a numeric id
    }

    /// <summary>The three-ticket groups payload the C2/m3 tests drive (scalar seconds
    /// — the producer contract's compact form the parser accepts).</summary>
    private const string ThreeGroupsJson = """
    [{"ticket":"EVA-101","seconds":900},
     {"ticket":"EVA-102","seconds":900},
     {"ticket":"EVA-103","seconds":900}]
    """;

    /// <summary>m3 seam subclass: the Nth POST /4/worklogs answers 500 (1-based), and
    /// the idempotency search answers from the worklogs THIS handler created — the
    /// real-persistence simulation the C2 retry scenario needs.</summary>
    private sealed class FailingTempoHandler : TempoClientFake.Handler
    {
        /// <summary>When set, the Nth create call answers 500 instead of 200.</summary>
        public int? FailPostOrdinal { get; set; }

        private int _posts;

        /// <summary>Descriptions of the worklogs this handler CREATED successfully.</summary>
        public List<string> PersistedDescriptions { get; } = [];

        protected override (HttpStatusCode, string) Route(HttpRequestMessage request, string path)
        {
            if (request.Method == HttpMethod.Post && path.Contains("4/worklogs", StringComparison.Ordinal))
            {
                _posts++;
                if (FailPostOrdinal is int n && _posts == n)
                    return (HttpStatusCode.InternalServerError, """{"error":"tempo 500"}""");

                // Capture the description BEFORE base routes it (StringContent buffers —
                // the body stays re-readable).
                var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("description", out var d) &&
                    d.ValueKind == JsonValueKind.String)
                    PersistedDescriptions.Add(d.GetString()!);
            }

            if (request.Method == HttpMethod.Get && path.Contains("4/worklogs", StringComparison.Ordinal))
            {
                var results = new JsonArray();
                foreach (var description in PersistedDescriptions)
                    results.Add(new JsonObject { ["id"] = 1, ["description"] = description });
                var answer = new JsonObject
                {
                    ["metadata"] = new JsonObject { ["length"] = results.Count },
                    ["results"] = results,
                };
                return (HttpStatusCode.OK, answer.ToJsonString());
            }

            return base.Route(request, path);
        }
    }

    /// <summary>m3 seam subclass: the issue LOOKUP (Tempo's id resolution) 404s —
    /// every search/myself answer stays canned.</summary>
    private sealed class IssueNotFoundJiraFake : JiraCollectorFake.Handler
    {
        protected override (HttpStatusCode, string) Route(HttpRequestMessage request, string path)
        {
            if (request.Method == HttpMethod.Get &&
                path.Contains("rest/api/3/issue/", StringComparison.Ordinal))
                return (HttpStatusCode.NotFound,
                    """{"errorMessages":["issue not found"],"errors":{}}""");
            return base.Route(request, path);
        }
    }

    [Fact]
    public async Task HeavyTicketedDay_Payload_FitsTheCap_AndPassesTheHandlerValidation()
    {
        // M1 (Wave-7a review pin): a 500-entry quote-heavy day. The defect chain:
        // the recap loop only shrank the entries MARKDOWN → it could drive it to
        // empty → the payload builder skipped the blank value → the handler's
        // entries check failed the action EVERY day. The fix's two halves:
        // (1) the groups payload is byte-budgeted (≤ GroupsQuotedBudgetChars
        // quoted), leaving ≥ 16 KB of headroom under the cap for the recap loop to
        // shrink the markdown INTO — the worst case (markdown shrunk to empty)
        // still produces a payload inside RequestLimits.MaxPayloadLength;
        // (2) the handler requires 'entries' ONLY when 'groups' is absent, so the
        // groups-carrying payload passes validation with or without the markdown.
        var rows = Enumerable.Range(0, 500)
            .Select(i => new WorklogEntryRow(
                i.ToString("D4"), "2026-12-25T09:00:00Z", "2026-12-25T09:00:01Z", null,
                "task-" + i, null, "activity", null, null, null, null, null, null,
                "activity", "MP-BULK", null))
            .ToArray();

        var groups = WorkLogSubmissionCollectorService.BuildGroupsJson(rows);
        Assert.True(Frontmatter.Quote(groups).Length <=
            WorkLogSubmissionCollectorService.GroupsQuotedBudgetChars);

        // (1) The worst-case payload — budgeted groups + the recap loop's shrink
        // target (entries dropped to empty, the payload builder skips the blank).
        // The 48 KB budget leaves ≥ 16 KB under the 64 KB cap, so the loop can
        // ALWAYS converge (shrink the markdown toward empty) — groups-only fits.
        var worstCase = RequestActionPayload.Build([
            new KeyValuePair<string, string?>("day", "2026-12-25"),
            new KeyValuePair<string, string?>("tickets", "MP-BULK"),
            new KeyValuePair<string, string?>("groups", groups),
            new KeyValuePair<string, string?>("entries", string.Empty),
        ]);
        Assert.NotNull(worstCase);
        Assert.True(worstCase!.Length <= RequestLimits.MaxPayloadLength,
            $"the groups-only payload is {worstCase.Length} chars — over the " +
            $"{RequestLimits.MaxPayloadLength} cap (the byte budget left no room)");

        // (2) The handler consumes the groups-carrying payload WITHOUT an entries
        // markdown and WITHOUT a validation failure — the fake books the budgeted
        // single group (validation passing IS the pin).
        var (handler, tempo, _) = BuildHandler();
        var outcome = await handler.ExecuteAsync(Proposal(handler.Id, new()
        {
            ["day"] = "2026-12-25",
            ["groups"] = groups,
            // NOTE: no 'entries' key at all — the M1 relaxation.
        }, "req-1/action-1"));

        Assert.True(outcome.Success);
        Assert.Single(tempo.CreatedWorklogs);
    }

    [Fact]
    public async Task JiraTempoSubmit_NotConfigured_BooksTheHonestFailure()
    {
        // The Linux-dev-box discipline: an EMPTY secret store → the honest "not
        // configured" state, never a fake submission (the real handler path — the fake
        // transports are irrelevant because the credentials resolve first).
        var emptySecrets = new EmptySecretStore();
        var jira = new JiraClient(new JiraOptions(), emptySecrets, new JiraCollectorFake.Handler());
        var tempo = new TempoClient(new TempoOptions(), emptySecrets, new TempoClientFake.Handler());
        var handler = new JiraTempoSubmitActionHandler(jira, tempo);

        var outcome = await handler.ExecuteAsync(Proposal(handler.Id, new()
        {
            ["day"] = "2026-12-25",
            ["groups"] = GroupsJson,
            ["entries"] = "| a | b |",
        }));

        Assert.False(outcome.Success);
        Assert.Contains("not configured", outcome.Error, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class EmptySecretStore : ISecretStore
    {
        public string? TryRead(string name) => null;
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
