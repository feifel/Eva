using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Eva.Backend.Api;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Todos;
using Microsoft.Extensions.DependencyInjection;

namespace Eva.Tests;

/// <summary>
/// The todo API surface through the real host (shared hermetic <see cref="EvaApiFactory"/>,
/// collection "eva-api"): quick-add, filters (open/done, source, project) + FTS5
/// search, user edit, delete and the <c>todo-updated</c> SSE event (§5.5 tab 1, §6.7).
/// The host is shared with other collection members — every assertion is id-scoped.
/// </summary>
[Collection("eva-api")]
public sealed class TodoApiTests : IDisposable
{
    private readonly HttpClient _client;
    private readonly EvaApiFactory _factory;

    public TodoApiTests(EvaApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    public void Dispose() { }

    private ITodoService Todos => _factory.Services.GetRequiredService<ITodoService>();
    private TodoRepository Repository => _factory.Services.GetRequiredService<TodoRepository>();
    private VaultStore Vault => _factory.Services.GetRequiredService<VaultStore>();

    /// <summary>Reads SSE frames until a <c>request-updated</c> frame for
    /// <paramref name="id"/> carrying <paramref name="expectedKind"/> arrives
    /// (bounded). Wave 5a (§16): the todo surface publishes through the request
    /// pipeline, so the event is <c>request-updated</c> with the pipeline's kind
    /// (created/updated/rejected) — the legacy <c>todo-updated</c> action names are
    /// gone. Other kinds on the same todo (e.g. the quick-add proposal attachment's
    /// <c>proposed</c>) may legitimately share the stream and are skipped.</summary>
    private static async Task<JsonElement> WaitForTodoEventAsync(
        System.Threading.Channels.Channel<string> channel, string id, string expectedKind, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            while (channel.Reader.TryRead(out var frame))
            {
                using var doc = JsonDocument.Parse(frame);
                if (doc.RootElement.GetProperty("type").GetString() == "request-updated" &&
                    doc.RootElement.GetProperty("payload").GetProperty("id").GetString() == id &&
                    doc.RootElement.GetProperty("payload").GetProperty("kind").GetString() == expectedKind)
                    return doc.RootElement.Clone();
            }
            await Task.Delay(25);
        }
        throw new TimeoutException(
            $"no '{expectedKind}' request-updated frame for '{id}' within {timeout.TotalSeconds:0.#} s");
    }

    private async Task<TodoDto> CreateViaApiAsync(object payload)
    {
        var response = await _client.PostAsJsonAsync("/api/todos", payload);
        response.EnsureSuccessStatusCode();
        var dto = await response.Content.ReadFromJsonAsync<TodoDto>();
        Assert.NotNull(dto);
        return dto!;
    }

    // -- quick-add (§5.5) -----------------------------------------------------------------------------

