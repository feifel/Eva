using Eva.Backend.Services.Actions;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Todos;

namespace Eva.Tests;

/// <summary>
/// The reminder sweep (§6.8 scheduler, §5.5 reminders): due detection via an
/// INJECTED clock (no sleeps, no wall-clock flakiness), batched durable outcome
/// writes (one commit per todo — N reminders cost N commits, never N×reminders),
/// the <c>notification</c> SSE event and the never-fire guarantees (future dueAt,
/// corrupt context, already-handled actions).
/// </summary>
public sealed class ReminderSchedulerTests : IDisposable
{
    private readonly TodoTestRig _rig = new();

    public ReminderSchedulerTests()
    {
        // Subscribe BEFORE anything fires.
        _channel = _rig.Hub.Subscribe();
    }

    private readonly System.Threading.Channels.Channel<string> _channel;

    public void Dispose() => _rig.Dispose();

    private async Task<string> AttachReminderAsync(string todoTitle, DateTimeOffset dueAt, string? conversationId = null)
    {
        var todo = await _rig.Service.CreateAsync(new TodoCreateInput(todoTitle));
        var updated = await _rig.Service.AddActionAsync(todo.Id, new NewTodoAction(
            ActionHandlerIds.TodoScheduleReminder,
            Title: $"Remind: {todoTitle}",
            Context: TodoActionContext.Serialize(
                new Dictionary<string, string> { ["dueAt"] = dueAt.ToString("O") }),
            ConversationId: conversationId), default);
        return Assert.Single(updated!.Actions).Id;
    }

    private async Task<List<System.Text.Json.JsonElement>> DrainNotificationsAsync()
    {
        var frames = new List<System.Text.Json.JsonElement>();
        while (_channel.Reader.TryRead(out var frame))
        {
            using var doc = System.Text.Json.JsonDocument.Parse(frame);
            if (doc.RootElement.GetProperty("type").GetString() == "notification")
                frames.Add(doc.RootElement.Clone());
        }
        return frames;
    }

