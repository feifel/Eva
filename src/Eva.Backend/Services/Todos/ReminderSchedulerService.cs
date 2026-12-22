using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Actions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Todos;

/// <summary>
/// Reminder sweep (§6.8 scheduler, §5.5 reminders): a <see cref="BackgroundService"/>
/// + <see cref="PeriodicTimer"/> (default 30 s, <c>todos:reminderTickSeconds</c>) that
/// scans for <c>pending</c> <c>todo.schedule_reminder</c> actions whose <c>dueAt</c>
/// (ISO in the action context, validated at attach time) has arrived. Due reminders
/// are marked EXECUTED with the outcome "Reminder due: &lt;todo title&gt;" and a
/// <c>notification</c> SSE event carries the todo title so a later UI pass can toast
/// it (the <c>todo-updated</c> event fires from the batched outcome write itself).
///
/// Batching (Unit-1a note #2): due actions are grouped per todo and written in ONE
/// durable RMW + ONE commit per todo (<see cref="ITodoService.SetActionOutcomesBatchAsync"/>)
/// — a sweep firing N reminders costs N commits, never N×reminders.
///
/// Shutdown discipline mirrors <c>CounterRefreshService</c>: exceptions never escape
/// <see cref="ExecuteAsync"/> (that would stop the whole host), cancellation exits
/// cleanly, the clock is injectable for tests.
/// </summary>
public sealed class ReminderSchedulerService : BackgroundService
{
    private readonly TodoRepository _repository;
    private readonly ITodoService _todos;
    private readonly EvaEventHub _events;
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _tick;
    private readonly ILogger<ReminderSchedulerService> _logger;

    public ReminderSchedulerService(
        TodoRepository repository,
        ITodoService todos,
        EvaEventHub events,
        int tickSeconds = TodosOptions.DefaultReminderTickSeconds,
        Func<DateTimeOffset>? clock = null,
        ILogger<ReminderSchedulerService>? logger = null)
    {
        _repository = repository;
        _todos = todos;
        _events = events;
        _tick = TimeSpan.FromSeconds(Math.Clamp(tickSeconds, 1, 3600));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _logger = logger ?? NullLogger<ReminderSchedulerService>.Instance;
    }

    /// <summary>The sweep interval (diagnostics/tests).</summary>
    public TimeSpan Tick => _tick;

    /// <summary>
    /// One sweep: fire every pending reminder whose <c>dueAt</c> is ≤ now. Testable
    /// without a host (inject the clock). Returns how many reminders fired.
    /// </summary>
    public async Task<int> SweepOnceAsync(CancellationToken ct = default)
    {
        var now = _clock();
        var rows = await _repository.GetPendingActionsByHandlerAsync(
            ActionHandlerIds.TodoScheduleReminder, ct);

        // Due filtering in memory — dueAt lives inside the context JSON; corrupt or
        // missing dueAt simply never fires (the attach-time validation keeps them out).
        var due = new List<(TodoActionRow Row, DateTimeOffset DueAt)>();
        foreach (var row in rows)
        {
            if (TodoActionContext.TryGetDueAt(row.Context, out var dueAt) && dueAt <= now)
                due.Add((row, dueAt));
        }

        if (due.Count == 0)
            return 0;

        var fired = 0;
        foreach (var group in due.GroupBy(d => d.Row.TodoId, StringComparer.Ordinal))
        {
            var todo = await _todos.GetAsync(group.Key, ct);

            // m3 (code review phase 5): a todo marked done before its due time is
            // finished business — don't toast "Reminder due" for it.
            if (todo is { Status: TodoStatus.Done })
                continue;

            var title = todo?.Title ?? group.Key;

            var updates = group
                .Select(d => new ActionOutcomeUpdate(
                    d.Row.Id,
                    TodoActionStatus.Executed,
                    $"Reminder due: {title}",
                    Error: null))
                .ToList();

            TodoRecord? updated;
            try
            {
                // ONE durable write + ONE commit for every due action of this todo.
                updated = await _todos.SetActionOutcomesBatchAsync(group.Key, updates, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "reminder sweep failed for todo {TodoId} — retrying next tick", group.Key);
                continue;
            }

            if (updated is null)
            {
                _logger.LogWarning(
                    "reminder {Count}(s) skipped — todo {TodoId} vanished mid-sweep",
                    group.Count(), group.Key);
                continue;
            }

            foreach (var d in group)
            {
                fired++;
                _events.Publish(new ServerEvent(
                    "notification",
                    new
                    {
                        todoId = group.Key,
                        todoTitle = title,
                        actionId = d.Row.Id,
                        text = $"Reminder due: {title}",
                        dueAt = d.DueAt,
                    },
                    DateTimeOffset.UtcNow));
            }

            _logger.LogInformation(
                "reminder(s) fired for todo {TodoId}: {Titles}",
                group.Key, string.Join("; ", group.Select(d => d.Row.Title ?? d.Row.Id)));
        }

        return fired;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await SweepOnceAsync(stoppingToken); // initial sweep right after startup
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return; // host is shutting down
        }
        catch (Exception ex)
        {
            // Never let an exception escape ExecuteAsync: BackgroundService's default
            // behavior is to STOP THE WHOLE HOST. Log and continue instead.
            _logger.LogError(ex, "Initial reminder sweep failed — will retry on the next tick");
        }

        using var timer = new PeriodicTimer(_tick);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await SweepOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // Per-tick catch-all (log + continue): a leaked exception here would
                // kill the entire host via the BackgroundService default behavior.
                _logger.LogError(ex, "Reminder sweep tick failed — will retry on the next tick");
            }
        }
    }
}
