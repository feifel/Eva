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

        // Durable outcome: executed, "Reminder due: <todo title>", timestamped.
        var todo = (await _rig.Service.ListAsync(null, null, null, null, default))
            .Single(t => t.Actions.Any(a => a.Id == actionId));
        var action = todo.Actions.Single(a => a.Id == actionId);
        Assert.Equal(TodoActionStatus.Executed, action.Status);
        Assert.Equal($"Reminder due: {todo.Title}", action.OutcomeText);
        Assert.NotNull(action.ExecutedAt);

        // notification SSE event carries the todo + action identity.
        var notification = Assert.Single(await DrainNotificationsAsync());
        var payload = notification.GetProperty("payload");
        Assert.Equal(actionId, payload.GetProperty("actionId").GetString());
        Assert.Equal(todo.Title, payload.GetProperty("todoTitle").GetString());
        Assert.Contains("Reminder due:", payload.GetProperty("text").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sweep_BatchesPerTodo_OneCommitForManyReminders()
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

        // THREE reminders on ONE todo → exactly ONE additional durable commit
        // (the batched outcome write), not three.
        Assert.Equal(commitsBefore + 1, await _rig.Vault.Git.CommitCountAsync());

        var updated = await _rig.Service.GetAsync(todo.Id);
        Assert.All(ids, id =>
        {
            var action = updated!.Actions.Single(a => a.Id == id);
            Assert.Equal(TodoActionStatus.Executed, action.Status);
        });
        Assert.Equal(3, (await DrainNotificationsAsync()).Count);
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