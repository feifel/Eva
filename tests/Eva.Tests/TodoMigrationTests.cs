using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Todos;

namespace Eva.Tests;

/// <summary>
/// Wave 5a one-shot migration (SPECS.md §16): todos ARE <c>ToDo</c> requests — every
/// durable <c>todos/</c> record becomes a ToDo request and LEAVES <c>todos/</c> for
/// good (consumption semantics). Service-level on <see cref="TodoTestRig"/> (no HTTP,
/// no models): conversion + projection, marker idempotence, marker-loss re-run, the
/// crash-window sourceRef skip, leftover-file retry and the stale-mirror drop.
/// </summary>
public sealed class TodoMigrationTests : IDisposable
{
    private readonly TodoTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private TodoMigrationService Migration() => new(
        new SettingsRepository(_rig.Cache), _rig.Vault, _rig.VaultService,
        _rig.Repository, _rig.Requests, _rig.RequestRepository, _rig.Proposals);

    /// <summary>Remaining durable todo files (the folder itself is deleted when empty).</summary>
    private string[] RemainingTodoFiles()
    {
        var dir = Path.Combine(_rig.Root, "todos");
        return Directory.Exists(dir)
            ? Directory.GetFiles(dir, "*.md", SearchOption.AllDirectories)
            : [];
    }

