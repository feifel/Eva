using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Eva.Backend.Services.Requests;
using Microsoft.Extensions.DependencyInjection;

// The Eva.Web contract mirrors — aliased so they never collide with the
// Eva.Backend.Api DTOs of the same names. These are the records the Blazor
// panels deserialize; every test here hits the REAL host and deserializes the
// live JSON into them, which is what catches contract drift between the
// backend surface and the maximized view (§3 single contract).
using WebRequestDto = Eva.Web.Services.RequestDto;
using WebRequestDetailDto = Eva.Web.Services.RequestDetailDto;
using WebRequestActionDto = Eva.Web.Services.RequestActionDto;
using WebRequestApproveDto = Eva.Web.Services.RequestApproveDto;
using WebRequestRefineDto = Eva.Web.Services.RequestActionRefineDto;
using WebRequestPageDto = Eva.Web.Services.RequestPageDto;
using WebSkillDefinitionDto = Eva.Web.Services.SkillDefinitionDto;

namespace Eva.Tests;

/// <summary>
/// Phase 10D-2b UI-contract tests: the exact query shapes + response records the
/// Requests tab (Tab 5) consumes, deserialized from the live API into
/// <c>Eva.Web.Services</c> records. Wave 5a (§16): the todo band's follow-up
/// requests are retired — a todo IS a <c>ToDo</c> request, seeded through the REAL
/// producer (POST /api/todos → the endpoint's EnsureProposalsAsync leg → the todo's
/// OWN request is proposed and carries its action). Collection "eva-api" — every
/// assertion is id-scoped; the propose/execute loops + migrations are off in
/// <see cref="EvaApiFactory"/>, so transitions ride the DI-resolved service.
/// </summary>
[Collection("eva-api")]
public sealed class RequestsWebContractTests
{
    private readonly HttpClient _client;
    private readonly EvaApiFactory _factory;

