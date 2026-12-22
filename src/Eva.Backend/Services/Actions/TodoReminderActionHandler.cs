using Eva.Backend.Abstractions;
using Eva.Backend.Services.Todos;

namespace Eva.Backend.Services.Actions;

/// <summary>
/// <c>todo.schedule_reminder</c> (§6.8: "set a reminder (scheduler)") — records the
/// reminder. The handler itself schedules NOTHING: it validates the <c>dueAt</c>
/// context key (ISO-8601, set at attach time) and returns a success outcome — the
/// durable record IS the reminder. The actual firing is the <c>ReminderSchedulerService</c>
/// sweep: pending reminder actions whose <c>dueAt</c> has arrived are marked executed
/// ("Reminder due: …") with a <c>notification</c> SSE event.
///
/// Executing this handler directly ("Do it" before the due time) acknowledges the
/// reminder — the action leaves <c>pending</c>, so the scheduler will not fire it.
/// </summary>
public sealed class TodoReminderActionHandler : IActionHandler
{
    public const string HandlerId = ActionHandlerIds.TodoScheduleReminder;

    public string Id => HandlerId;

    public Task<ActionOutcome> ExecuteAsync(ActionProposal proposal, CancellationToken ct = default)
    {
        var context = proposal.Context ?? EmptyContext;

        if (!TodoActionContext.TryGetDueAt(context, out var dueAt))
        {
            return Task.FromResult(new ActionOutcome(
                false,
                Error: "reminder action has no valid 'dueAt' in its context (expected an ISO-8601 timestamp)"));
        }

        return Task.FromResult(new ActionOutcome(
            true,
            ResultText: $"Reminder set for {dueAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC"));
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyContext =
        new Dictionary<string, string>(StringComparer.Ordinal);
}
