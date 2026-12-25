using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Todos;

namespace Eva.Tests;

/// <summary>
/// The LEGACY todo application service (§5.5 tab 1) — Wave 5a (§16): the production
/// todo surface is the <c>TodoRequestFacade</c> (covered by <c>TodoFacadeProjectionTests</c>
/// + <c>TodoApiTests</c>); this class stays registered ONLY for the one-shot
/// <c>TodoMigrationService</c> read path, and these tests pin its behavior:
/// validation caps, filters + FTS search, user-owned edit partition, the
/// <c>todo-updated</c> SSE events (created/updated/deleted/completed), the
/// conflict-checked edit under concurrency and the Unit-1b action seam
/// (persist proposals + log outcomes back onto the todo, §6.8).
/// </summary>
public sealed class TodoServiceTests : IDisposable
{
    private readonly TodoTestRig _rig = new();

    public TodoServiceTests()
    {
        _rig.Now = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
    }

    public void Dispose() => _rig.Dispose();

    private Task<TodoRecord> CreateAsync(
        string title = "Test todo", string? body = null, TodoSource? source = null,
        string? project = null, string? due = null) =>
        _rig.LegacyService.CreateAsync(new TodoCreateInput(title, body, source, project, due));

    /// <summary>Drains every <c>todo-updated</c> frame currently queued on the hub.</summary>
    private List<TodoService.TodoUpdatedPayload> DrainEvents()
    {
        var events = new List<TodoService.TodoUpdatedPayload>();
        while (_rigEvents.Reader.TryRead(out var frame))
        {
            using var doc = System.Text.Json.JsonDocument.Parse(frame);
            var payload = doc.RootElement.GetProperty("payload");
            events.Add(new TodoService.TodoUpdatedPayload(
                payload.GetProperty("action").GetString()!,
                payload.GetProperty("id").GetString()!));
        }
        return events;
    }

    private System.Threading.Channels.Channel<string> _rigEvents = null!;

    private void SubscribeEvents()
    {
        _rigEvents = _rig.Hub.Subscribe();
    }

    // -- create: validation ------------------------------------------------------------------------

