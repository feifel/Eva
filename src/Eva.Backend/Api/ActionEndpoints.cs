using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Todos;
using Microsoft.AspNetCore.Mvc;

namespace Eva.Backend.Api;

/// <summary>
/// Action API surface (§5.5 tab 1 / §6.8, Phase 5 Unit 1b): attaching proposals to
/// todos and the single execution path behind the TODO-tab "Do it" button and the
/// chat confirmation ("ok, please do this" runs through the SAME
/// <see cref="ActionExecutionService"/>). Error shape: <c>{ "error": "..." }</c>,
/// consistent with the todo/worklog endpoints; everything rides the loopback bind +
/// origin discipline (§9).
/// </summary>
public static class ActionEndpoints
{
    public static IEndpointRouteBuilder MapActionEndpoints(this RouteGroupBuilder api)
    {
        // -- attach a proposal (§5.5: proposals may only reference REGISTERED handlers) ----
        api.MapPost("/todos/{id}/actions", async (
            string id,
            [FromBody] TodoActionCreateDto dto,
            ITodoService todos,
            ActionHandlerRegistry registry,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(dto.HandlerId))
                return Results.BadRequest(new { error = "handlerId is required" });
            if (!registry.TryResolve(dto.HandlerId, out _))
                return Results.BadRequest(new { error = $"unknown action handler '{dto.HandlerId.Trim()}'" });

            // Context: flat JSON object of scalar values → canonical JSON (400 on
            // non-objects, nulls and nested structures).
            string? context;
            try
            {
                context = TodoActionContext.Normalize(dto.Context);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            // Reminders are scheduled AT ATTACH TIME: dueAt must be present and valid
            // (a reminder without a fire time could never fire — reject early).
            if (string.Equals(dto.HandlerId.Trim(), ActionHandlerIds.TodoScheduleReminder,
                    StringComparison.OrdinalIgnoreCase) &&
                !TodoActionContext.TryGetDueAt(context, out _))
            {
                return Results.BadRequest(new { error =
                        "todo.schedule_reminder requires context.dueAt (an ISO-8601 timestamp)" });
            }

            if (await todos.GetAsync(id, ct) is null)
                return Results.NotFound(new { error = $"todo '{id}' not found" });

            var actionId = Guid.NewGuid().ToString("N");
            TodoRecord record;
            try
            {
                var updated = await todos.AddActionAsync(id, new NewTodoAction(
                    dto.HandlerId, dto.Title, dto.Body, context, dto.ConversationId, actionId), ct);
                if (updated is null)
                    return Results.NotFound(new { error = $"todo '{id}' not found" });
                record = updated;
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (VaultException ex)
            {
                return Results.Json(new { error = ex.Message },
                    statusCode: StatusCodes.Status409Conflict);
            }

            // m5 (code review phase 5): never let a missing action 500 the attach —
            // the pre-generated id is authoritative, so a synthesized DTO is honest.
            if (record.Actions.FirstOrDefault(a => a.Id == actionId) is not { } action)
                return Results.Created($"/api/todos/{id}/actions/{actionId}",
                    new TodoActionDto(actionId, dto.HandlerId, dto.Title, dto.Body,
                        context, TodoVocabulary.ToWire(TodoActionStatus.Pending),
                        DateTimeOffset.UtcNow, null, null, null, dto.ConversationId));
            return Results.Created($"/api/todos/{id}/actions/{action.Id}", ToActionDto(action));
        });

        // -- execute ("Do it" / chat confirmation share this single path) --------------------
        api.MapPost("/actions/{actionId}/execute", async (
            string actionId,
            ActionExecutionService execution,
            CancellationToken ct) =>
        {
            ActionExecutionResult result;
            try
            {
                result = await execution.ExecuteAsync(actionId, ct);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            return result.Status switch
            {
                ActionExecutionStatus.NotFound =>
                    Results.NotFound(new { error = $"action '{actionId}' not found" }),
                ActionExecutionStatus.Conflict =>
                    Results.Json(new { error = result.ConflictReason },
                        statusCode: StatusCodes.Status409Conflict),
                _ => Results.Json(new ActionExecutionDto(
                    result.Success, result.OutcomeText, result.Error,
                    result.TodoId, result.TodoTitle, result.ActionId, result.HandlerId)),
            };
        });

        return api;
    }

    private static TodoActionDto ToActionDto(TodoActionRecord a) => new(
        a.Id, a.HandlerId, a.Title, a.Body, a.Context,
        TodoVocabulary.ToWire(a.Status), a.CreatedAt, a.ExecutedAt,
        a.OutcomeText, a.Error, a.ConversationId);
}