    [Fact]
    public async Task Migrate_ConvertsTodos_ToToRequests_ProjectsFields_ConsumesThem_AndSetsTheMarker()
    {
        var plain = await _rig.LegacyService.CreateAsync(new TodoCreateInput(
            "Migrate me", "the body", Project: "Eva", Due: "2030-01-15"));
        var withAction = await _rig.LegacyService.CreateAsync(
            new TodoCreateInput("With a pending action"));
        Assert.NotNull(await _rig.LegacyService.AddActionAsync(withAction.Id, new NewTodoAction(
            ActionHandlerIds.TextCopy, Title: "copy the thing",
            Context: TodoActionContext.Serialize(
                new Dictionary<string, string> { ["text"] = "hello" }),
            ConversationId: "conv-42"), default));
        var done = await _rig.LegacyService.CreateAsync(new TodoCreateInput("Finished one",
            Attachment: new TodoAttachment("image", "image/png", 1234, "shot.png")));
        await _rig.LegacyService.PatchAsync(done.Id, new TodoPatchInput { Status = TodoStatus.Done }, default);

        var migration = Migration();
        Assert.False(await migration.IsCompletedAsync());

        var (migrated, allSucceeded) = await migration.MigrateAsync();
        Assert.Equal(3, migrated);
        Assert.True(allSucceeded);
        Assert.True(await migration.IsCompletedAsync()); // the marker is set LAST

        // CONSUMPTION: no todos/ file remains and the legacy mirror is empty.
        Assert.Empty(RemainingTodoFiles());
        Assert.Null(await _rig.Repository.GetAsync(plain.Id));
        Assert.Null(await _rig.LegacyService.GetAsync(plain.Id));

        // The plain todo: subject/body + the todo metadata projection.
        var plainRequest = Assert.Single(await _rig.Requests.ListAsync("ToDo", null, "todo-legacy:" + plain.Id, 0, 50));
        Assert.Equal("Migrate me", plainRequest.Subject);
        var plainDetail = await _rig.Requests.GetAsync("ToDo", plainRequest.Id);
        Assert.NotNull(plainDetail);
        // MINOR-2 (CR f3bf529): an action-less migrated todo rides the INLINE proposal
        // pass — the §5.5 ≥1-proposal guarantee is universal (the proposer scan skips
        // ToDo requests). The stub LLM answers "{}" → the deterministic fallback: due
        // date set → todo.schedule_reminder.
        Assert.Equal(RequestStatus.Proposed, plainDetail!.Request.Status);
        var plainAction = Assert.Single(plainDetail.Actions);
        Assert.Equal(ActionHandlerIds.TodoScheduleReminder, plainAction.Skill);
        Assert.Equal("todo-legacy:" + plain.Id, plainDetail.Request.Source!.Reference);
        Assert.Contains("the body", plainDetail.RequestMarkdown ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal("2030-01-15", plainDetail.Request.TodoDue);
        Assert.Equal("Eva", plainDetail.Request.TodoProject);
        Assert.False(plainDetail.Request.TodoDone);

        // The pending legacy action: born-proposed request, the action rides with its
        // context (incl. the conversation binding) into the flat-YAML payload.
        var actionRequest = Assert.Single(await _rig.Requests.ListAsync("ToDo", null, "todo-legacy:" + withAction.Id, 0, 50));
        var actionDetail = await _rig.Requests.GetAsync("ToDo", actionRequest.Id);
        Assert.NotNull(actionDetail);
        Assert.Equal(RequestStatus.Proposed, actionDetail!.Request.Status);
        var action = Assert.Single(actionDetail.Actions);
        Assert.Equal(ActionHandlerIds.TextCopy, action.Skill);
        Assert.Contains("conv-42", action.Payload ?? string.Empty, StringComparison.Ordinal);

        // The done todo: the verification flag is orthogonal to the request lifecycle
        // (§16) + the attachment METADATA projects onto the request (the bytes never
        // rode the todo file — §6.1).
        var doneRequest = Assert.Single(await _rig.Requests.ListAsync("ToDo", null, "todo-legacy:" + done.Id, 0, 50));
        var doneDetail = await _rig.Requests.GetAsync("ToDo", doneRequest.Id);
        Assert.NotNull(doneDetail);
        Assert.True(doneDetail!.Request.TodoDone);
        // MINOR-2: the done todo is action-less too → the inline pass proposes the
        // no-due-date fallback (text.copy). The done flag stays orthogonal.
        Assert.Equal(RequestStatus.Proposed, doneDetail.Request.Status);
        Assert.Single(doneDetail.Actions);
        Assert.Equal("image", doneDetail.Request.TodoAttachmentKind);
        Assert.Equal("image/png", doneDetail.Request.TodoAttachmentMimeType);
        Assert.Equal(1234L, doneDetail.Request.TodoAttachmentSizeBytes);
        Assert.Equal("shot.png", doneDetail.Request.TodoAttachmentName);

        // The wire surface reads the migrated todos back through the facade.
        var wire = Assert.Single(await _rig.Service.ListAsync(null, null, "Eva", null, default));
        Assert.Equal("Migrate me", wire.Title);
    }

    [Fact]
    public async Task Migrate_IsIdempotent_AndMarkerLossReRunIsANoOp()
    {
        await _rig.LegacyService.CreateAsync(new TodoCreateInput("Only once"));

        var migration = Migration();
        Assert.Equal(1, (await migration.MigrateAsync()).Migrated);

        // Marker-loss re-run: the records already left todos/, so the second pass is
        // a no-op — and it re-sets the marker.
        await new SettingsRepository(_rig.Cache).DeleteAsync(TodoMigrationService.MarkerKey);
        Assert.False(await migration.IsCompletedAsync());

        var (migrated, allSucceeded) = await migration.MigrateAsync();
        Assert.Equal(0, migrated);
        Assert.True(allSucceeded);
        Assert.True(await migration.IsCompletedAsync());

        // No duplicate request: exactly ONE ToDo request in the whole vault.
        Assert.Single(await _rig.Requests.ListAsync("ToDo", null, null, 0, 50));
    }

    [Fact]
    public async Task CrashWindow_RequestAlreadyExists_FileRemains_ConsumesWithoutDuplicating()
    {
        // Simulate an interrupted earlier pass: the request committed (sourceRef =
        // provenance) but the todos/ file deletion did not.
        var todo = await _rig.LegacyService.CreateAsync(new TodoCreateInput("Crash window"));
        await _rig.Requests.CreateAsync(new CreateRequestInput(
            TaskType: "ToDo", Subject: todo.Title, Body: todo.Body, Priority: null,
            ExternalId: "todo-legacy:" + todo.Id, Participants: null,
            Source: new RequestSource(TodoVocabulary.ToWire(todo.Source), "todo-legacy:" + todo.Id, null),
            CreatedAt: todo.CreatedAt));

        var (migrated, allSucceeded) = await Migration().MigrateAsync();
        Assert.Equal(1, migrated); // the leftover file was consumed
        Assert.True(allSucceeded);

        // Still exactly ONE request — the existing one (the sourceRef check skips
        // creation).
        Assert.Single(await _rig.Requests.ListAsync("ToDo", null, null, 0, 50));
        Assert.Empty(RemainingTodoFiles());

        // The heal (MINOR-2 recovery seam): the pre-existing REQUESTED, action-less
        // request got the inline proposal pass on this retry — it is PROPOSED now
        // with the deterministic fallback action (no due date → text.copy). The
        // proposer scan will never do this (it skips ToDo requests), so the heal is
        // the only auto-recovery for a hard-failed proposal pass.
        var single = Assert.Single(await _rig.Requests.ListAsync("ToDo", null, null, 0, 50));
        var healed = await _rig.Requests.GetAsync("ToDo", single.Id);
        Assert.Equal(RequestStatus.Proposed, healed!.Request.Status);
        var act = Assert.Single(healed.Actions);
        Assert.Equal(ActionHandlerIds.TextCopy, act.Skill);
    }

    [Fact]
    public async Task CrashWindow_AlreadyProposed_HealLeavesItAlone_ConsumesTheFile()
    {
        // Crash AFTER the proposal commit but BEFORE the file deletion: the request
        // is already PROPOSED with its legacy actions — the heal must NOT re-propose
        // (no duplicate actions); it only consumes the leftover file.
        var todo = await _rig.LegacyService.CreateAsync(new TodoCreateInput("Half migrated"));
        await _rig.Requests.CreateWithProposalAsync(new CreateRequestInput(
            TaskType: TaskTypeNames.TodoTaskType, Subject: todo.Title, Body: todo.Body,
            Priority: null, ExternalId: "todo-legacy:" + todo.Id, Participants: null,
            Source: new RequestSource(TodoVocabulary.ToWire(todo.Source), "todo-legacy:" + todo.Id, null),
            CreatedAt: todo.CreatedAt),
            [new ProposeActionInput(ActionHandlerIds.TextCopy, "legacy copy")],
            model: "legacy-migration");

        var (migrated, allSucceeded) = await Migration().MigrateAsync();
        Assert.Equal(1, migrated);
        Assert.True(allSucceeded);

        var single = Assert.Single(await _rig.Requests.ListAsync("ToDo", null, null, 0, 50));
        var detail = await _rig.Requests.GetAsync("ToDo", single.Id);
        Assert.Equal(RequestStatus.Proposed, detail!.Request.Status);
        var act = Assert.Single(detail.Actions); // still exactly ONE — no re-proposal
        Assert.Equal(ActionHandlerIds.TextCopy, act.Skill);
        Assert.Empty(RemainingTodoFiles());
    }

    [Fact]
    public async Task CorruptFile_LeftoverBlocksTheMarker_NextStartupRetries()
    {
        await _rig.LegacyService.CreateAsync(new TodoCreateInput("Corrupt one"));
        var file = Assert.Single(RemainingTodoFiles());
        await File.WriteAllTextAsync(file, "not a todo at all — garbage");

        var (migrated, allSucceeded) = await Migration().MigrateAsync();
        // The unreadable todo stays in todos/ (a later run retries it) — the marker is
        // NOT set while ANY leftover file remains.
        Assert.False(allSucceeded);
        Assert.False(await Migration().IsCompletedAsync());
        Assert.NotEmpty(RemainingTodoFiles());
    }

    [Fact]
    public async Task CacheOnlyRow_StaleMirrorDropped_NoRequestCreated()
    {
        var todo = await _rig.LegacyService.CreateAsync(new TodoCreateInput("Stale mirror"));

        // Remove the durable file WITHOUT the cache row (an out-of-band deletion).
        var file = Assert.Single(RemainingTodoFiles());
        File.Delete(file);

        var (migrated, allSucceeded) = await Migration().MigrateAsync();
        Assert.Equal(0, migrated); // nothing to convert — the row was stale
        Assert.True(allSucceeded);
        Assert.True(await Migration().IsCompletedAsync());
        Assert.Null(await _rig.Repository.GetAsync(todo.Id)); // the stale mirror row is dropped
        Assert.Empty(await _rig.Requests.ListAsync("ToDo", null, null, 0, 50));
    }
}