    [Fact]
    public async Task Create_RequiresTitle()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => CreateAsync(""));
        await Assert.ThrowsAsync<ArgumentException>(() => CreateAsync("   "));
    }

    [Theory]
    [InlineData("title", TodoLimits.MaxTitleLength + 1)]
    [InlineData("body", TodoLimits.MaxBodyLength + 1)]
    [InlineData("project", TodoLimits.MaxProjectLength + 1)]
    public async Task Create_RejectsOverLimitFields(string field, int length)
    {
        var oversized = new string('x', length);
        var input = field switch
        {
            "title" => new TodoCreateInput(oversized),
            "body" => new TodoCreateInput("ok", Body: oversized),
            _ => new TodoCreateInput("ok", Project: oversized),
        };
        await Assert.ThrowsAsync<ArgumentException>(() => _rig.LegacyService.CreateAsync(input));
    }

    [Fact]
    public async Task Create_RejectsInvalidDueAndAttachment()
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => CreateAsync(due: "not-a-date"));
        // (raw source strings are parsed at the API boundary — verified in TodoApiTests.)
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _rig.LegacyService.CreateAsync(new TodoCreateInput("ok",
                Attachment: new TodoAttachment("", null, 0, null))));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _rig.LegacyService.CreateAsync(new TodoCreateInput("ok",
                Attachment: new TodoAttachment("image", null, -1, null))));
    }

    [Fact]
    public async Task Create_DefaultsSourceManual_StatusOpen_PublishesCreated()
    {
        SubscribeEvents();
        var record = await CreateAsync();

        Assert.Equal(TodoSource.Manual, record.Source);
        Assert.Equal(TodoStatus.Open, record.Status);
        Assert.Equal(_rig.Now, record.CreatedAt);
        Assert.Empty(record.Actions);

        var events = DrainEvents();
        var evt = Assert.Single(events);
        Assert.Equal("created", evt.Action);
        Assert.Equal(record.Id, evt.Id);
    }

    // -- patch: user-owned partition + clear semantics ----------------------------------------------

    [Fact]
    public async Task Patch_UpdatesUserFields_PreservesEvaFields()
    {
        var created = await CreateAsync(
            title: "Original", body: "notes", source: TodoSource.Worklog,
            project: "Eva", due: "2026-12-25");
        await CreateAsync(); // unrelated todo — must not be touched

        var updated = await _rig.LegacyService.PatchAsync(created.Id, new TodoPatchInput(
            Title: "Renamed", Body: "new notes", Due: "2026-12-31", Project: "Other"));

        Assert.NotNull(updated);
        Assert.Equal("Renamed", updated!.Title);
        Assert.Equal("new notes", updated.Body);
        Assert.Equal("2026-12-31", updated.Due);
        Assert.Equal("Other", updated.Project);
        // Eva-owned fields are preserved (§6.7 user-owned partition).
        Assert.Equal(TodoSource.Worklog, updated.Source);
        Assert.Equal(created.CreatedAt, updated.CreatedAt);
        Assert.Equal(TodoStatus.Open, updated.Status);
        Assert.Equal(_rig.Now, updated.UpdatedAt); // clock is pinned — still "now"

        // …and the durable file agrees.
        var path = (await _rig.Repository.GetAsync(created.Id))!.VaultPath!;
        var parsed = TodoVaultService.Parse(
            await File.ReadAllTextAsync(_rig.Vault.Resolve(path)), "stem");
        Assert.Equal("Renamed", parsed.Title);
        Assert.Equal("Other", parsed.Project);
    }

    [Fact]
    public async Task Patch_EmptyStrings_ClearBodyDueProject()
    {
        var created = await CreateAsync(body: "notes", due: "2026-12-25", project: "Eva");

        var updated = await _rig.LegacyService.PatchAsync(created.Id, new TodoPatchInput(
            Body: "", Due: "", Project: "  "));

        Assert.Null(updated!.Body);
        Assert.Null(updated.Due);
        Assert.Null(updated.Project);
    }

    [Fact]
    public async Task Patch_StatusFlipToDone_PublishesCompleted_OtherwiseUpdated()
    {
        SubscribeEvents();
        var created = await CreateAsync();
        DrainEvents(); // discard the "created" frame

        var done = await _rig.LegacyService.PatchAsync(created.Id, new TodoPatchInput(Status: TodoStatus.Done));
        Assert.Equal(TodoStatus.Done, done!.Status);
        Assert.Equal("completed", Assert.Single(DrainEvents()).Action);

        var reopened = await _rig.LegacyService.PatchAsync(created.Id, new TodoPatchInput(Status: TodoStatus.Open));
        Assert.Equal(TodoStatus.Open, reopened!.Status);
        Assert.Equal("updated", Assert.Single(DrainEvents()).Action); // not "completed" again
    }

    [Fact]
    public async Task Patch_RejectsInvalidInput()
    {
        var created = await CreateAsync();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _rig.LegacyService.PatchAsync(created.Id, new TodoPatchInput(Title: "  ")));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _rig.LegacyService.PatchAsync(created.Id, new TodoPatchInput(Body: new string('x', TodoLimits.MaxBodyLength + 1))));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _rig.LegacyService.PatchAsync(created.Id, new TodoPatchInput(Due: "yesterday")));
    }

    [Fact]
    public async Task Patch_UnknownTodo_ReturnsNull()
    {
        Assert.Null(await _rig.LegacyService.PatchAsync("ghost", new TodoPatchInput(Title: "x")));
    }

    [Fact]
    public async Task Patch_ConcurrentRmw_BothChangesLand_NoClobber()
    {
        // Two concurrent user edits (the lead's conflict test): the service gate
        // serializes them, the second re-reads the first's result — both changes land,
        // the file stays intact (no lost update, no corruption).
        var created = await CreateAsync(title: "Original", body: "notes");

        var titlePatch = _rig.LegacyService.PatchAsync(created.Id, new TodoPatchInput(Title: "From A"));
        var bodyPatch = _rig.LegacyService.PatchAsync(created.Id, new TodoPatchInput(Body: "From B"));
        var results = await Task.WhenAll(titlePatch, bodyPatch);

        Assert.All(results, r => Assert.NotNull(r));

        // The converged state (order-independent) holds BOTH changes …
        var final = await _rig.LegacyService.GetAsync(created.Id);
        Assert.Equal("From A", final!.Title);
        Assert.Equal("From B", final.Body);

        // … and so does the durable file, exactly once.
        var path = (await _rig.Repository.GetAsync(created.Id))!.VaultPath!;
        var text = await File.ReadAllTextAsync(_rig.Vault.Resolve(path));
        var parsed = TodoVaultService.Parse(text, "stem");
        Assert.Equal("From A", parsed.Title);
        Assert.Equal("From B", parsed.Body);
        Assert.Single(Directory.GetFiles(Path.Combine(_rig.Vault.RootPath, "todos"), "*.md"));
    }

    // -- delete --------------------------------------------------------------------------------------

    [Fact]
    public async Task Delete_RemovesEverywhere_PublishesDeleted_UnknownReturnsFalse()
    {
        SubscribeEvents();
        var created = await CreateAsync();
        DrainEvents();

        Assert.True(await _rig.LegacyService.DeleteAsync(created.Id));
        Assert.Null(await _rig.Repository.GetAsync(created.Id));
        Assert.Equal("deleted", Assert.Single(DrainEvents()).Action);

        Assert.False(await _rig.LegacyService.DeleteAsync(created.Id)); // second delete: 404 territory
    }

    // -- list: filters + FTS -------------------------------------------------------------------------

    [Fact]
    public async Task List_Filters_ByStatusSourceProject()
    {
        await CreateAsync(title: "A", project: "Eva");
        await CreateAsync(title: "B", source: TodoSource.Voice, project: "Other");
        await CreateAsync(title: "C", source: TodoSource.Screenshot);
        var done = await CreateAsync(title: "D");
        await _rig.LegacyService.PatchAsync(done.Id, new TodoPatchInput(Status: TodoStatus.Done));

        var open = await _rig.LegacyService.ListAsync("open", null, null, null);
        Assert.Equal(3, open.Count);
        Assert.DoesNotContain(open, t => t.Id == done.Id);

        var voice = await _rig.LegacyService.ListAsync(null, "voice", null, null);
        Assert.Equal("B", Assert.Single(voice).Title);

        var eva = await _rig.LegacyService.ListAsync(null, null, "Eva", null);
        Assert.Equal("A", Assert.Single(eva).Title);

        var combined = await _rig.LegacyService.ListAsync("open", "voice", "Other", null);
        Assert.Equal("B", Assert.Single(combined).Title);
    }

    [Fact]
    public async Task List_NewestFirst()
    {
        await CreateAsync(title: "older");
        _rig.Now = _rig.Now.AddMinutes(1);
        await CreateAsync(title: "newer");

        var list = await _rig.LegacyService.ListAsync(null, null, null, null);
        Assert.Equal(["newer", "older"], list.Select(t => t.Title).ToList());
    }

    [Fact]
    public async Task List_FtsQuery_CombinesWithStatusSourceProjectFilters()
    {
        // The FTS path applies the other filters in memory (rank-ordered, limit-bounded
        // result set) — q + status must not contradict each other.
        await CreateAsync(title: "needful migration", body: "body one");                       // open/manual
        await CreateAsync(title: "needful migration", body: "body two", source: TodoSource.Voice); // open/voice
        var done = await CreateAsync(title: "needful migration", body: "body three");
        await _rig.LegacyService.PatchAsync(done.Id, new TodoPatchInput(Status: TodoStatus.Done));

        var open = await _rig.LegacyService.ListAsync("open", null, null, "migration");
        Assert.Equal(2, open.Count);

        var voiceOpen = await _rig.LegacyService.ListAsync("open", "voice", null, "migration");
        Assert.Equal("body two", Assert.Single(voiceOpen).Body);

        var doneVoice = await _rig.LegacyService.ListAsync("done", "voice", null, "migration");
        Assert.Empty(doneVoice); // the done one is manual, not voice
    }

    [Fact]
    public async Task List_FtsQuery_SearchesTitleAndBody()
    {
        await CreateAsync(title: "Database migration", body: "tighten the schema");
        await CreateAsync(title: "Unrelated meeting", body: "roadmap planning");

        var hits = await _rig.LegacyService.ListAsync(null, null, null, "migration");
        Assert.Equal("Database migration", Assert.Single(hits).Title);

        var bodyHits = await _rig.LegacyService.ListAsync(null, null, null, "schema");
        Assert.Equal("Database migration", Assert.Single(bodyHits).Title);

        var none = await _rig.LegacyService.ListAsync(null, null, null, "zzzz");
        Assert.Empty(none);
    }

    // -- get: cache-miss fallback -----------------------------------------------------------------------

    [Fact]
    public async Task Get_CacheMiss_FallsBackToVaultScan()
    {
        var created = await CreateAsync(title: "Orphaned");
        await _rig.Repository.DeleteAsync(created.Id); // simulate a lost mirror row

        var record = await _rig.LegacyService.GetAsync(created.Id);
        Assert.NotNull(record);
        Assert.Equal("Orphaned", record!.Title);
        Assert.NotNull(await _rig.Repository.GetAsync(created.Id)); // self-healed
    }

    [Fact]
    public async Task Get_UnknownId_ReturnsNull()
    {
        Assert.Null(await _rig.LegacyService.GetAsync("ghost"));
    }

    // -- action seam (Unit 1b boundary) ------------------------------------------------------------------

    [Fact]
    public async Task AddAction_AppendsPendingAction_RoundTripsThroughVault()
    {
        SubscribeEvents();
        var created = await CreateAsync();
        DrainEvents();

        var updated = await _rig.LegacyService.AddActionAsync(created.Id, new NewTodoAction(
            "jira.create_issue", "Create Jira ticket", "Draft body", "context EVT-123", "conv-1"));

        Assert.NotNull(updated);
        var action = Assert.Single(updated!.Actions);
        Assert.Equal("jira.create_issue", action.HandlerId);
        Assert.Equal(TodoActionStatus.Pending, action.Status);
        Assert.Equal("conv-1", action.ConversationId);
        Assert.Equal("updated", Assert.Single(DrainEvents()).Action);

        // Durable round-trip: the actions list lives in the frontmatter …
        var path = (await _rig.Repository.GetAsync(created.Id))!.VaultPath!;
        var text = await File.ReadAllTextAsync(_rig.Vault.Resolve(path));
        var parsed = TodoVaultService.Parse(text, "stem");
        Assert.Equal(action.Id, Assert.Single(parsed.Actions).Id);

        // …and in the cache mirror.
        var actionRow = Assert.Single(await _rig.Repository.GetActionsAsync(created.Id));
        Assert.Equal(action.Id, actionRow.Id);
        Assert.Equal("jira.create_issue", actionRow.HandlerId);
    }

    // -- legacy action outcomes through the PRODUCTION surface (review MAJOR-1) -------------------
    //
    // The first Wave 5a shape returned null unconditionally from the facade's legacy
    // outcome methods — but production ITodoService IS the facade and the legacy
    // consumers inject it (ActionExecutionService, the reminder sweep). The migration
    // is kill-switchable / per-todo-isolated, so failed/skipped todos keep their
    // todos/ file AND cache rows — an unbooked outcome left the action PENDING
    // forever: repeatable side effects on re-execute (the status gate never tripped)
    // and due reminders re-firing every tick + a "todo vanished" warning forever.
    // The fix: the facade routes both outcome methods to the legacy store's durable
    // RMW. These tests replaced the old LegacyService-driven pair (false confidence:
    // they passed against the legacy service while the production surface dropped
    // every outcome).

    [Fact]
    public async Task SetActionOutcome_LegacyTodo_ViaFacade_LogsOutcome_StampsExecutedAt()
    {
        var created = await CreateAsync(); // LEGACY todo — the migration-failed state
        var withAction = await _rig.LegacyService.AddActionAsync(created.Id, new NewTodoAction("todo.create"));
        var actionId = Assert.Single(withAction!.Actions).Id;

        // The FACADE (the production ITodoService) — not the legacy service.
        var updated = await _rig.Service.SetActionOutcomeAsync(
            created.Id, actionId, TodoActionStatus.Executed, "Ticket EVT-9 created", null);

        Assert.NotNull(updated);
        var action = Assert.Single(updated!.Actions);
        Assert.Equal(TodoActionStatus.Executed, action.Status);
        Assert.Equal("Ticket EVT-9 created", action.OutcomeText);
        Assert.NotNull(action.ExecutedAt);

        // Durable: the legacy file carries the outcome (the vault is the source)…
        var path = (await _rig.Repository.GetAsync(created.Id))!.VaultPath!;
        var parsed = TodoVaultService.Parse(
            await File.ReadAllTextAsync(_rig.Vault.Resolve(path)), "stem");
        Assert.Equal(TodoActionStatus.Executed, Assert.Single(parsed.Actions).Status);
        Assert.Equal("Ticket EVT-9 created", Assert.Single(parsed.Actions).OutcomeText);

        // …and so does the cache mirror.
        var row = Assert.Single(await _rig.Repository.GetActionsAsync(created.Id));
        Assert.Equal("executed", row.Status);

        // Failed actions stamp an execution time + error; rejected ones do not execute.
        var failed = await _rig.Service.SetActionOutcomeAsync(
            created.Id, actionId, TodoActionStatus.Failed, null, "JIRA unreachable");
        Assert.Equal(TodoActionStatus.Failed, Assert.Single(failed!.Actions).Status);
        Assert.NotNull(Assert.Single(failed.Actions).ExecutedAt);

        var rejected = await _rig.Service.SetActionOutcomeAsync(
            created.Id, actionId, TodoActionStatus.Rejected, null, null);
        Assert.Equal(TodoActionStatus.Rejected, Assert.Single(rejected!.Actions).Status);
        Assert.Null(Assert.Single(rejected.Actions).ExecutedAt);
    }

    [Fact]
    public async Task SetActionOutcome_LegacyUnknownTodoOrAction_ViaFacade_ReturnsNull()
    {
        var created = await CreateAsync();
        Assert.Null(await _rig.Service.SetActionOutcomeAsync("ghost", "a1", TodoActionStatus.Executed, null, null));
        Assert.Null(await _rig.Service.SetActionOutcomeAsync(created.Id, "no-such-action", TodoActionStatus.Executed, null, null));
    }

    [Fact]
    public async Task SetActionOutcomesBatch_LegacyTodo_ViaFacade_BooksOnce_UnknownReturnsNull()
    {
        var created = await CreateAsync();
        var withAction = await _rig.LegacyService.AddActionAsync(created.Id, new NewTodoAction("todo.create"));
        var actionId = Assert.Single(withAction!.Actions).Id;

        var updated = await _rig.Service.SetActionOutcomesBatchAsync(created.Id,
            [new ActionOutcomeUpdate(actionId, TodoActionStatus.Executed, "Reminder due: X", null)], default);

        Assert.NotNull(updated);
        Assert.Equal(TodoActionStatus.Executed, Assert.Single(updated!.Actions).Status);

        // Unknown todo → null (the reminder sweep's "vanished mid-sweep" branch).
        Assert.Null(await _rig.Service.SetActionOutcomesBatchAsync("ghost",
            [new ActionOutcomeUpdate(actionId, TodoActionStatus.Executed, null, null)], default));
    }

    [Fact]
    public async Task ActionExecutionService_FacadeWired_OutcomeBooksExactlyOnce_ReExecuteConflicts()
    {
        // The production wiring (Program.cs): ActionExecutionService injects the
        // FACADE — the legacy cache lookup finds the action, the handler runs, and
        // the outcome books through the facade's legacy writer (not a no-op).
        var created = await CreateAsync();
        var withAction = await _rig.LegacyService.AddActionAsync(created.Id, new NewTodoAction(
            ActionHandlerIds.TextCopy, Title: "Copy it",
            Context: TodoActionContext.Serialize(
                new Dictionary<string, string> { ["text"] = "the text" })));
        var actionId = Assert.Single(withAction!.Actions).Id;

        var execution = new ActionExecutionService(_rig.Repository, _rig.Service, _rig.Registry);
        SubscribeEvents();

        var first = await execution.ExecuteAsync(actionId);
        Assert.Equal(ActionExecutionStatus.Completed, first.Status);
        Assert.True(first.Success);
        Assert.Equal(["the text"], _rig.Clipboard.Copied); // the handler ran exactly once

        // The outcome BOOKED: cache row + durable file (before MAJOR-1 both stayed
        // pending — the action was re-executable forever).
        var row = Assert.Single(await _rig.Repository.GetActionsAsync(created.Id));
        Assert.Equal("executed", row.Status);
        Assert.NotNull(row.ExecutedAt);
        var path = (await _rig.Repository.GetAsync(created.Id))!.VaultPath!;
        var parsed = TodoVaultService.Parse(
            await File.ReadAllTextAsync(_rig.Vault.Resolve(path)), "stem");
        Assert.Equal(TodoActionStatus.Executed, Assert.Single(parsed.Actions).Status);
        Assert.Equal("Copied to clipboard", Assert.Single(parsed.Actions).OutcomeText);

        // The todo-updated SSE event fired (legacy wire parity).
        Assert.Contains(DrainEvents(), e => e.Action == "updated" && e.Id == created.Id);

        // RE-EXECUTE: the status gate (ActionExecutionService) now trips — the booked
        // outcome makes the action non-pending, so no repeatable side effect.
        var second = await execution.ExecuteAsync(actionId);
        Assert.Equal(ActionExecutionStatus.Conflict, second.Status);
        Assert.Equal(["the text"], _rig.Clipboard.Copied); // still exactly one execution
    }

    [Fact]
    public async Task AddAction_EnforcesPerTodoCap()
    {
        // Seed a todo that is already at the cap in ONE durable write (100 sequential
        // AddActionAsync calls would be 100 git commits — the cap is what's under test,
        // not the write throughput).
        var full = new List<TodoActionRecord>();
        for (var i = 0; i < TodoLimits.MaxActionsPerTodo; i++)
        {
            full.Add(new TodoActionRecord(
                $"cap-{i}", "text.copy", null, null, null,
                TodoActionStatus.Pending, _rig.Now, null, null, null, null));
        }
        var id = Guid.NewGuid().ToString("N");
        var created = await _rig.VaultService.CreateAsync(new TodoRecord(
            id, "Capped", null, TodoStatus.Open, null,
            TodoSource.Manual, null, _rig.Now, _rig.Now, null, full));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            _rig.LegacyService.AddActionAsync(id, new NewTodoAction("text.copy")));
    }

    [Fact]
    public async Task AddAction_UnknownTodo_ReturnsNull()
    {
        Assert.Null(await _rig.LegacyService.AddActionAsync("ghost", new NewTodoAction("text.copy")));
    }
}