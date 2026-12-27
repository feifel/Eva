using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Eva.Backend.Api;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Skills;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Microsoft.Extensions.DependencyInjection;

namespace Eva.Tests;

/// <summary>
/// Wave 12 — the new HTTP surface through the real host (shared hermetic
/// <see cref="EvaApiFactory"/>, collection "eva-api"): the PAGED list contract
/// (Phase 2), the skills definition API (Phase 5), the ReviewApp action
/// endpoints — add / remove / selection (Phases 6A/7), the attachment download
/// route (Phase 8) and the ToDo projection (Phase 9). Every test uses a UNIQUE
/// task type so the shared host never cross-contaminates; error shapes are
/// <c>{ "error": "..." }</c> with 400/404/409.
/// </summary>
[Collection("eva-api")]
public sealed class Wave12ApiTests
{
    private readonly HttpClient _client;
    private readonly EvaApiFactory _factory;

    public Wave12ApiTests(EvaApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private RequestPipelineService Requests => _factory.Services.GetRequiredService<RequestPipelineService>();
    private VaultStore Vault => _factory.Services.GetRequiredService<VaultStore>();

    private Task<RequestRecord> CreateAsync(string taskType, string subject) =>
        Requests.CreateAsync(new CreateRequestInput(taskType, subject, "body", null, null, null));

    private async Task<RequestRecord> ProposedAsync(string taskType, string subject,
        params ProposeActionInput[] actions)
    {
        var record = await CreateAsync(taskType, subject);
        await Requests.ProposeAsync(taskType, record.Id,
            actions.Length > 0 ? actions : [new ProposeActionInput("NoAction", "seed")]);
        return record;
    }

    // -- Phase 2: GET /api/requests/page -----------------------------------------------------------------

    [Fact]
    public async Task Page_DefaultContract_ShapeAndDefaults()
    {
        var taskType = "W12PageDefault";
        await CreateAsync(taskType, "one");

        var page = await _client.GetFromJsonAsync<RequestPageDto>(
            $"/api/requests/page?taskType={taskType}");

        Assert.NotNull(page);
        Assert.Equal(1, page.TotalCount);
        Assert.Equal(1, page.Page);        // 1-based default
        Assert.Equal(100, page.PageSize);  // default
        var item = Assert.Single(page.Items);
        Assert.Equal("one", item.Subject);
        Assert.Empty(item.Actions);
    }

    [Fact]
    public async Task Page_Clamps_InvalidPageAndSize()
    {
        var taskType = "W12PageClamp";
        await CreateAsync(taskType, "x");

        var oversized = await _client.GetFromJsonAsync<RequestPageDto>(
            $"/api/requests/page?taskType={taskType}&pageSize=500&page=0");
        Assert.Equal(100, oversized!.PageSize); // clamped to the max
        Assert.Equal(1, oversized.Page);        // 0 clamped to 1

        var zeroSize = await _client.GetFromJsonAsync<RequestPageDto>(
            $"/api/requests/page?taskType={taskType}&pageSize=0");
        Assert.Equal(100, zeroSize!.PageSize);  // <= 0 → default 100

        var negativePage = await _client.GetFromJsonAsync<RequestPageDto>(
            $"/api/requests/page?taskType={taskType}&page=-3");
        Assert.Equal(1, negativePage!.Page);
    }

    [Fact]
    public async Task Page_StatusSets_PendingAndDone_FilterBeforePaginate()
    {
        var taskType = "W12PageStatus";
        var live1 = await ProposedAsync(taskType, "live one");   // proposed  → pending
        var live2 = await CreateAsync(taskType, "live two");      // requested → pending
        var done1 = await ProposedAsync(taskType, "done one");    // → rejected → done
        await Requests.RejectAsync(taskType, done1.Id);
        var done2 = await ProposedAsync(taskType, "done two");
        await Requests.ApproveAsync(taskType, done2.Id, null);    // approved → still pending (not done)

        var pending = await _client.GetFromJsonAsync<RequestPageDto>(
            $"/api/requests/page?taskType={taskType}&status=pending");
        Assert.Equal(3, pending!.TotalCount); // live1, live2, done2(approved)
        Assert.DoesNotContain(pending.Items, i => i.Id == done1.Id);

        var done = await _client.GetFromJsonAsync<RequestPageDto>(
            $"/api/requests/page?taskType={taskType}&status=done");
        Assert.Equal(1, done!.TotalCount);
        Assert.Equal(done1.Id, Assert.Single(done.Items).Id);

        // The windowing: 4 requests, pageSize 2 → page 1 has 2, page 2 has 2,
        // totalCount is ALWAYS the full filtered set.
        var all = await _client.GetFromJsonAsync<RequestPageDto>(
            $"/api/requests/page?taskType={taskType}&pageSize=2");
        Assert.Equal(4, all!.TotalCount);
        Assert.Equal(2, all.Items.Count);

        var page2 = await _client.GetFromJsonAsync<RequestPageDto>(
            $"/api/requests/page?taskType={taskType}&pageSize=2&page=2");
        Assert.Equal(4, page2!.TotalCount);
        Assert.Equal(2, page2.Items.Count);
        Assert.Equal(
            all.Items.Select(i => i.Id).Concat(page2.Items.Select(i => i.Id)).OrderBy(x => x),
            new[] { live1.Id, live2.Id, done1.Id, done2.Id }.OrderBy(x => x));
    }

    [Fact]
    public async Task Page_InvalidStatus_400WithErrorShape()
    {
        var response = await _client.GetAsync("/api/requests/page?status=banana");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(string.IsNullOrWhiteSpace(
            error.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task Page_ListCarriesActionSummaries_WithSelectedFlag_RemovedExcluded()
    {
        var taskType = "W12PageActions";
        await _factory.Services.GetRequiredService<SkillVaultSeeder>().SeedDefaultsAsync();
        var record = await ProposedAsync(taskType, "with actions",
            new ProposeActionInput("NoAction", "keep"),
            new ProposeActionInput("NoAction", "drop"));

        await Requests.SetActionSelectedAsync(taskType, record.Id, "action-01", false);
        await Requests.RemoveActionAsync(taskType, record.Id, "action-02");

        var page = await _client.GetFromJsonAsync<RequestPageDto>(
            $"/api/requests/page?taskType={taskType}");
        var item = Assert.Single(page!.Items);
        var summary = Assert.Single(item.Actions); // the removed one leaves the LIST strip too
        Assert.Equal("action-01", summary.Id);
        Assert.False(summary.Selected);            // the persisted checkbox rides the list
    }

    // -- Phase 5: the skills definition API ---------------------------------------------------------------

    [Fact]
    public async Task Skills_List_ReturnsDefinitions_WithEffectiveFieldSchemas()
    {
        await _factory.Services.GetRequiredService<SkillVaultSeeder>().SeedDefaultsAsync();

        var skills = await _client.GetFromJsonAsync<List<SkillDefinitionDto>>("/api/skills");
        Assert.NotNull(skills);
        Assert.NotEmpty(skills);

        var todoCreate = Assert.Single(skills, s => s.Name == "todo.create");
        Assert.NotNull(todoCreate.Fields);           // built-in → code defaults by name
        Assert.Contains(todoCreate.Fields!, f => f.Key == "title" && f.Required);
        Assert.Equal("todo.create", todoCreate.ImplementedBy);
    }

    [Fact]
    public async Task Skills_List_ByTaskType_OnlyApplicable()
    {
        await _factory.Services.GetRequiredService<SkillVaultSeeder>().SeedDefaultsAsync();

        // A skill with an EXPLICIT task-type list — the vault is user-owned, so the
        // filter must honour it (the seeder defaults are mostly [*] wildcards).
        var record = await CreateAsync("W12SkillFilter", "probe");
        await _factory.Services.GetRequiredService<VaultStore>().WriteRecordAsync(
            "skills/jira.only/Skill.md",
            """
            ---
            name: jira.only
            purpose: "test skill"
            whenToUse: "tests"
            taskTypes: [Jira]
            implementedBy: "todo.create"
            ---

            # Skill: jira.only
            """,
            commitMessage: "test: skill", ct: default);

        var mails = await _client.GetFromJsonAsync<List<SkillDefinitionDto>>(
            "/api/skills?taskType=Mails");
        Assert.NotNull(mails);
        Assert.Contains(mails, s => s.Name == "todo.create"); // [*] wildcard applies everywhere
        Assert.DoesNotContain(mails, s => s.Name == "jira.only");

        var jira = await _client.GetFromJsonAsync<List<SkillDefinitionDto>>(
            "/api/skills?taskType=Jira");
        Assert.NotNull(jira);
        Assert.Contains(jira, s => s.Name == "jira.only");

        var all = await _client.GetFromJsonAsync<List<SkillDefinitionDto>>("/api/skills");
        Assert.Contains(all!, s => s.Name == "jira.only"); // no filter → everything
    }

    [Fact]
    public async Task Skills_List_InvalidTaskType_400()
    {
        var response = await _client.GetAsync("/api/skills?taskType=Not/A/Task/Type");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task Skills_Get_One_WithSchema_Unknown404_InvalidName400()
    {
        await _factory.Services.GetRequiredService<SkillVaultSeeder>().SeedDefaultsAsync();

        var one = await _client.GetFromJsonAsync<SkillDefinitionDto>("/api/skills/todo.create");
        Assert.NotNull(one);
        Assert.Equal("todo.create", one.Name);
        Assert.NotNull(one.Fields);

        var missing = await _client.GetAsync("/api/skills/no.such.skill");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        var missingError = await missing.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("not found", missingError.GetProperty("error").GetString(),
            StringComparison.Ordinal);

        var invalid = await _client.GetAsync("/api/skills/a%20b"); // space is not a valid name character
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    // -- Phases 6A/7: add / remove / selection through the API ----------------------------------------------

    [Fact]
    public async Task ActionAdd_201_WithTypedFields_ThenRemoveAndSelectionFlows()
    {
        await _factory.Services.GetRequiredService<SkillVaultSeeder>().SeedDefaultsAsync();
        var taskType = "W12ActionCrud";
        var record = await ProposedAsync(taskType, "action crud");

        // ADD — typed fields validate against the todo.create schema.
        var addResponse = await _client.PostAsJsonAsync(
            $"/api/requests/{taskType}/{record.Id}/actions",
            new RequestActionCreateDto("todo.create", "from the API", null,
                new Dictionary<string, JsonElement>
                {
                    ["title"] = JsonSerializer.Deserialize<JsonElement>("\"Added via API\""),
                }));
        Assert.Equal(HttpStatusCode.Created, addResponse.StatusCode);
        var added = await addResponse.Content.ReadFromJsonAsync<RequestActionDto>();
        Assert.NotNull(added);
        Assert.Equal("action-02", added!.Id); // next free slot
        Assert.True(added.Selected);

        // SELECTION — persist the checkbox, then the detail reflects it.
        var patch = await _client.PatchAsJsonAsync(
            $"/api/requests/{taskType}/{record.Id}/actions/action-01/selection",
            new RequestActionSelectionDto(false));
        Assert.True(patch.IsSuccessStatusCode);

        var detail = await _client.GetFromJsonAsync<RequestDetailDto>(
            $"/api/requests/{taskType}/{record.Id}");
        var first = Assert.Single(detail!.Actions, a => a.Id == "action-01");
        Assert.False(first.Selected);

        // REMOVE — the action leaves the live views (the audit record stays).
        var remove = await _client.DeleteAsync(
            $"/api/requests/{taskType}/{record.Id}/actions/action-01");
        Assert.True(remove.IsSuccessStatusCode);

        var afterRemove = await _client.GetFromJsonAsync<RequestDetailDto>(
            $"/api/requests/{taskType}/{record.Id}");
        Assert.DoesNotContain(afterRemove!.Actions, a => a.Id == "action-01");
        Assert.Contains(afterRemove.Actions, a => a.Id == "action-02");
    }

    [Fact]
    public async Task ActionAdd_UnknownSkill_400_PostApproval_409()
    {
        var taskType = "W12ActionGuards";
        await _factory.Services.GetRequiredService<SkillVaultSeeder>().SeedDefaultsAsync();
        var record = await ProposedAsync(taskType, "guards");

        var unknown = await _client.PostAsJsonAsync(
            $"/api/requests/{taskType}/{record.Id}/actions",
            new RequestActionCreateDto("does.not.exist", null, null, null));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        var error = await unknown.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("unknown skill", error.GetProperty("error").GetString(),
            StringComparison.Ordinal);

        // Post-approval: every per-action transition conflicts.
        await Requests.ApproveAsync(taskType, record.Id, null);
        var addAfter = await _client.PostAsJsonAsync(
            $"/api/requests/{taskType}/{record.Id}/actions",
            new RequestActionCreateDto("NoAction", "late", null, null));
        Assert.Equal(HttpStatusCode.Conflict, addAfter.StatusCode);

        var removeAfter = await _client.DeleteAsync(
            $"/api/requests/{taskType}/{record.Id}/actions/action-01");
        Assert.Equal(HttpStatusCode.Conflict, removeAfter.StatusCode);

        var selectAfter = await _client.PatchAsJsonAsync(
            $"/api/requests/{taskType}/{record.Id}/actions/action-01/selection",
            new RequestActionSelectionDto(false));
        Assert.Equal(HttpStatusCode.Conflict, selectAfter.StatusCode);
    }

    [Fact]
    public async Task ActionAdd_FieldsAndPayloadTogether_400()
    {
        var taskType = "W12Exclusive";
        await _factory.Services.GetRequiredService<SkillVaultSeeder>().SeedDefaultsAsync();
        var record = await ProposedAsync(taskType, "exclusive");

        var response = await _client.PostAsJsonAsync(
            $"/api/requests/{taskType}/{record.Id}/actions",
            new RequestActionCreateDto("todo.create", "both", "title: raw",
                new Dictionary<string, JsonElement>
                {
                    ["title"] = JsonSerializer.Deserialize<JsonElement>("\"typed\""),
                }));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // -- Phase 8: attachment projection + download -------------------------------------------------------------

    [Fact]
    public async Task Attachment_DetailProjection_AndDownload_WithGuards()
    {
        var taskType = "W12Attachments";
        var record = await ProposedAsync(taskType, "attachments");

        await RequestAttachments.WriteInboundAsync(
            Vault, record.DataPath, "invoice-4711.pdf", new byte[2048], 25, default);
        await Vault.CommitPendingAsync("test: attachment");

        // The detail projects the folder (request-relative paths, §9).
        var detail = await _client.GetFromJsonAsync<RequestDetailDto>(
            $"/api/requests/{taskType}/{record.Id}");
        var attachment = Assert.Single(detail!.Attachments!);
        Assert.Equal("invoice-4711.pdf", attachment.Name);
        Assert.Equal("attachments/invoice-4711.pdf", attachment.Path);
        Assert.Equal(2048, attachment.SizeBytes);
        Assert.Equal("application/pdf", attachment.MimeType);
        Assert.Equal("file", attachment.Kind);
        Assert.False(attachment.Skipped);

        // Download — bytes + Content-Disposition + guessed MIME.
        var download = await _client.GetAsync(
            $"/api/requests/{taskType}/{record.Id}/attachments/invoice-4711.pdf");
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("application/pdf", download.Content.Headers.ContentType?.MediaType);
        Assert.Contains("invoice-4711.pdf",
            download.Content.Headers.ContentDisposition?.FileName ?? "", StringComparison.Ordinal);
        Assert.Equal(2048, (await download.Content.ReadAsByteArrayAsync()).Length);

        // Hostile names → 400 (traversal is rejected BEFORE any filesystem access).
        var hostile = await _client.GetAsync(
            $"/api/requests/{taskType}/{record.Id}/attachments/..%2Fsecret.txt");
        Assert.Equal(HttpStatusCode.BadRequest, hostile.StatusCode);

        // Unknown file / unknown request → 404.
        var missing = await _client.GetAsync(
            $"/api/requests/{taskType}/{record.Id}/attachments/gone.txt");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        var missingRequest = await _client.GetAsync(
            $"/api/requests/{taskType}/00000/attachments/invoice-4711.pdf");
        Assert.Equal(HttpStatusCode.NotFound, missingRequest.StatusCode);
    }

    // -- Phase 9: the ToDo projection ----------------------------------------------------------------------

    [Fact]
    public async Task TodoProjection_PopulatedForToDoRequests_NullElsewhere()
    {
        var todoTaskType = TaskTypeNames.TodoTaskType; // "ToDo"
        var todo = await CreateAsync(todoTaskType, "a todo request");

        var todoDetail = await _client.GetFromJsonAsync<RequestDetailDto>(
            $"/api/requests/{todoTaskType}/{todo.Id}");
        Assert.NotNull(todoDetail);
        Assert.NotNull(todoDetail!.Todo); // the projection exists for ToDo requests

        var mailsTaskType = "W12TodoNull";
        var mails = await CreateAsync(mailsTaskType, "not a todo");
        var mailsDetail = await _client.GetFromJsonAsync<RequestDetailDto>(
            $"/api/requests/{mailsTaskType}/{mails.Id}");
        Assert.Null(mailsDetail!.Todo); // null for every other task type
    }
}