    public RequestsWebContractTests(EvaApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private RequestPipelineService Requests => _factory.Services.GetRequiredService<RequestPipelineService>();

    /// <summary>Seeds the proposed stage through the DI-resolved service (the HTTP
    /// propose endpoint is E2E-gated off; same seam as RequestApiTests).</summary>
    private Task<RequestRecord> ProposeViaServiceAsync(
        string taskType, string requestId, params ProposeActionInput[] actions) =>
        Requests.ProposeAsync(taskType, requestId,
            actions.Length > 0 ? actions : [new ProposeActionInput("NoAction", "seed")]);

    /// <summary>Creates a real todo through the API — Wave 5a (§16): the todo IS a
    /// ToDo request; the endpoint awaits the ≥1-proposal guarantee, so the todo's
    /// OWN request is proposed and carries the proposal action.</summary>
    private async Task<string> SeedTodoAsync(string title)
    {
        var response = await _client.PostAsJsonAsync("/api/todos", new { title });
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("id").GetString()!;
    }

    private async Task<List<WebRequestDto>> BandQueryAsync(string taskType, string? sourceRef = null)
    {
        var url = "/api/requests?taskType=" + taskType + "&status=proposed&limit=200" +
                  (sourceRef is null ? "" : "&sourceRef=" + Uri.EscapeDataString(sourceRef));
        var list = await _client.GetFromJsonAsync<List<WebRequestDto>>(url);
        Assert.NotNull(list);
        return list!;
    }

    // -- the band's query shape + record mirror ------------------------------------------------

    [Fact]
    public async Task BandQuery_ProposedToDoRequest_DeserializesIntoWebRecords()
    {
        var todoId = await SeedTodoAsync("band contract check");

        // Wave 5a (§16): the todo IS the proposed ToDo request — the same list-query
        // shape the Tab 5 rows consume (taskType + status + limit), now on taskType=
        // ToDo. Every identity field the rows render must arrive populated, and the
        // JSON must deserialize into the Web mirror. Each row ALSO carries its
        // action summaries (the Phase 10D-2b list fix).
        var band = await BandQueryAsync("ToDo");
        var request = band.FirstOrDefault(r => r.Id == todoId);
        Assert.NotNull(request);
        Assert.Equal("ToDo", request!.TaskType);
        Assert.Equal("proposed", request.Status);
        Assert.Equal("band contract check", request.Subject); // subject = todo title
        Assert.False(string.IsNullOrWhiteSpace(request.CreatedAt));
        Assert.NotEmpty(request.Actions); // the LIST row carries the action summaries
        foreach (var action in request.Actions)
        {
            Assert.False(string.IsNullOrWhiteSpace(action.Id));
            Assert.False(string.IsNullOrWhiteSpace(action.Skill));
            Assert.Equal("proposed", action.Status);
        }

        // The DETAIL mirror carries the action rows (Tab 5's action cards consume
        // these shapes): ≥1 proposed action with the fields the UI renders.
        var detail = await _client.GetFromJsonAsync<WebRequestDetailDto>(
            $"/api/requests/{request.TaskType}/{request.Id}");
        Assert.NotNull(detail);
        Assert.NotEmpty(detail!.Actions);
        foreach (var action in detail.Actions)
        {
            Assert.False(string.IsNullOrWhiteSpace(action.Id));
            Assert.False(string.IsNullOrWhiteSpace(action.Skill));
            Assert.Equal("proposed", action.Status);
        }

        // m2 (Wave-5b code review): pin the per-file detail payload — the
        // metadata.json tab renders the RAW vault file (must parse as JSON and
        // carry the request's `status`), and proposal.md exists once proposed
        // (the proposal.md tab renders it; a null here would surface the empty
        // state on a request that HAS a proposal).
        Assert.NotNull(detail.MetadataJson);
        using (var metadata = JsonDocument.Parse(detail.MetadataJson!))
        {
            Assert.Equal(RequestVocabulary.ToWire(RequestStatus.Proposed),
                metadata.RootElement.GetProperty("status").GetString());
        }
        Assert.False(string.IsNullOrWhiteSpace(detail.ProposalMarkdown));
    }

    // -- D1: the band/row "Do it" approves the WHOLE request -------------------------------------

    [Fact]
    public async Task ApproveWholeRequest_WebApproveDtoNull_200_RequestLeavesTheBand()
    {
        var todoId = await SeedTodoAsync("do it contract check");
        var band = await BandQueryAsync("ToDo");
        var request = band.FirstOrDefault(r => r.Id == todoId);
        Assert.NotNull(request);

        // D1 semantics: {actions: null} = every proposed action — the Web client's
        // whole-request approve body must round-trip through the real endpoint
        // (Wave 5a: the todo's OWN request, taskType=ToDo).
        var response = await _client.PostAsJsonAsync(
            $"/api/requests/{request.TaskType}/{request.Id}/approve",
            new WebRequestApproveDto(null));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // The request leaves stage 02 → the proposed band query no longer returns it.
        var after = await BandQueryAsync("ToDo");
        Assert.DoesNotContain(after, r => r.Id == request.Id);

        // The detail mirror agrees (Web record over the live JSON).
        var detail = await _client.GetFromJsonAsync<WebRequestDetailDto>(
            $"/api/requests/{request.TaskType}/{request.Id}");
        Assert.NotNull(detail);
        Assert.Equal("approved", detail!.Status);
        Assert.NotEmpty(detail.Actions);
        Assert.NotEmpty(detail.Log); // the log.jsonl trail renders in the detail column
    }

    // -- subset approve (Tab 5 only, D1) + action/detail mirrors ----------------------------------

    [Fact]
    public async Task ApproveSubset_WebRecords_CarryPerActionStates()
    {
        var created = await CreateViaApiAsync(new { taskType = "WebApprove", subject = "subset check" });
        await ProposeViaServiceAsync("WebApprove", created.Id,
            new ProposeActionInput("SkillA", "a"), new ProposeActionInput("SkillB", "b"));

        var response = await _client.PostAsJsonAsync(
            $"/api/requests/WebApprove/{created.Id}/approve",
            new WebRequestApproveDto(["action-01"]));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // The detail mirror carries the per-action states the action cards render.
        // Subset semantics (review MAJOR): the UNSELECTED action is now flipped to
        // rejected in the same transition — it can never be acted on afterwards.
        var detail = await _client.GetFromJsonAsync<WebRequestDetailDto>(
            $"/api/requests/WebApprove/{created.Id}");
        Assert.NotNull(detail);
        var first = Assert.Single(detail!.Actions, a => a.Id == "action-01");
        var second = Assert.Single(detail.Actions, a => a.Id == "action-02");
        Assert.Equal("approved", first.Status);
        Assert.Equal("rejected", second.Status);
        Assert.NotNull(detail.Body); // request.md content renders as <pre>
        Assert.Equal("manual", detail.SourceKind);

        // The durable trail carries the decline as its own event.
        Assert.Contains(detail.Log, e => e.Event == "request.approved");
        var declined = Assert.Single(detail.Log, e => e.Event == "action.declined");
        Assert.Equal(["action-02"], declined.Actions);
    }

    // -- refine (PATCH) ----------------------------------------------------------------------------

    [Fact]
    public async Task RefineAction_WebRefineDto_RoundTripsIntoWebActionRecord()
    {
        var created = await CreateViaApiAsync(new { taskType = "WebRefine", subject = "refine check" });
        await ProposeViaServiceAsync("WebRefine", created.Id,
            new ProposeActionInput("SkillA", "original"));

        var response = await _client.PatchAsJsonAsync(
            $"/api/requests/WebRefine/{created.Id}/actions/action-01",
            new WebRequestRefineDto(Summary: "improved", Payload: "key: value"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var refined = await response.Content.ReadFromJsonAsync<WebRequestActionDto>();
        Assert.NotNull(refined);
        Assert.Equal("improved", refined!.Summary);
        Assert.Equal("key: value", refined.Payload);
        Assert.Equal("proposed", refined.Status);
        Assert.Equal("action-01", refined.Id);
    }

    // -- retry (failed → approved, the Tab 5 manual retry) --------------------------------------------

    [Fact]
    public async Task Retry_FailedRequest_200_ViaWebClientShape()
    {
        // Drive a REAL failure the same way RequestApiTests does: an action whose
        // skill no discovery can resolve fails permanently → the request finalises
        // as `failed` → the Web client's retry endpoint flips it back to approved.
        var created = await CreateViaApiAsync(new { taskType = "WebRetry", subject = "doomed" });
        await ProposeViaServiceAsync("WebRetry", created.Id,
            new ProposeActionInput("NoSuchSkillAnywhere", "will never resolve"));
        await Requests.ApproveAsync("WebRetry", created.Id, null);
        var executor = _factory.Services.GetRequiredService<RequestExecutorService>();
        var failedRun = await executor.ExecuteRequestAsync("WebRetry", created.Id);
        Assert.Equal(RequestStatus.Failed, failedRun.Status);

        // The failed request still appears in the list mirror (stage 03 bucket).
        var list = await _client.GetFromJsonAsync<List<WebRequestDto>>(
            "/api/requests?taskType=WebRetry&limit=50");
        Assert.NotNull(list);
        var row = Assert.Single(list!, r => r.Id == created.Id);
        Assert.Equal("failed", row.Status);

        var retried = await _client.PostAsync($"/api/requests/WebRetry/{created.Id}/retry", content: null);
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
    }

    // -- m5 (Wave-7a review): the View projection pinned ON THE WEB MIRROR --------------------------

    [Fact]
    public async Task ListProjection_ViewsMarker_DeserializesIntoTheWebMirror()
    {
        // The backend projects request.md's first-line "Views:" marker into
        // RequestDto.View (the 7b saved-view chips consume it) — the BROWSER rows
        // deserialize the SAME JSON into the Eva.Web mirror, and a missing property
        // would drop SILENTLY. Pin the mirror end of the contract.
        var created = await CreateViaApiAsync(new
        {
            taskType = "WebProjectionProbe",
            subject = "View projection check",
            body = "Views: veracode-open, mp-unassigned\n\nThe scan flagged three findings.",
        });

        var list = await _client.GetFromJsonAsync<List<WebRequestDto>>(
            "/api/requests?taskType=WebProjectionProbe&limit=50");
        Assert.NotNull(list);
        var row = Assert.Single(list!, r => r.Id == created.Id);
        Assert.Equal("veracode-open, mp-unassigned", row.View); // the mirror carries it
    }

    [Fact]
    public async Task ListProjection_TodoBadges_DeserializeIntoTheWebMirror()
    {
        // Wave 12 (UI round): the ToDo row badges (due/project/source) + the todo
        // project/source filters ride the LIST row — created through the REAL facade
        // (POST /api/todos with due + project), deserialized into the Web mirror.
        var response = await _client.PostAsJsonAsync("/api/todos", new
        {
            title = "wave12 list badge check",
            due = "2027-01-15",
            project = "Eva",
        });
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var todoId = doc.RootElement.GetProperty("id").GetString()!;

        var list = await _client.GetFromJsonAsync<List<WebRequestDto>>(
            "/api/requests?taskType=ToDo&limit=200");
        Assert.NotNull(list);
        var row = list!.FirstOrDefault(r => r.Id == todoId);
        Assert.NotNull(row);
        Assert.Equal("manual", row!.SourceKind); // the source-kind badge
        Assert.Equal("2027-01-15", row.TodoDue);
        Assert.Equal(false, row.TodoDone);       // a fresh todo is open
        Assert.Equal("Eva", row.TodoProject);

        // A non-ToDo request leaves all four fields null (the cache columns are
        // ToDo-only by construction — the projection gate keeps the contract honest).
        await CreateViaApiAsync(new { taskType = "WebTodoBadgesNull", subject = "not a todo" });
        var otherList = await _client.GetFromJsonAsync<List<WebRequestDto>>(
            "/api/requests?taskType=WebTodoBadgesNull&limit=10");
        var otherRow = Assert.Single(otherList!);
        Assert.Null(otherRow.SourceKind);
        Assert.Null(otherRow.TodoDue);
        Assert.Null(otherRow.TodoDone);
        Assert.Null(otherRow.TodoProject);
    }

    private async Task<Eva.Backend.Api.RequestDto> CreateViaApiAsync(object payload)
    {
        var response = await _client.PostAsJsonAsync("/api/requests", payload);
        response.EnsureSuccessStatusCode();
        var dto = await response.Content.ReadFromJsonAsync<Eva.Backend.Api.RequestDto>();
        Assert.NotNull(dto);
        return dto!;
    }

    // -- Wave 12: the new contract shapes — paged list, skills, attachments, ToDo projection -------------------

    [Fact]
    public async Task WebPage_PagedContract_DeserializesIntoTheWebMirror()
    {
        // The Tab 5 stage views ride GET /api/requests/page — the browser deserializes
        // the SAME JSON into the Eva.Web mirror; a missing property would drop SILENTLY.
        var created1 = await CreateViaApiAsync(new { taskType = "WebPageContract", subject = "page one" });
        var created2 = await CreateViaApiAsync(new { taskType = "WebPageContract", subject = "page two" });

        var page = await _client.GetFromJsonAsync<WebRequestPageDto>(
            "/api/requests/page?taskType=WebPageContract&pageSize=1&page=1");
        Assert.NotNull(page);
        Assert.Equal(2, page.TotalCount);   // the FULL filtered set
        Assert.Equal(1, page.Page);
        Assert.Equal(1, page.PageSize);
        // Ordering is created_at DESC (newest first) — page 1 carries the later request.
        Assert.Equal(created2.Id, Assert.Single(page.Items).Id);

        var page2 = await _client.GetFromJsonAsync<WebRequestPageDto>(
            "/api/requests/page?taskType=WebPageContract&pageSize=1&page=2");
        Assert.Equal(2, page2!.TotalCount); // the count is stable across windows
        Assert.Equal(created1.Id, Assert.Single(page2.Items).Id);

        // The action-summary mirror carries the persisted Selected flag (default true).
        Assert.All(page.Items[0].Actions, a => Assert.True(a.Selected));
        Assert.All(page2.Items[0].Actions, a => Assert.True(a.Selected));
    }

    [Fact]
    public async Task WebSkills_DeserializeIntoTheWebMirror()
    {
        await _factory.Services.GetRequiredService<Eva.Backend.Services.Skills.SkillVaultSeeder>()
            .SeedDefaultsAsync();

        var skills = await _client.GetFromJsonAsync<List<WebSkillDefinitionDto>>("/api/skills");
        Assert.NotNull(skills);
        var todoCreate = Assert.Single(skills!, s => s.Name == "todo.create");
        Assert.NotNull(todoCreate.Fields); // the typed-fields form the ReviewApp renders
        var title = Assert.Single(todoCreate.Fields!, f => f.Key == "title");
        Assert.True(title.Required);
        Assert.Equal("text", title.Type);

        var one = await _client.GetFromJsonAsync<WebSkillDefinitionDto>("/api/skills/todo.create");
        Assert.NotNull(one);
        Assert.Equal("todo.create", one!.Name);
    }

    [Fact]
    public async Task WebDetail_AttachmentsAndTodoProjection_DeserializeIntoTheWebMirror()
    {
        // A ToDo request carries the projection; the attachment folder projects into
        // request-relative paths (the download route consumes them).
        var todoId = await SeedTodoAsync("wave12 detail mirror");
        var detail = await _client.GetFromJsonAsync<WebRequestDetailDto>(
            $"/api/requests/ToDo/{todoId}");
        Assert.NotNull(detail);
        Assert.NotNull(detail!.Todo); // populated for taskType ToDo
        Assert.NotNull(detail.Attachments); // an empty list (no folder) — never null-crashing

        // A non-ToDo request: the projection is null (the UI must not render a todo form).
        var other = await CreateViaApiAsync(new { taskType = "WebTodoNull", subject = "not a todo" });
        var otherDetail = await _client.GetFromJsonAsync<WebRequestDetailDto>(
            $"/api/requests/WebTodoNull/{other.Id}");
        Assert.Null(otherDetail!.Todo);
    }
}