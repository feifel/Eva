using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Todos;
using Eva.Backend.Services.Worklog;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Eva.Backend.Api;

/// <summary>
/// Todo API surface (§5.5 tab 1): quick-add, filters (open/done, source, project),
/// FTS5 search, user edit and delete — all durable (Git vault first, §6.7) with
/// <c>todo-updated</c> SSE events (event-driven delivery, no polling). Mapped under
/// /api by <see cref="ApiEndpoints.MapEvaApi"/> — it rides the existing loopback bind
/// + <see cref="LocalOriginMiddleware"/> discipline (§9) like every other endpoint.
/// Error shape: <c>{ "error": "..." }</c>, consistent with the worklog endpoints.
/// </summary>
public static class TodoEndpoints
{
    public static IEndpointRouteBuilder MapTodoEndpoints(this RouteGroupBuilder api)
    {
        // -- list + search (§5.5 tab 1 filters) ------------------------------------------------
        api.MapGet("/todos", async (
            string? status,
            string? source,
            string? project,
            string? q,
            ITodoService todos,
            CancellationToken ct) =>
        {
            // Empty/whitespace filters mean "unfiltered" (Phase-4 rule: the Blazor
            // client may send empty params for unset filters — never 400 on those).
            TodoStatus? statusFilter = null;
            if (!string.IsNullOrWhiteSpace(status))
            {
                try { statusFilter = TodoVocabulary.ParseStatus(status); }
                catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            }

            TodoSource? sourceFilter = null;
            if (!string.IsNullOrWhiteSpace(source))
            {
                try { sourceFilter = TodoVocabulary.ParseSource(source); }
                catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            }

            // FTS5 query: sanitized the same way as /api/search/messages — nothing
            // usable left means "no results", never a syntax error. Empty/whitespace
            // q means "unfiltered" (Phase-4 rule — same as the other filters).
            string? query = null;
            if (!string.IsNullOrWhiteSpace(q))
            {
                query = ApiEndpoints.SanitizeFtsQuery(q);
                if (query is null)
                    return Results.Json(Array.Empty<TodoDto>());
            }

            var rows = await todos.ListAsync(
                statusFilter is null ? null : TodoVocabulary.ToWire(statusFilter.Value),
                sourceFilter is null ? null : TodoVocabulary.ToWire(sourceFilter.Value),
                string.IsNullOrWhiteSpace(project) ? null : project,
                query,
                ct);

            return Results.Json(rows.Select(ToDto).ToList());
        });

        // -- quick-add (§5.5) --------------------------------------------------------------------
        api.MapPost("/todos", async (
            [FromBody] TodoCreateDto dto,
            ITodoService todos,
            TodoProposalService proposals,
            Eva.Backend.Services.Attachments.AttachmentStore attachmentList,
            ILoggerFactory loggerFactory,
            WorklogInteractionLogger? interaction,
            CancellationToken ct) =>
        {
            TodoSource? source = null;
            TodoAttachment? attachment = dto.Attachment is null
                ? null
                : new TodoAttachment(
                    dto.Attachment.Kind, dto.Attachment.MimeType,
                    dto.Attachment.SizeBytes, dto.Attachment.Name);

            // Wave 4-prep (§5.2 "Add to Todo list"): RAM attachment-list ids resolve
            // BEFORE the todo exists — text rides into the body (user text, durable),
            // images persist with the todo (the todo's own ToDo request's data folder —
            // the explicit user-attached exception to §6.1), audio is rejected until a
            // transcription flow exists. Unknown/blank ids → honest 400 (never skipped).
            var body = dto.Body;
            var images = new List<TodoImageAttachment>();
            var consumedAttachmentIds = new List<string>();
            foreach (var attachmentId in dto.AttachmentIds ?? [])
            {
                if (!AttachmentResolution.TryResolve(
                        attachmentList, attachmentId, out var resolved, out var resolveError))
                    return Results.BadRequest(new { error = resolveError });

                consumedAttachmentIds.Add(attachmentId);
                if (resolved.Kind == "text")
                {
                    body = string.IsNullOrWhiteSpace(body)
                        ? "Attached text:\n" + resolved.Text
                        : body + "\n\nAttached text:\n" + resolved.Text;
                }
                else
                {
                    images.Add(new TodoImageAttachment("screenshot.png", resolved.ImageBytes!));
                }
            }

            // A screenshot persists with the todo — its METADATA rides the todo record
            // (the Phase-2 metadata-only discipline); the BYTES persist with the
            // TodoFollowUp request (below). Only the first image when several ride.
            if (attachment is null && images.Count > 0)
                attachment = new TodoAttachment("image", "image/png", images[0].Content.Length, images[0].OriginalName);

            TodoRecord record;
            try
            {
                if (!string.IsNullOrWhiteSpace(dto.Source))
                    source = TodoVocabulary.ParseSource(dto.Source);

                record = await todos.CreateAsync(new TodoCreateInput(
                    dto.Title, body, source, dto.Project, dto.Due, attachment), ct);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (VaultException ex)
            {
                // The (near-impossible) path-collision guard fired — a conflicting
                // write, surfaced instead of overwritten.
                return Results.Json(new { error = ex.Message },
                    statusCode: StatusCodes.Status409Conflict);
            }

            // §5.5: "every todo shows at least one AI-proposed next action" — proposals
            // are generated right after creation (LLM path → deterministic fallback;
            // best effort: the quick-add response never fails because of them, and the
            // 201 body carries them once attached).
            try
            {
                // Wave 4-prep: image attachments persist into the TodoFollowUp request's
                // data folder as part of the proposal guarantee (best effort inside).
                await proposals.EnsureProposalsAsync(record.Id, images, ct);
                record = await todos.GetAsync(record.Id, ct) ?? record;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                loggerFactory.CreateLogger("Eva.TodoEndpoints")
                    .LogWarning(ex, "proposal attachment failed for new todo {Id}", record.Id);
            }

            // §6.1 Wave 3a: a quick-add is a user interaction — fire-and-forget.
            if (interaction is not null)
                await interaction.LogAsync(WorklogEntryRecord.KindInteraction,
                    $"todo quick-add: {record.Title}");

            // §5.2 post-action drop: everything resolved above is now durable (text in
            // the todo body, images in the request data folder) — drop the RAM items
            // (drop-on-attempt, the same decision as the chat path).
            foreach (var consumedId in consumedAttachmentIds)
                attachmentList.Remove(consumedId);

            return Results.Created($"/api/todos/{record.Id}", ToDto(record));
        });

        // -- read one ------------------------------------------------------------------------------
        api.MapGet("/todos/{id}", async (
            string id,
            ITodoService todos,
            CancellationToken ct) =>
        {
            var record = await todos.GetAsync(id, ct);
            return record is null
                ? Results.NotFound(new { error = $"todo '{id}' not found" })
                : Results.Json(ToDto(record));
        });

        // -- user edit (§6.7 user-owned partition) ----------------------------------------------------
        api.MapPatch("/todos/{id}", async (
            string id,
            [FromBody] TodoPatchDto dto,
            ITodoService todos,
            WorklogInteractionLogger? interaction,
            CancellationToken ct) =>
        {
            TodoStatus? status = null;
            if (!string.IsNullOrWhiteSpace(dto.Status))
            {
                try { status = TodoVocabulary.ParseStatus(dto.Status); }
                catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            }

            TodoRecord? record;
            try
            {
                record = await todos.PatchAsync(id, new TodoPatchInput(
                    dto.Title, dto.Body, dto.Due, status, dto.Project), ct);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (VaultException ex)
            {
                // Bounded conflict retries exhausted (external editor racing us) —
                // surfaced, never a silent clobber (§6.7).
                return Results.Json(new { error = ex.Message },
                    statusCode: StatusCodes.Status409Conflict);
            }

            if (record is null)
                return Results.NotFound(new { error = $"todo '{id}' not found" });

            // §6.1 Wave 3a: a todo edit (including a status change = "done") is a
            // user interaction — fire-and-forget.
            if (interaction is not null)
            {
                var what = status is not null && status.Value == TodoStatus.Done
                    ? "todo done"
                    : "todo edit";
                await interaction.LogAsync(WorklogEntryRecord.KindInteraction, $"{what}: {id}");
            }

            return Results.Json(ToDto(record));
        });

        // -- delete ------------------------------------------------------------------------------------
        api.MapDelete("/todos/{id}", async (
            string id,
            ITodoService todos,
            CancellationToken ct) =>
        {
            var deleted = await todos.DeleteAsync(id, ct);
            return deleted
                ? Results.NoContent()
                : Results.NotFound(new { error = $"todo '{id}' not found" });
        });

        return api;
    }

    // -- helpers --------------------------------------------------------------------------------------

    private static TodoDto ToDto(TodoRecord record) => new(
        record.Id,
        record.Title,
        record.Body,
        TodoVocabulary.ToWire(record.Status),
        record.Due,
        TodoVocabulary.ToWire(record.Source),
        record.Project,
        record.CreatedAt,
        record.UpdatedAt,
        record.Attachment is null
            ? null
            : new TodoAttachmentDto(
                record.Attachment.Kind, record.Attachment.MimeType,
                record.Attachment.SizeBytes, record.Attachment.Name),
        record.Actions.Select(a => new TodoActionDto(
            a.Id, a.HandlerId, a.Title, a.Body, a.Context,
            TodoVocabulary.ToWire(a.Status), a.CreatedAt, a.ExecutedAt,
            a.OutcomeText, a.Error, a.ConversationId)).ToList());
}