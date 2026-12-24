using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Todos;
using Eva.Web.Services;

namespace Eva.Backend.Services.Counters;

/// <summary>
/// Counter increments as a todo (§16): the category is the counter id (<c>project</c>), and
/// there is at most one open counter todo per category, updated with the current number.
/// It carries the number only — no sender, subject or message text.
///
/// UNWIRED since Phase 10E-c (§16 superseded rows): the counter tiles are pipeline
/// backlog counts now (RequestBacklogCounterService) — no provider increment can reach
/// this creator in production, and counter increments no longer create todos. Kept for
/// the counter-todo tests and as the historical reference; the <c>m365.todo.*</c> i18n
/// keys stay (this class reads them). Counter todos already in a user's vault are USER
/// DATA and are never touched by the switch-over.
/// </summary>
public sealed class CounterTodoCreator(ITodoService todos, TodoProposalService proposals, SettingsRepository settings)
{
    public async Task CreateAsync(string counterId, int added, int current, CancellationToken ct)
    {
        var title = string.Format(Strings.Get($"m365.todo.{counterId}"), current);
        var key = "counter_todo:" + counterId;
        if (await settings.GetAsync(key, ct) is { } id &&
            await todos.GetAsync(id, ct) is { Status: TodoStatus.Open } open && open.Project == counterId &&
            await todos.PatchAsync(id, new TodoPatchInput(Title: title), ct) is not null)
            return;

        var todo = await todos.CreateAsync(new TodoCreateInput(title, Project: counterId), ct);
        await settings.UpsertAsync(key, todo.Id, ct);
        await proposals.EnsureProposalsAsync(todo.Id, ct);
    }
}
