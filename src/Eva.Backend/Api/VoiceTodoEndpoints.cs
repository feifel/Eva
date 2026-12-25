using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Voice;
using Eva.Backend.Services.Worklog;
using Microsoft.AspNetCore.Mvc;

namespace Eva.Backend.Api;

/// <summary>
/// Audio→TODO API surface (§5.4, Phase 5 Unit 2): the voice-proposal lifecycle
/// (list/accept/reject/edit) and transcript FTS search. Mapped under /api by
/// <see cref="ApiEndpoints.MapEvaApi"/> — it rides the existing loopback bind +
/// <see cref="LocalOriginMiddleware"/> discipline (§9). Error shape: <c>{ "error": "..." }</c>,
/// consistent with the todo/worklog endpoints.
///
/// Wave 2b (CR 2026-12-25): the §5.4 listen toggle (<c>POST /api/voice/todo-listen</c>)
/// is RETIRED — AudioTodoService stays registered but DORMANT (nothing arms it, no
/// capture runs). <c>POST /api/voice/system-audio</c> stays as a persisted SETTING
/// (inert while the feature is dormant — it only configures capture that never starts).
/// </summary>
public static class VoiceTodoEndpoints
{
    public static IEndpointRouteBuilder MapVoiceTodoEndpoints(this RouteGroupBuilder api)
    {
        // (Wave 2b: the POST /voice/todo-listen toggle route is REMOVED — AudioTodo
        // is dormant; nothing calls SetEnabledAsync anymore.)

        // -- §5.4 "Include system audio" opt-in (persisted, default off) -----------------------
        //    Inert while AudioTodo is dormant (Wave 2b) — kept as the persisted-setting
        //    surface so the setting survives the toggle retirement.
        api.MapPost("/voice/system-audio", async (
            [FromBody] VoiceTodoListenRequestDto? dto,
            AudioTodoService audioTodo,
            WorklogInteractionLogger? interaction,
            CancellationToken ct) =>
        {
            if (dto?.Enabled is not { } include)
                return Results.BadRequest(new { error = "'enabled' (true/false) is required" });
            try
            {
                var result = await audioTodo.SetIncludeSystemAudioAsync(include, ct);

                // §6.1 Wave 3a: a settings change is a user interaction.
                if (interaction is not null)
                    await interaction.LogAsync(WorklogEntryRecord.KindInteraction,
                        $"system-audio setting: {include}");

                return Results.Json(ToDto(result));
            }
            catch (NotSupportedException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status501NotImplemented);
            }
        });

        // -- voice proposals (§5.4 one-click accept/edit/reject) ------------------------------
        api.MapGet("/voice/proposals", async (
            string? status,
            VoiceTodoProposalService proposals,
            CancellationToken ct) =>
        {
            if (!string.IsNullOrWhiteSpace(status) &&
                !VoiceProposalStatus.All.Contains(status.Trim(), StringComparer.Ordinal))
            {
                return Results.BadRequest(new
                {
                    error = $"status must be one of: {string.Join(", ", VoiceProposalStatus.All)}",
                });
            }

            var rows = await proposals.ListAsync(
                string.IsNullOrWhiteSpace(status) ? null : status.Trim(), limit: 200, ct);
            return Results.Json(rows.Select(ToDto).ToList());
        });

        api.MapPost("/voice/proposals/{id}/accept", async (
            string id,
            VoiceTodoProposalService proposals,
            CancellationToken ct) =>
        {
            try
            {
                var proposal = await proposals.AcceptAsync(id, ct);
                return Results.Json(new VoiceProposalAcceptResultDto(
                    ToDto(proposal), proposal.TodoId ?? string.Empty));
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound(new { error = $"voice proposal '{id}' not found" });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status409Conflict);
            }
        });

        api.MapPost("/voice/proposals/{id}/reject", async (
            string id,
            VoiceTodoProposalService proposals,
            CancellationToken ct) =>
        {
            try
            {
                var proposal = await proposals.RejectAsync(id, ct);
                return Results.Json(ToDto(proposal));
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound(new { error = $"voice proposal '{id}' not found" });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status409Conflict);
            }
        });

        api.MapPatch("/voice/proposals/{id}", async (
            string id,
            [FromBody] VoiceProposalEditDto dto,
            VoiceTodoProposalService proposals,
            CancellationToken ct) =>
        {
            try
            {
                var proposal = await proposals.EditAsync(id, dto.Title, dto.Notes, dto.Due, ct);
                return Results.Json(ToDto(proposal));
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound(new { error = $"voice proposal '{id}' not found" });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status409Conflict);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // -- transcript FTS search (§6.7 transcripts_fts) --------------------------------------
        api.MapGet("/search/transcripts", async (
            string? q,
            int? limit,
            VoiceTodoRepository transcripts,
            CancellationToken ct) =>
        {
            // Same sanitizing discipline as /api/search/messages: nothing usable left
            // means an empty result set, never an FTS syntax error.
            var query = ApiEndpoints.SanitizeFtsQuery(q);
            if (query is null)
                return Results.Json(Array.Empty<TranscriptSearchDto>());

            var rows = await transcripts.SearchTranscriptsAsync(
                query, Math.Clamp(limit ?? 50, 1, 200), ct);
            return Results.Json(rows.Select(r => new TranscriptSearchDto(
                r.Id, r.Text, r.Language,
                ParseTimestamp(r.StartedAt), ParseTimestamp(r.EndedAt))).ToList());
        });

        return api;
    }

    private static AudioTodoDto ToDto(AudioTodoStateSnapshot snapshot) =>
        new(snapshot.Enabled, snapshot.Capturing, snapshot.LastChunkAt,
            snapshot.SttAvailable, snapshot.Language,
            snapshot.IncludeSystemAudio, snapshot.SystemAudioAvailable,
            snapshot.CaptureError, snapshot.SystemAudioError);

    private static VoiceProposalDto ToDto(VoiceProposal proposal) =>
        new(proposal.Id, proposal.Status, proposal.Title, proposal.Notes, proposal.Due,
            proposal.TranscriptIds, proposal.TranscriptExcerpt, proposal.TodoId,
            proposal.CreatedAt, proposal.DecidedAt);

    private static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : DateTimeOffset.MinValue;
}
