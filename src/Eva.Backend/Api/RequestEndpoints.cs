using Eva.Backend.Services.Counters;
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
        // -- list (taskType/status/sourceRef filters + paging) ---------------------------------------------
        //    sourceRef (Phase 10D-2a): exact match on metadata.json source.reference —
        //    the 10D-2b review bands address a source object's requests (e.g. all
        //    TodoFollowUp requests of one todo, all Voice requests of one transcript).
        api.MapGet("/requests", async (
            string? taskType,
            string? status,
            string? sourceRef,
            int? offset,
            int? limit,
            RequestPipelineService requests,
            CancellationToken ct) =>
        {
            try
            {
                var rows = await requests.ListAsync(
                    taskType, status, sourceRef, offset ?? 0, limit ?? 50, ct);
                // Phase 10D-2b: the list rows carry their action summaries (the TODO
                // band / row strips / Tab 5 rows consume them) — one bulk query.
                var actionsByRequest = await requests.GetActionsForAsync(rows, ct);
                return Results.Json(rows.Select(r => ToListDto(r,
                    actionsByRequest.TryGetValue((r.TaskType, r.Id), out var acts) ? acts : [])).ToList());
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // -- per-task-type backlog counts (§5.6 policy, Wave 4-prep) ------------------------------------
        //    { "<TaskType>": <01-Requests pointer count> } — the SAME source the mail/teams
        //    counter tiles use (top-level *.ptr, _failed/ excluded, missing folder = 0).
        //    Additive convenience for the widget icon row; the list endpoint stays the
        //    source of truth for individual requests. Pure read — the backlog loop's
        //    kill-switch never affects it.
        api.MapGet("/requests/counts", ([FromServices] RequestBacklogCounterService counters) =>
            Results.Json(counters.CountAllBacklog()));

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
                // Manual intake is a HUMAN action — the log trail's request.created
                // line carries actor "user" (§6.10 actor list; lead decision 10E-a
                // review). The collector path (RequestCollectorService) passes
                // "collector" explicitly.
                record = await requests.CreateAsync(new CreateRequestInput(
                    dto.TaskType, dto.Subject, dto.Body, dto.Priority,
                    dto.ExternalId, dto.Participants), ct, RequestLogEvent.ActorUser);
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
                    record.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                    record.Source.Reference),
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

        // -- ReviewApp: manual retry of a FAILED request (§6.10 / SPECS2 §4 failed → approved) ----
        //    Flips every failed action back to approved, re-creates the 03 pointers and
        //    logs `request.retried` in ONE commit; the executor loop picks them up.
        api.MapPost("/requests/{taskType}/{id}/retry", async (
            string taskType,
            string id,
            RequestPipelineService requests,
            CancellationToken ct) =>
        {
            try
            {
                var record = await requests.RetryFailedRequestAsync(taskType, id, ct);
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

        // -- E2E seam: the Wave-6 built-in daily collector (requests:e2e:enabled — DEFAULT OFF) --
        //    One WorkLogSubmissionCollectorService pass — the harness drives the whole daily
        //    submission flow WITHOUT waiting for the configured hour (`force` bypasses the
        //    hour gate; the seen-index dedup still guarantees one request per day). The
        //    born-proposed request (02 pointer, fixed sequence 00000, proposal + the two
        //    deterministic actions) lands in ONE commit; the response carries the honest
        //    outcome vocabulary (created | not-due | already-collected | no-config |
        //    no-entries | failed). Disabled → 404 (the seam is not production surface).
        api.MapPost("/requests/worklog-submission/collect", async (
            [FromBody] RequestWorkLogSubmissionCollectDto? dto,
            WorkLogSubmissionCollectorService collector,
            RequestPipelineService requests,
            CancellationToken ct) =>
        {
            if (!requests.E2eEnabled)
                return Results.NotFound(new { error = "request pipeline e2e seam is disabled (requests:e2e:enabled)" });

            var outcome = await collector.CollectOnceAsync(dto?.Force ?? false, ct);
            return Results.Json(new
            {
                Created = string.Equals(outcome.Reason, WorkLogSubmissionOutcome.Created, StringComparison.Ordinal),
                outcome.Reason,
                outcome.RequestId,
                TaskType = WorkLogSubmissionCollectorService.TaskType,
                Status = outcome.RequestId is null ? null : "proposed",
                outcome.Detail,
                outcome.CleanedByLlm,
            });
        });

        return api;
    }

    // -- helpers ------------------------------------------------------------------------------------------

    private static string? FormatTimestamp(DateTimeOffset? value) =>
        value?.ToString("O", System.Globalization.CultureInfo.InvariantCulture);

    private static RequestDto ToListDto(RequestRow row, IReadOnlyList<RequestActionRow>? actions = null) =>
        new(row.Id, row.TaskType, row.ExternalId, row.Status, row.Priority, row.Subject,
            row.CreatedAt, row.UpdatedAt, row.SourceRef,
            (actions ?? []).Select(a => new RequestActionSummaryDto(
                a.Id, a.Skill, a.Status, a.Summary, a.ApprovedAt, a.ExecutedAt)).ToList(),
            ParseViewMarker(row.Body));

    /// <summary>
    /// Wave 7a (the 7b saved-view-chips seam): the matched saved-view identity of a
    /// jira/gitlab item. The adapters put a first-line <c>Views: &lt;key1&gt;,
    /// &lt;key2&gt;</c> marker in the item body (line 1 survives the body truncation
    /// caps); this is a PURE projection of the cached body — no service rewrite.
    /// Null for every other task type (their bodies carry no marker).
    /// </summary>
    private static string? ParseViewMarker(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;
        var firstLine = body.Split('\n')[0].Trim();
        const string marker = "Views:";
        if (!firstLine.StartsWith(marker, StringComparison.Ordinal))
            return null;
        var views = firstLine[marker.Length..].Trim();
        return views.Length > 0 ? views : null;
    }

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
                l.Actor, l.Event, l.Actions, l.Action, l.Result, l.Detail)).ToList(),
            detail.MetadataJson,
            detail.ProposalMarkdown);
    }
}