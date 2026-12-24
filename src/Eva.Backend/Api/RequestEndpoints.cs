using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Storage;
using Microsoft.AspNetCore.Mvc;

namespace Eva.Backend.Api;

/// <summary>
/// Request pipeline API surface (§6.10, Phase 10B): list/detail, manual intake,
/// ReviewApp transitions (approve subset / reject / refine) and the config-gated E2E
/// seam (propose/execute). All durable writes go through
/// <see cref="RequestPipelineService"/> (vault-first, one commit per transition) and
/// emit <c>request-updated</c> SSE events. Mapped under /api by
/// <see cref="ApiEndpoints.MapEvaApi"/> — it rides the existing loopback bind +
/// <see cref="LocalOriginMiddleware"/> discipline (§9) like every other endpoint.
/// Error shape: <c>{ "error": "..." }</c>; 409 on illegal transitions / vault
/// conflicts, 404 on unknown ids, 400 on invalid input.
/// </summary>
public static class RequestEndpoints
{
    public static IEndpointRouteBuilder MapRequestEndpoints(this RouteGroupBuilder api)
    {
        // -- list (taskType/status filters + paging) ------------------------------------------------
        api.MapGet("/requests", async (
            string? taskType,
            string? status,
            int? offset,
            int? limit,
            RequestPipelineService requests,
            CancellationToken ct) =>
        {
            try
            {
                var rows = await requests.ListAsync(
                    taskType, status, offset ?? 0, limit ?? 50, ct);
                return Results.Json(rows.Select(r => ToListDto(r)).ToList());
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // -- detail (state + actions + log) -------------------------------------------------------------
        //    The route carries the task type: request ids are unique per task type per
        //    day (§6.10), NOT globally — {id} alone would be ambiguous.
        api.MapGet("/requests/{taskType}/{id}", async (
            string taskType,
            string id,
            RequestPipelineService requests,
            CancellationToken ct) =>
        {
            RequestDetailView? detail;
            try
            {
                detail = await requests.GetAsync(taskType, id, ct);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            return detail is null
                ? Results.NotFound(new { error = $"request '{id}' not found" })
                : Results.Json(ToDetailDto(detail));
        });

        // -- manual intake -----------------------------------------------------------------------------------
        api.MapPost("/requests", async (
            [FromBody] RequestCreateDto dto,
            RequestPipelineService requests,
            CancellationToken ct) =>
        {
            RequestRecord record;
            try
            {
                record = await requests.CreateAsync(new CreateRequestInput(
                    dto.TaskType, dto.Subject, dto.Body, dto.Priority,
                    dto.ExternalId, dto.Participants), ct);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (Services.Storage.Vault.VaultException ex)
            {
                return Results.Json(new { error = ex.Message },
                    statusCode: StatusCodes.Status409Conflict);
            }

            return Results.Created(
                $"/api/requests/{record.TaskType}/{record.Id}", ToListDto(
                new RequestRow(record.Id, record.TaskType, record.DataPath, record.ExternalId,
                    RequestVocabulary.ToWire(record.Status), record.Priority, record.Subject,
                    record.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                    record.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture)),
                []));
        });

        // -- ReviewApp: approve a SUBSET (or all) ------------------------------------------------------------
        api.MapPost("/requests/{taskType}/{id}/approve", async (
            string taskType,
            string id,
            [FromBody] RequestApproveDto? dto,
            RequestPipelineService requests,
            CancellationToken ct) =>
        {
            RequestRecord record;
            try
            {
                record = await requests.ApproveAsync(taskType, id, dto?.Actions, ct);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (RequestConflictException ex)
            {
                return Results.Json(new { error = ex.Message },
                    statusCode: StatusCodes.Status409Conflict);
            }
            catch (Services.Storage.Vault.VaultException ex)
            {
                return Results.Json(new { error = ex.Message },
                    statusCode: StatusCodes.Status409Conflict);
            }

            return Results.Json(ToStateDto(record));
        });

        // -- ReviewApp: reject the whole request (pointer deleted, data kept) ----------------------------------
        api.MapPost("/requests/{taskType}/{id}/reject", async (
            string taskType,
            string id,
            RequestPipelineService requests,
            CancellationToken ct) =>
        {
            RequestRecord record;
            try
            {
                record = await requests.RejectAsync(taskType, id, ct);
            }
            catch (RequestConflictException ex)
            {
                return Results.Json(new { error = ex.Message },
                    statusCode: StatusCodes.Status409Conflict);
            }
            catch (Services.Storage.Vault.VaultException ex)
            {
                return Results.Json(new { error = ex.Message },
                    statusCode: StatusCodes.Status409Conflict);
            }

            return Results.Json(ToStateDto(record));
        });

        // -- ReviewApp: refine one proposed action (rewrite of action-NN.md) ------------------------------------
        api.MapPatch("/requests/{taskType}/{id}/actions/{actionId}", async (
            string taskType,
            string id,
            string actionId,
            [FromBody] RequestActionRefineDto dto,
            RequestPipelineService requests,
            CancellationToken ct) =>
        {
            RequestActionRecord action;
            try
            {
                action = await requests.RefineActionAsync(taskType, id, actionId, dto.Summary, dto.Payload, ct);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (RequestConflictException ex)
            {
                return Results.Json(new { error = ex.Message },
                    statusCode: StatusCodes.Status409Conflict);
            }
            catch (Services.Storage.Vault.VaultException ex)
            {
                return Results.Json(new { error = ex.Message },
                    statusCode: StatusCodes.Status409Conflict);
            }

            return Results.Json(new RequestActionDto(
                action.Id, action.Skill, RequestVocabulary.ToWire(action.Status),
                action.Summary, action.Payload,
                FormatTimestamp(action.ApprovedAt), FormatTimestamp(action.ExecutedAt),
                action.Result));
        });

        // -- E2E seam (§13, requests:e2e:enabled — DEFAULT OFF) ----------------------------------------------
        //    /propose stays the deterministic transition driver (QA harness runs the
        //    whole pipeline without models or adapters — voicetodo:e2e precedent);
        //    /execute drives the REAL executor (10D-1: runtime skill resolution →
        //    §6.8 handlers with SPECS2 §7.3 retry/backoff — the E2E proposals' NoAction
        //    sentinel executes as a no-op, real skills execute for real).
        //    Disabled → 404 (the seam is not part of the production surface).
        api.MapPost("/requests/{taskType}/{id}/propose", async (
            string taskType,
            string id,
            [FromBody] RequestE2eProposeDto? dto,
            RequestPipelineService requests,
            CancellationToken ct) =>
        {
            if (!requests.E2eEnabled)
                return Results.NotFound(new { error = "request pipeline e2e seam is disabled (requests:e2e:enabled)" });

            var actions = dto?.Actions is { Count: > 0 }
                ? dto.Actions.Select(a => new ProposeActionInput(
                      string.IsNullOrWhiteSpace(a.Skill) ? "NoAction" : a.Skill,
                      a.Summary, a.Payload)).ToList()
                : new List<ProposeActionInput>
                {
                    new("NoAction", "Deterministic E2E proposal — no external side effects", null),
                };

            try
            {
                var record = await requests.ProposeAsync(taskType, id, actions, ct: ct);
                return Results.Json(ToStateDto(record));
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (RequestConflictException ex)
            {
                return Results.Json(new { error = ex.Message },
                    statusCode: StatusCodes.Status409Conflict);
            }
            catch (Services.Storage.Vault.VaultException ex)
            {
                // Same error shape as approve/reject/create (review 10B-MINOR-6):
                // vault-level failures are 409 conflicts, never 500s.
                return Results.Json(new { error = ex.Message },
                    statusCode: StatusCodes.Status409Conflict);
            }
        });

        // -- E2E seam: the REAL proposer pass (§6.10, requests:e2e:enabled — DEFAULT OFF) ----
        //    Runs one RequestProposerService pass over a single request (LLM path — the
        //    MockProvider default answers deterministically, §13): discovery → prompt →
        //    parse → contract validation → proposal.md/action stubs → pointer 01 → 02,
        //    with the retry/_failed bookkeeping. 200 carries the outcome (Proposed |
        //    Failed — a failed pass is a recorded outcome, not a request error);
        //    Skipped maps to 409 (the pointer is not in 01-Requests). Disabled → 404.
        api.MapPost("/requests/{taskType}/{id}/propose-ai", async (
            string taskType,
            string id,
            RequestProposerService proposer,
            RequestPipelineService requests,
            CancellationToken ct) =>
        {
            if (!requests.E2eEnabled)
                return Results.NotFound(new { error = "request pipeline e2e seam is disabled (requests:e2e:enabled)" });

            try
            {
                var outcome = await proposer.ProposeOneAsync(taskType, id, ct);
                if (outcome.Status == ProposeOutcomeStatus.Skipped)
                    return Results.Json(new { error = outcome.Detail },
                        statusCode: StatusCodes.Status409Conflict);
                return Results.Json(new
                {
                    outcome.RequestId,
                    outcome.TaskType,
                    Status = outcome.Status.ToString().ToLowerInvariant(),
                    outcome.FailureCount,
                    outcome.Archived,
                    outcome.Detail,
                });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (RequestConflictException ex)
            {
                return Results.Json(new { error = ex.Message },
                    statusCode: StatusCodes.Status409Conflict);
            }
            catch (Services.Storage.Vault.VaultException ex)
            {
                // Same error shape as the other transitions (review 10B-MINOR-6).
                return Results.Json(new { error = ex.Message },
                    statusCode: StatusCodes.Status409Conflict);
            }
        });

        api.MapPost("/requests/{taskType}/{id}/execute", async (
            string taskType,
            string id,
            RequestExecutorService executor,
            CancellationToken ct) =>
        {
            if (!executor.E2eEnabled)
                return Results.NotFound(new { error = "request pipeline e2e seam is disabled (requests:e2e:enabled)" });

            try
            {
                // The REAL executor (10D-1): processes every action pointer of the request
                // (resolution → §6.8 handler, SPECS2 §7.3 retry/backoff) and returns the
                // final record (completed/failed, or the last applied state).
                var record = await executor.ExecuteRequestAsync(taskType, id, ct);
                return Results.Json(ToStateDto(record));
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (RequestConflictException ex)
            {
                return Results.Json(new { error = ex.Message },
                    statusCode: StatusCodes.Status409Conflict);
            }
            catch (Services.Storage.Vault.VaultException ex)
            {
                // Same error shape as approve/reject/create (review 10B-MINOR-6):
                // vault-level failures are 409 conflicts, never 500s.
                return Results.Json(new { error = ex.Message },
                    statusCode: StatusCodes.Status409Conflict);
            }
        });

        return api;
    }

    // -- helpers ------------------------------------------------------------------------------------------

    private static string? FormatTimestamp(DateTimeOffset? value) =>
        value?.ToString("O", System.Globalization.CultureInfo.InvariantCulture);

    private static RequestDto ToListDto(RequestRow row, IReadOnlyList<RequestActionRow>? actions = null) =>
        new(row.Id, row.TaskType, row.ExternalId, row.Status, row.Priority, row.Subject,
            row.CreatedAt, row.UpdatedAt,
            (actions ?? []).Select(a => new RequestActionSummaryDto(
                a.Id, a.Skill, a.Status, a.Summary, a.ApprovedAt, a.ExecutedAt)).ToList());

    private static object ToStateDto(RequestRecord record) => new
    {
        record.Id,
        record.TaskType,
        record.ExternalId,
        Status = RequestVocabulary.ToWire(record.Status),
        record.Priority,
        record.Subject,
        CreatedAt = record.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
    };

    private static RequestDetailDto ToDetailDto(RequestDetailView detail)
    {
        var record = detail.Request;
        return new RequestDetailDto(
            record.Id,
            record.TaskType,
            record.ExternalId,
            record.Source.Kind,
            record.Source.Reference,
            record.Source.Url,
            RequestVocabulary.ToWire(record.Status),
            record.Priority,
            record.Subject,
            record.Participants,
            record.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            null,
            detail.RequestMarkdown,
            detail.Actions.Select(a => new RequestActionDto(
                a.Id, a.Skill, RequestVocabulary.ToWire(a.Status),
                a.Summary, a.Payload, FormatTimestamp(a.ApprovedAt),
                FormatTimestamp(a.ExecutedAt), a.Result)).ToList(),
            detail.Log.Select(l => new RequestLogEventDto(
                l.At.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                l.Actor, l.Event, l.Actions, l.Action, l.Result, l.Detail)).ToList());
    }
}