    [Fact]
    public async Task Sweep_FiresDueReminder_MarksExecuted_PublishesNotification()
    {
        _rig.Now = DateTimeOffset.UtcNow;
        var dueAt = _rig.Now.AddHours(1);
        var actionId = await AttachReminderAsync("Pay the invoice", dueAt);

        // Not due yet → nothing happens.
        Assert.Equal(0, await _rig.Reminders.SweepOnceAsync());

        // Clock moves past the due time → the sweep fires it.
        _rig.Now = dueAt.AddSeconds(1);
        var fired = await _rig.Reminders.SweepOnceAsync();
        Assert.Equal(1, fired);

        // Durable outcome (Wave 5a): the DIRECT execution seam books the HANDLER's
        // outcome onto the request action ("Reminder set for …") — the scheduler's
        // "Reminder due: …" text rides the notification event (below).
        var todo = (await _rig.Service.ListAsync(null, null, null, null, default))
            .Single(t => t.Actions.Any(a => a.Id == actionId));
        var action = todo.Actions.Single(a => a.Id == actionId);
        Assert.Equal(TodoActionStatus.Executed, action.Status);
        Assert.Contains("Reminder set for", action.OutcomeText, StringComparison.Ordinal);
        Assert.NotNull(action.ExecutedAt);

        // notification SSE event carries the todo + action identity.
        var notification = Assert.Single(await DrainNotificationsAsync());
        var payload = notification.GetProperty("payload");
        Assert.Equal(actionId, payload.GetProperty("actionId").GetString());
        Assert.Equal(todo.Title, payload.GetProperty("todoTitle").GetString());
        Assert.Contains("Reminder due:", payload.GetProperty("text").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sweep_RequestReminders_FiresEachDueAction_WithPerActionCommits()
    {
        _rig.Now = DateTimeOffset.UtcNow;
        var dueAt = _rig.Now.AddHours(1);

        var todo = await _rig.Service.CreateAsync(new TodoCreateInput("Batched reminders"));
        var ids = new List<string>();
        foreach (var note in new[] { "first", "second", "third" })
        {
            var withAction = await _rig.Service.AddActionAsync(todo.Id, new NewTodoAction(
                ActionHandlerIds.TodoScheduleReminder,
                Title: note,
                Context: TodoActionContext.Serialize(
                    new Dictionary<string, string> { ["dueAt"] = dueAt.ToString("O") })), default);
            ids.Add(withAction!.Actions.Single(a => a.Title == note).Id);
        }

        var commitsBefore = await _rig.Vault.Git.CommitCountAsync();

        _rig.Now = dueAt.AddSeconds(1);
        Assert.Equal(3, await _rig.Reminders.SweepOnceAsync());

        // Wave 5a deviation (documented, §16): request actions are booked PER ACTION
        // (the direct execution seam's one-commit write-back) — three reminders cost
        // three commits, not the legacy batch's one. A crash mid-sweep re-fires the
        // rest on the next tick (the executed status makes a double fire impossible).
        Assert.Equal(commitsBefore + 3, await _rig.Vault.Git.CommitCountAsync());

        var updated = await _rig.Service.GetAsync(todo.Id);
        Assert.All(ids, id =>
        {
            var action = updated!.Actions.Single(a => a.Id == id);
            Assert.Equal(TodoActionStatus.Executed, action.Status);
        });
        Assert.Equal(3, (await DrainNotificationsAsync()).Count);
    }

    [Fact]
    public async Task Sweep_DoneTodo_ReminderIsSkipped()
    {
        // m3 (phase-5 review rule, carried into the Wave 5a leg): a todo the user
        // marked DONE (the verification flag, orthogonal to the request lifecycle)
        // is finished business — its due reminders never fire.
        _rig.Now = DateTimeOffset.UtcNow;
        var dueAt = _rig.Now.AddHours(-1);
        var todo = await _rig.Service.CreateAsync(new TodoCreateInput("Finished"));
        await _rig.Service.AddActionAsync(todo.Id, new NewTodoAction(
            ActionHandlerIds.TodoScheduleReminder, Title: "due",
            Context: TodoActionContext.Serialize(
                new Dictionary<string, string> { ["dueAt"] = dueAt.ToString("O") })), default);

        await _rig.Service.PatchAsync(todo.Id, new TodoPatchInput { Status = TodoStatus.Done }, default);

        Assert.Equal(0, await _rig.Reminders.SweepOnceAsync());
        Assert.Empty(await DrainNotificationsAsync());
    }

    [Fact]
    public async Task Sweep_FutureOrCorruptReminders_NeverFire()
    {
        _rig.Now = DateTimeOffset.UtcNow;

        // Future reminder — far enough out that it is STILL future after the clock
        // advances below (it must never fire on this timeline).
        await AttachReminderAsync("Later", _rig.Now.AddDays(400));
        // Corrupt context (no parseable dueAt) — attach-time validation keeps these
        // out of the fire set even if one slips through.
        var todo = await _rig.Service.CreateAsync(new TodoCreateInput("Corrupt"));
        await _rig.Service.AddActionAsync(todo.Id, new NewTodoAction(
            ActionHandlerIds.TodoScheduleReminder, Title: "broken", Context: "{not json"), default);

        Assert.Equal(0, await _rig.Reminders.SweepOnceAsync());

        // A year later: the corrupt one has no dueAt (never fires), the future one is
        // still ~35 days ahead — nothing fires.
        _rig.Now = _rig.Now.AddDays(365);
        Assert.Equal(0, await _rig.Reminders.SweepOnceAsync());
    }

    [Fact]
    public async Task Sweep_ExecutedRemindersAreNotReFired()
    {
        _rig.Now = DateTimeOffset.UtcNow;
        var actionId = await AttachReminderAsync("Once", _rig.Now.AddHours(-1));

        Assert.Equal(1, await _rig.Reminders.SweepOnceAsync());
        Assert.Equal(0, await _rig.Reminders.SweepOnceAsync()); // second sweep: no double-fire
    }

    // -- M1 (Wave-8 sweep): the LEGACY todo_actions leg — the facade (the production
    //    todo surface) gates on RequestIds.IsValid and returns null for legacy GUID ids,
    //    so title + done-state must be resolved from the legacy cache row itself. This
    //    file had ZERO legacy cases before this block — that is how the regression slipped.

    [Fact]
    public async Task Sweep_LegacyTodo_FiresWithRealTitle_NotRawGuid()
    {
        _rig.Now = DateTimeOffset.UtcNow;
        var dueAt = _rig.Now.AddHours(-1);

        // Seed a LEGACY record — the world the interim leg exists for (migration
        // kill-switch off / a per-todo migration failed): a GUID-id todo plus its
        // pending reminder action in the legacy store.
        var legacy = await _rig.LegacyService.CreateAsync(new TodoCreateInput("Legacy invoice"));
        var withAction = await _rig.LegacyService.AddActionAsync(legacy.Id, new NewTodoAction(
            ActionHandlerIds.TodoScheduleReminder,
            Title: "Remind: Legacy invoice",
            Context: TodoActionContext.Serialize(
                new Dictionary<string, string> { ["dueAt"] = dueAt.ToString("O") })), default);
        var actionId = Assert.Single(withAction!.Actions).Id;

        Assert.Equal(1, await _rig.Reminders.SweepOnceAsync());

        // (a) the toast/outcome carries the REAL title — never the raw GUID.
        var notification = Assert.Single(await DrainNotificationsAsync());
        var payload = notification.GetProperty("payload");
        Assert.Equal("Legacy invoice", payload.GetProperty("todoTitle").GetString());
        Assert.Equal("Reminder due: Legacy invoice", payload.GetProperty("text").GetString());
        Assert.DoesNotContain(legacy.Id, payload.GetProperty("text").GetString(), StringComparison.Ordinal);

        // the outcome still books (the facade's legacy route writes the durable RMW).
        var updated = await _rig.LegacyService.GetAsync(legacy.Id);
        var action = updated!.Actions.Single(a => a.Id == actionId);
        Assert.Equal(TodoActionStatus.Executed, action.Status);
        Assert.Equal("Reminder due: Legacy invoice", action.OutcomeText);
    }

    [Fact]
    public async Task Sweep_LegacyDoneTodo_ReminderDoesNotFire()
    {
        // M1 regression: the m3 done-suppression must also match on the legacy leg —
        // reading it through the facade returned null for GUID ids and silently
        // skipped the check (reminders for already-done todos fired).
        _rig.Now = DateTimeOffset.UtcNow;
        var dueAt = _rig.Now.AddHours(-1);
        var legacy = await _rig.LegacyService.CreateAsync(new TodoCreateInput("Already finished"));
        await _rig.LegacyService.AddActionAsync(legacy.Id, new NewTodoAction(
            ActionHandlerIds.TodoScheduleReminder, Title: "due",
            Context: TodoActionContext.Serialize(
                new Dictionary<string, string> { ["dueAt"] = dueAt.ToString("O") })), default);
        await _rig.LegacyService.PatchAsync(legacy.Id, new TodoPatchInput { Status = TodoStatus.Done }, default);

        Assert.Equal(0, await _rig.Reminders.SweepOnceAsync());
        Assert.Empty(await DrainNotificationsAsync());

        // suppressed — not booked: the action stays pending with no outcome.
        var updated = await _rig.LegacyService.GetAsync(legacy.Id);
        var action = Assert.Single(updated!.Actions);
        Assert.Equal(TodoActionStatus.Pending, action.Status);
        Assert.Null(action.OutcomeText);
    }

    [Fact]
    public async Task Sweep_TodoDeletedMidSweep_SkipsQuietly()
    {
        _rig.Now = DateTimeOffset.UtcNow;
        var dueAt = _rig.Now.AddHours(-1);
        await AttachReminderAsync("Ghost", dueAt);

        // Delete the todo between attach and sweep (cache + vault).
        var todos = await _rig.Service.ListAsync(null, null, null, "Ghost", default);
        await _rig.Service.DeleteAsync(todos[0].Id);

        Assert.Equal(0, await _rig.Reminders.SweepOnceAsync()); // no throw, no event
        Assert.Empty(await DrainNotificationsAsync());
    }
}