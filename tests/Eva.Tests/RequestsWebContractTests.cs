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

namespace Eva.Tests;

/// <summary>
/// Phase 10D-2b UI-contract tests: the exact query shapes + response records the
/// TODO pipeline band and the Requests tab (Tab 5) consume, deserialized from the
/// live API into <c>Eva.Web.Services</c> records. The proposed <c>TodoFollowUp</c>
/// state is seeded through the REAL producer (POST /api/todos → the endpoint's
/// EnsureProposalsAsync leg), never hand-written. Collection "eva-api" — every
/// assertion is id-scoped; the propose/execute loops + legacy migration are off
/// in <see cref="EvaApiFactory"/>, so transitions ride the DI-resolved service.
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

    /// <summary>Creates a real todo through the API — the endpoint awaits the
    /// ≥1-proposal guarantee, so its TodoFollowUp request is born-proposed and
    /// carries source.reference = todo id (the band's join key).</summary>
    private async Task<string> SeedTodoAsync(string title)
    {
        var response = await _client.PostAsJsonAsync("/api/todos", new { title });
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("id").GetString()!;
    }

    private async Task<List<WebRequestDto>> BandQueryAsync(string? sourceRef)
    {
        var url = "/api/requests?taskType=TodoFollowUp&status=proposed&limit=200" +
                  (sourceRef is null ? "" : "&sourceRef=" + Uri.EscapeDataString(sourceRef));
        var list = await _client.GetFromJsonAsync<List<WebRequestDto>>(url);
        Assert.NotNull(list);
        return list!;
    }

    // -- the band's query shape + record mirror ------------------------------------------------

    [Fact]
    public async Task BandQuery_ProposedTodoFollowUp_DeserializesIntoWebRecords()
    {
        var todoId = await SeedTodoAsync("band contract check");

        // The EXACT query the TODO band issues (taskType + status + limit; the panel
        // then joins by SourceRef client-side) — every identity field the band/row
        // renders must arrive populated, and the JSON must deserialize into the Web
        // mirror. Since the Phase 10D-2b list fix, each row ALSO carries its action
        // summaries (the band's action preview + the per-row strip consume them).
        var band = await BandQueryAsync(null);
        var request = band.FirstOrDefault(r => r.SourceRef == todoId);
        Assert.NotNull(request);
        Assert.Equal("TodoFollowUp", request!.TaskType);
        Assert.Equal("proposed", request.Status);
        Assert.Equal("band contract check", request.Subject); // subject = todo title at proposal time
        Assert.False(string.IsNullOrWhiteSpace(request.CreatedAt));
        Assert.NotEmpty(request.Actions); // the LIST row carries the action summaries
        foreach (var action in request.Actions)
        {
            Assert.False(string.IsNullOrWhiteSpace(action.Id));
            Assert.False(string.IsNullOrWhiteSpace(action.Skill));
            Assert.Equal("proposed", action.Status);
        }

        // The per-todo sourceRef lookup (the row strip's join, API-side).
        var mine = await BandQueryAsync(todoId);
        var hit = Assert.Single(mine);
        Assert.Equal(request.Id, hit.Id);
        Assert.Equal(todoId, hit.SourceRef);

        // The DETAIL mirror carries the action rows (the band card's action list and
        // Tab 5's action cards consume these shapes): ≥1 proposed action with the
        // fields the UI renders.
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
    }

    // -- D1: the band/row "Do it" approves the WHOLE request -------------------------------------

    [Fact]
    public async Task ApproveWholeRequest_WebApproveDtoNull_200_RequestLeavesTheBand()
    {
        var todoId = await SeedTodoAsync("do it contract check");
        var band = await BandQueryAsync(todoId);
        var request = Assert.Single(band);

        // D1 semantics: {actions: null} = every proposed action — the Web client's
        // whole-request approve body must round-trip through the real endpoint.
        var response = await _client.PostAsJsonAsync(
            $"/api/requests/{request.TaskType}/{request.Id}/approve",
            new WebRequestApproveDto(null));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // The request leaves stage 02 → the band query no longer returns it.
        var after = await BandQueryAsync(todoId);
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

    private async Task<Eva.Backend.Api.RequestDto> CreateViaApiAsync(object payload)
    {
        var response = await _client.PostAsJsonAsync("/api/requests", payload);
        response.EnsureSuccessStatusCode();
        var dto = await response.Content.ReadFromJsonAsync<Eva.Backend.Api.RequestDto>();
        Assert.NotNull(dto);
        return dto!;
    }
}