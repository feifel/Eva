using System.Globalization;
using Eva.Backend.Services.Requests;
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
    /// <summary>Upper bound of the request-action reminder scan per sweep (Wave 5a —
    /// a pathological backlog must never make a sweep unbounded; the rest waits).</summary>
    public const int MaxRequestReminderScan = 100;

    private readonly TodoRepository _repository;
    private readonly ITodoService _todos;
    private readonly EvaEventHub _events;
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _tick;
    private readonly ILogger<ReminderSchedulerService> _logger;

    // -- Wave 5a (§16): the request-pipeline leg — optional test seams; production DI
    //    always supplies both. Reminders attached to a ToDo request live as proposed
    //    request actions (dueAt in the flat-YAML payload); the legacy todo_actions
    //    sweep above stays as the interim for pending legacy records.
    private readonly RequestRepository? _requestRepository;
    private readonly RequestActionExecutionService? _requestActions;

    public ReminderSchedulerService(
        TodoRepository repository,
        ITodoService todos,
        EvaEventHub events,
        int tickSeconds = TodosOptions.DefaultReminderTickSeconds,
        Func<DateTimeOffset>? clock = null,
        ILogger<ReminderSchedulerService>? logger = null,
        RequestRepository? requestRepository = null,
        RequestActionExecutionService? requestActions = null)
    {
        _repository = repository;
        _todos = todos;
        _events = events;
        _tick = TimeSpan.FromSeconds(Math.Clamp(tickSeconds, 1, 3600));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _logger = logger ?? NullLogger<ReminderSchedulerService>.Instance;
        _requestRepository = requestRepository;
        _requestActions = requestActions;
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

        var fired = 0;
        foreach (var group in due.GroupBy(d => d.Row.TodoId, StringComparer.Ordinal))
        {
            // M1 (Wave-8 sweep): group.Key is a LEGACY GUID todo id — the facade gates
            // on RequestIds.IsValid and returns null for it, so title and done-state
            // must be resolved from the legacy cache row itself (the facade stays
            // authoritative for the request leg below — request-only by design).
            var legacy = await _repository.GetAsync(group.Key, ct);

            // m3 (code review phase 5): a todo marked done before its due time is
            // finished business — don't toast "Reminder due" for it. (The facade never
            // resolves legacy ids, so the suppression has to read the legacy row.)
            if (string.Equals(legacy?.Status, TodoVocabulary.ToWire(TodoStatus.Done), StringComparison.Ordinal))
                continue;

            var title = legacy?.Title ?? group.First().Row.Title ?? group.Key;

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

        // Wave 5a (§16): the request-pipeline leg — reminders attached to a ToDo
        // request are proposed request actions with dueAt in their flat-YAML payload.
        fired += await SweepRequestRemindersAsync(now, ct);

        return fired;
    }

    /// <summary>
    /// Wave 5a (§16): sweep the ToDo REQUEST reminder actions. Due ones execute
    /// through <see cref="RequestActionExecutionService"/> (handler leg + one-commit
    /// outcome booking + <c>request-updated</c> SSE) and fire the <c>notification</c>
    /// event (same shape the legacy path emits — todoId = the request id, which IS
    /// the todo id in the facade world). m3 rule: done todos (<c>todo.done</c>) are
    /// skipped. Per-action failures are logged and retried next tick (the executed
    /// status makes a double fire impossible).
    /// </summary>
    private async Task<int> SweepRequestRemindersAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (_requestRepository is null || _requestActions is null)
            return 0;

        IReadOnlyList<RequestActionRow> candidates;
        try
        {
            candidates = await _requestRepository.QueryProposedActionsBySkillAsync(
                TodoRequestFacade.TaskType, ActionHandlerIds.TodoScheduleReminder,
                MaxRequestReminderScan, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "reminder sweep: request-action query failed — retrying next tick");
            return 0;
        }

        var fired = 0;
        foreach (var row in candidates)
        {
            try
            {
                // dueAt lives in the PAYLOAD (the mirror carries no payload column) —
                // vault-first read; unreadable → skip (the next tick retries).
                var action = await _requestActions.ReadActionRecordAsync(
                    row.TaskType, row.RequestId, row.Id, ct);
                if (action is null ||
                    !RequestActionPayload.TryGetContextValue(action.Payload, "dueAt", out var dueRaw) ||
                    !DateTimeOffset.TryParse(dueRaw, CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out var dueAt) ||
                    dueAt > now)
                    continue;

                // m3: a done todo (user-verified) is finished business.
                var request = await _requestRepository.GetAsync(row.TaskType, row.RequestId, ct);
                if (request is null || request.TodoDone == true)
                    continue;

                var result = await _requestActions.ExecuteAsync(
                    row.TaskType, row.RequestId, row.Id, ct);
                if (result.Status != ActionExecutionStatus.Completed)
                {
                    // NotFound: consumed externally (discarded/approved-and-gone) —
                    // drop silently. Conflict: in flight or not proposed — retry.
                    continue;
                }

                fired++;
                var title = request.Subject ?? row.RequestId;
                _events.Publish(new ServerEvent(
                    "notification",
                    new
                    {
                        todoId = row.RequestId,
                        todoTitle = title,
                        actionId = row.Id,
                        text = $"Reminder due: {title}",
                        dueAt,
                    },
                    DateTimeOffset.UtcNow));

                _logger.LogInformation(
                    "reminder {ActionId} fired for ToDo request {RequestId}", row.Id, row.RequestId);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "reminder sweep failed for {RequestId}/{ActionId} — retrying next tick",
                    row.RequestId, row.Id);
            }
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