    [Fact]
    public async Task PostTodo_QuickAdd_Returns201_LocationAndDto_DurableFileCommitted()
    {
        var baseline = await Vault.Git.CommitCountAsync();
        var due = "2026-12-2" + Random.Shared.Next(0, 9).ToString(); // any valid date

        var response = await _client.PostAsJsonAsync("/api/todos", new
        {
            title = "Quick add from the API test",
            body = "With notes.",
            source = "voice",
            project = "Eva",
            due,
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var dto = await response.Content.ReadFromJsonAsync<TodoDto>();
        Assert.NotNull(dto);
        Assert.Equal("/api/todos/" + dto!.Id, response.Headers.Location?.ToString());
        Assert.Equal("Quick add from the API test", dto.Title);
        Assert.Equal("open", dto.Status);
        Assert.Equal("voice", dto.Source);
        Assert.Equal("Eva", dto.Project);
        Assert.Equal(due, dto.Due);

        // §5.5: "every todo shows at least one AI-proposed next action" — Wave 5a:
        // the proposal is the todo's OWN ToDo request action (no TodoFollowUp anymore).
        // The todo carries a due date, so the mock proposes the reminder (09:00 UTC on
        // the due date).
        var proposal = Assert.Single(dto.Actions);
        Assert.Equal("todo.schedule_reminder", proposal.HandlerId);
        Assert.StartsWith("Mock:", proposal.Title, StringComparison.Ordinal);
        Assert.Equal("pending", proposal.Status);
        Assert.Contains("dueAt", proposal.Context ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains(due + "T09:00:00", proposal.Context ?? string.Empty, StringComparison.Ordinal);

        // Durable: one commit for the ToDo request creation + one for the
        // requested → proposed transition (action file + pointer move, ONE commit).
        Assert.Equal(baseline + 2, await Vault.Git.CommitCountAsync());

        // The todo IS the request — the cache mirror is the requests table and the
        // durable form is the request data folder.
        var requests = _factory.Services.GetRequiredService<RequestPipelineService>();
        var detail = await requests.GetAsync(TodoRequestFacade.TaskType, dto.Id);
        Assert.NotNull(detail);
        Assert.Equal(RequestStatus.Proposed, detail!.Request.Status);
        var detailAction = Assert.Single(detail.Actions);
        Assert.Equal("todo.schedule_reminder", detailAction.Skill);
        Assert.Equal(RequestActionStatus.Proposed, detailAction.Status);
        Assert.Contains("dueAt", detailAction.Payload ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains(due + "T09:00:00", detailAction.Payload ?? string.Empty, StringComparison.Ordinal);

        var row = await _factory.Services.GetRequiredService<RequestRepository>()
            .GetAsync(TodoRequestFacade.TaskType, dto.Id);
        Assert.NotNull(row);
        Assert.True(Directory.Exists(Vault.Resolve(row!.Path)));
    }

    [Fact]
    public async Task TodoAction_ApprovedInPipeline_WireStatusApproved_NotPending()
    {
        // m1 (Wave-5b code review): an action approved in the pipeline (stage 03,
        // executor has not booked the outcome yet) must ride as "approved" on the
        // /api/todos wire — NOT as executable "pending". The ToDo band renders it
        // without the "Do it" button (the direct-execute seam 409s on approved
        // actions — RequestActionExecutionService executes Proposed only).
        var todo = await CreateViaApiAsync(new { title = "Approved wire check", due = "2027-06-01" });

        // The quick-add guarantee attached the reminder proposal (pending).
        var proposal = Assert.Single(todo.Actions);
        Assert.Equal("pending", proposal.Status);

        var requests = _factory.Services.GetRequiredService<RequestPipelineService>();
        var approved = await requests.ApproveAsync(TodoRequestFacade.TaskType, todo.Id, null);
        Assert.Equal(RequestStatus.Approved, approved.Status);

        // GET /api/todos/{id} — the wire status is "approved".
        var dto = await _client.GetFromJsonAsync<TodoDto>($"/api/todos/{todo.Id}");
        Assert.NotNull(dto);
        var action = Assert.Single(dto!.Actions);
        Assert.Equal("approved", action.Status);
    }

    [Theory]
    [InlineData("""{"body":"no title here"}""")]
    [InlineData("""{"title":"   "}""")]
    public async Task PostTodo_MissingTitle_Returns400(string json)
    {
        var response = await _client.PostAsync("/api/todos",
            new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task PostTodo_OverLimitFields_Return400()
    {
        var oversizedTitle = await _client.PostAsJsonAsync("/api/todos",
            new { title = new string('x', TodoLimits.MaxTitleLength + 1) });
        Assert.Equal(HttpStatusCode.BadRequest, oversizedTitle.StatusCode);

        var oversizedBody = await _client.PostAsJsonAsync("/api/todos",
            new { title = "ok", body = new string('x', TodoLimits.MaxBodyLength + 1) });
        Assert.Equal(HttpStatusCode.BadRequest, oversizedBody.StatusCode);
    }

    [Fact]
    public async Task PostTodo_InvalidSourceOrDue_Returns400()
    {
        var badSource = await _client.PostAsJsonAsync("/api/todos",
            new { title = "ok", source = "telepathy" });
        Assert.Equal(HttpStatusCode.BadRequest, badSource.StatusCode);

        var badDue = await _client.PostAsJsonAsync("/api/todos",
            new { title = "ok", due = "someday" });
        Assert.Equal(HttpStatusCode.BadRequest, badDue.StatusCode);
    }

    [Fact]
    public async Task PostTodo_AttachmentMetadata_RoundTrips()
    {
        // §6.1: attachment METADATA only — kind/mime/size/name, never bytes.
        var dto = await CreateViaApiAsync(new
        {
            title = "Screenshot todo",
            attachment = new { kind = "image", mimeType = "image/png", sizeBytes = 12345, name = "shot.png" },
        });

        Assert.NotNull(dto!.Attachment);
        Assert.Equal("image", dto.Attachment!.Kind);
        Assert.Equal("image/png", dto.Attachment.MimeType);
        Assert.Equal(12345, dto.Attachment.SizeBytes);
        Assert.Equal("shot.png", dto.Attachment.Name);

        var fetched = await _client.GetFromJsonAsync<TodoDto>($"/api/todos/{dto.Id}");
        Assert.Equal(dto.Attachment, fetched!.Attachment);
    }

    // -- list + filters (§5.5 tab 1) ---------------------------------------------------------------------

    [Fact]
    public async Task GetTodos_Filters_ByStatusSourceProject()
    {
        var a = await CreateViaApiAsync(new { title = "api-filter-a", project = "FilterProject", source = "manual" });
        var b = await CreateViaApiAsync(new { title = "api-filter-b", project = "OtherProject", source = "template" });
        await _client.PatchAsJsonAsync($"/api/todos/{b.Id}", new { status = "done" });

        var open = await _client.GetFromJsonAsync<List<TodoDto>>("/api/todos?status=open");
        Assert.NotNull(open);
        Assert.Contains(open!, t => t.Id == a.Id);
        Assert.DoesNotContain(open!, t => t.Id == b.Id); // b is done

        var templates = await _client.GetFromJsonAsync<List<TodoDto>>("/api/todos?source=template");
        Assert.NotNull(templates);
        Assert.Contains(templates!, t => t.Id == b.Id);
        Assert.DoesNotContain(templates!, t => t.Id == a.Id);

        var byProject = await _client.GetFromJsonAsync<List<TodoDto>>("/api/todos?project=FilterProject");
        Assert.NotNull(byProject);
        Assert.Contains(byProject!, t => t.Id == a.Id);
        Assert.DoesNotContain(byProject!, t => t.Id == b.Id);
    }

    [Fact]
    public async Task GetTodos_EmptyFilterParams_AreTreatedAsAbsent_Not400()
    {
        // Phase-4 rule: the Blazor client sends empty params for unset filters —
        // empty/whitespace must mean "unfiltered", never 400 and never an empty set.
        var created = await CreateViaApiAsync(new { title = "api-empty-params-todo" });

        var response = await _client.GetAsync("/api/todos?status=&source=&project=&q=");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var all = await response.Content.ReadFromJsonAsync<List<TodoDto>>();
        Assert.Contains(all!, t => t.Id == created.Id); // unfiltered — the todo is still there

        var ws = await _client.GetAsync("/api/todos?status=%20&source=%20&q=%20");
        Assert.Equal(HttpStatusCode.OK, ws.StatusCode);
        var wsAll = await ws.Content.ReadFromJsonAsync<List<TodoDto>>();
        Assert.Contains(wsAll!, t => t.Id == created.Id);
    }

    [Fact]
    public async Task GetTodos_InvalidFilterValues_Return400()
    {
        var badStatus = await _client.GetAsync("/api/todos?status=maybe");
        Assert.Equal(HttpStatusCode.BadRequest, badStatus.StatusCode);

        var badSource = await _client.GetAsync("/api/todos?source=telepathy");
        Assert.Equal(HttpStatusCode.BadRequest, badSource.StatusCode);
    }

    [Fact]
    public async Task GetTodos_Q_SearchesTitleAndBody_IsSyntaxSafe()
    {
        var dto = await CreateViaApiAsync(new { title = "api-fts-needlework", body = "unique body keyword zrxq" });

        var byTitle = await _client.GetFromJsonAsync<List<TodoDto>>("/api/todos?q=needlework");
        Assert.Contains(byTitle!, t => t.Id == dto.Id);

        var byBody = await _client.GetFromJsonAsync<List<TodoDto>>("/api/todos?q=zrxq");
        Assert.Contains(byBody!, t => t.Id == dto.Id);

        // FTS syntax characters are sanitized away (never a 500); nothing usable → [].
        var syntax = await _client.GetAsync("/api/todos?q=%22%20AND%20NEAR(%20");
        Assert.Equal(HttpStatusCode.OK, syntax.StatusCode);
        var parsed = await syntax.Content.ReadFromJsonAsync<List<TodoDto>>();
        Assert.Empty(parsed!);
    }

    // -- read one / patch / delete ------------------------------------------------------------------------

    [Fact]
    public async Task GetTodo_UnknownId_Returns404WithErrorShape()
    {
        var response = await _client.GetAsync("/api/todos/does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("does-not-exist", error.GetProperty("error").GetString()!);
    }

    [Fact]
    public async Task PatchTodo_UpdatesUserFields_PreservesEvaFields()
    {
        var created = await CreateViaApiAsync(new { title = "api-patch-original", body = "notes", source = "worklog" });

        var response = await _client.PatchAsJsonAsync($"/api/todos/{created.Id}", new
        {
            title = "api-patch-renamed",
            body = "new notes",
            status = "done",
            project = "Patched",
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var patched = await response.Content.ReadFromJsonAsync<TodoDto>();

        Assert.Equal("api-patch-renamed", patched!.Title);
        Assert.Equal("new notes", patched.Body);
        Assert.Equal("done", patched.Status);
        Assert.Equal("Patched", patched.Project);
        Assert.Equal("worklog", patched.Source); // Eva-owned — preserved

        // Clearing body/due/project with empty strings works too.
        var cleared = await _client.PatchAsJsonAsync($"/api/todos/{created.Id}", new { body = "", project = "" });
        var clearedDto = await cleared.Content.ReadFromJsonAsync<TodoDto>();
        Assert.Null(clearedDto!.Body);
        Assert.Null(clearedDto.Project);
    }

    [Fact]
    public async Task PatchTodo_InvalidOrUnknown_Returns400Or404()
    {
        var created = await CreateViaApiAsync(new { title = "api-patch-validation" });

        var badStatus = await _client.PatchAsJsonAsync($"/api/todos/{created.Id}", new { status = "archived" });
        Assert.Equal(HttpStatusCode.BadRequest, badStatus.StatusCode);

        var oversized = await _client.PatchAsJsonAsync($"/api/todos/{created.Id}",
            new { title = new string('x', TodoLimits.MaxTitleLength + 1) });
        Assert.Equal(HttpStatusCode.BadRequest, oversized.StatusCode);

        var unknown = await _client.PatchAsJsonAsync("/api/todos/does-not-exist", new { title = "x" });
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task DeleteTodo_RemovesEverywhere_Then404()
    {
        var created = await CreateViaApiAsync(new { title = "api-delete-me" });

        // Wave 5a (§16): the todo IS a ToDo request — the durable form is the request
        // data folder; the cache row lives in the requests mirror.
        var requestRepository = _factory.Services.GetRequiredService<RequestRepository>();
        var row = await requestRepository.GetAsync(TodoRequestFacade.TaskType, created.Id);
        Assert.NotNull(row);
        var dataPath = Vault.Resolve(row!.Path);
        Assert.True(Directory.Exists(dataPath));

        var response = await _client.DeleteAsync($"/api/todos/{created.Id}");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        // DISCARD semantics (§16): the data folder STAYS as the audit record, every
        // pointer is gone, the request is rejected — and the todo surface reports 404.
        Assert.True(Directory.Exists(dataPath));
        var store = _factory.Services.GetRequiredService<RequestVaultStore>();
        Assert.Null(await store.FindPointerAsync(
            TodoRequestFacade.TaskType, created.Id, CancellationToken.None));
        var after = await requestRepository.GetAsync(TodoRequestFacade.TaskType, created.Id);
        Assert.Equal("rejected", after!.Status);
        var gone = await _client.GetAsync($"/api/todos/{created.Id}");
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);    // API
    }

    // -- SSE todo-updated (§5.5: event-driven delivery, no polling) -----------------------------------------

    [Fact]
    public async Task TodoMutation_PublishesTodoUpdatedSseEvent()
    {
        var hub = _factory.Services.GetRequiredService<EvaEventHub>();
        var channel = hub.Subscribe();
        try
        {
            var created = await CreateViaApiAsync(new { title = "api-sse-event" });
            var createdEvent = await WaitForTodoEventAsync(channel, created.Id, "created", TimeSpan.FromSeconds(5));
            Assert.Equal("created", createdEvent.GetProperty("payload").GetProperty("kind").GetString());

            await _client.PatchAsJsonAsync($"/api/todos/{created.Id}", new { status = "done" });
            var completedEvent = await WaitForTodoEventAsync(channel, created.Id, "updated", TimeSpan.FromSeconds(5));
            Assert.Equal("updated", completedEvent.GetProperty("payload").GetProperty("kind").GetString());

            await _client.DeleteAsync($"/api/todos/{created.Id}");
            var deletedEvent = await WaitForTodoEventAsync(channel, created.Id, "rejected", TimeSpan.FromSeconds(5));
            Assert.Equal("rejected", deletedEvent.GetProperty("payload").GetProperty("kind").GetString());
        }
        finally
        {
            hub.Unsubscribe(channel);
        }
    }
}