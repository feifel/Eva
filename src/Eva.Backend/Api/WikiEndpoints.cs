using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Wiki;
using Eva.Backend.Services.Worklog;
using Microsoft.AspNetCore.Mvc;

namespace Eva.Backend.Api;

/// <summary>
/// Wiki API surface (§5.5 tab 4, Phase 6): accepted-entry CRUD (manual entries save
/// directly accepted), the inbox review gate (list/detail/approve/discard), FTS5
/// search (accepted only — pending proposals are never searchable) and the
/// chat-context toggle. All durable (Git vault first, §6.7) with <c>wiki-updated</c>
/// SSE events (event-driven delivery, no polling). Mapped under /api by
/// <see cref="ApiEndpoints.MapEvaApi"/> — it rides the existing loopback bind +
/// <see cref="LocalOriginMiddleware"/> discipline (§9) like every other endpoint.
/// Error shape: <c>{ "error": "..." }</c>, consistent with the todo endpoints.
/// Route note: the literal <c>inbox</c>/<c>search</c> segments are registered BEFORE
/// the <c>{id}</c> catch-all — minimal API routing prefers literals, so
/// <c>GET /api/wiki/inbox</c> never matches <c>GET /api/wiki/{id}</c>.
/// </summary>
public static class WikiEndpoints
{
    public static IEndpointRouteBuilder MapWikiEndpoints(this RouteGroupBuilder api)
    {
        // -- search (literal segment — registered before /wiki/{id}) -------------------------
        api.MapGet("/wiki/search", async (
            string? q,
            int? limit,
            WikiService wiki,
            CancellationToken ct) =>
        {
            var result = await wiki.SearchAsync(q, limit ?? 50, ct);
            return Results.Json(new WikiSearchResponseDto(
                result.Hits.Select(h => new WikiSearchHitDto(h.Id, h.Title, h.Snippet, h.Score)).ToList(),
                result.SearchMode));
        });

        // -- inbox (literal segment — registered before /wiki/{id}) --------------------------
        api.MapGet("/wiki/inbox", async (WikiService wiki, CancellationToken ct) =>
        {
            var proposals = await wiki.ListInboxAsync(ct);
            return Results.Json(proposals.Select(ToInboxDto).ToList());
        });

        api.MapGet("/wiki/inbox/{id}", async (
            string id,
            WikiService wiki,
            CancellationToken ct) =>
        {
            var proposal = await wiki.GetInboxWithBodyAsync(id, ct);
            return proposal is null
                ? Results.NotFound(new { error = $"wiki inbox proposal '{id}' not found" })
                : Results.Json(new WikiInboxDetailDto(
                    proposal.Id, proposal.Title, proposal.Body, proposal.Tags,
                    proposal.Source, proposal.SourceContext, proposal.Confidence,
                    proposal.CreatedAt, proposal.UpdatedAt));
        });

        api.MapPost("/wiki/inbox/{id}/approve", async (
            string id,
            [FromBody] WikiApproveDto? dto,
            WikiService wiki,
            WorklogInteractionLogger? interaction,
            CancellationToken ct) =>
        {
            WikiEntry entry;
            try
            {
                var approved = await wiki.ApproveAsync(id, dto is null
                    ? null
                    : new WikiInboxApproveInput(dto.Title, dto.Tags, dto.Body), ct);
                if (approved is null)
                    return Results.NotFound(new { error = $"wiki inbox proposal '{id}' not found" });
                entry = approved;
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (WikiConflictException ex)
            {
                return Results.Json(new { error = ex.Message },
                    statusCode: StatusCodes.Status409Conflict);
            }
            catch (VaultException ex)
            {
                return Results.Json(new { error = ex.Message },
                    statusCode: StatusCodes.Status409Conflict);
            }

            // §6.1 Wave 3a: approving an inbox proposal is a user interaction.
            if (interaction is not null)
                await interaction.LogAsync(WorklogEntryRecord.KindInteraction,
                    $"wiki approve: {entry.Title}");

            return Results.Json(ToDto(entry));
        });

        api.MapPost("/wiki/inbox/{id}/discard", async (
            string id,
            WikiService wiki,
            CancellationToken ct) =>
        {
            var discarded = await wiki.DiscardAsync(id, ct);
            return discarded
                ? Results.NoContent()
                : Results.NotFound(new { error = $"wiki inbox proposal '{id}' not found" });
        });

        // -- accepted entries ------------------------------------------------------------------
        api.MapGet("/wiki", async (
            string? tag,
            string? q,
            string? sort,
            WikiService wiki,
            CancellationToken ct) =>
        {
            // Empty/whitespace filters mean "unfiltered" (Phase-4 rule — the Blazor
            // client may send empty params for unset filters: never 400 on those).
            var normalizedSort = string.IsNullOrWhiteSpace(sort) ? null : sort.Trim().ToLowerInvariant();
            if (normalizedSort is not null &&
                normalizedSort is not (WikiService.SortUpdated or WikiService.SortCreated or WikiService.SortTitle))
            {
                return Results.BadRequest(new { error =
                    $"unknown sort '{sort}' (expected one of: {WikiService.SortUpdated}, " +
                    $"{WikiService.SortCreated}, {WikiService.SortTitle})" });
            }

            var rows = await wiki.ListAsync(
                string.IsNullOrWhiteSpace(tag) ? null : tag.Trim(),
                string.IsNullOrWhiteSpace(q) ? null : q.Trim(),
                normalizedSort,
                ct);

            return Results.Json(rows.Select(ToDto).ToList());
        });

        api.MapGet("/wiki/{id}", async (
            string id,
            WikiService wiki,
            CancellationToken ct) =>
        {
            var entry = await wiki.GetAsync(id, ct);
            return entry is null
                ? Results.NotFound(new { error = $"wiki entry '{id}' not found" })
                : Results.Json(ToDto(entry));
        });

        api.MapPost("/wiki", async (
            [FromBody] WikiCreateDto dto,
            WikiService wiki,
            WorklogInteractionLogger? interaction,
            CancellationToken ct) =>
        {
            WikiSource source;
            try
            {
                source = WikiVocabulary.ParseSource(dto.Source);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            WikiEntry entry;
            try
            {
                entry = await wiki.CreateAsync(new WikiCreateInput(
                    dto.Title, dto.Body, dto.Tags, source), ct);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (VaultException ex)
            {
                // The (near-impossible) path-collision guard fired — surfaced, never
                // overwritten (same shape as the todo quick-add).
                return Results.Json(new { error = ex.Message },
                    statusCode: StatusCodes.Status409Conflict);
            }

            // §6.1 Wave 3a: creating a wiki entry is a user interaction.
            if (interaction is not null)
                await interaction.LogAsync(WorklogEntryRecord.KindInteraction,
                    $"wiki create: {entry.Title}");

            return Results.Created($"/api/wiki/{entry.Id}", ToDto(entry));
        });

        api.MapPatch("/wiki/{id}", async (
            string id,
            [FromBody] WikiPatchDto dto,
            WikiService wiki,
            WorklogInteractionLogger? interaction,
            CancellationToken ct) =>
        {
            WikiEntry? entry;
            try
            {
                entry = await wiki.PatchAsync(id, new WikiPatchInput(
                    dto.Title, dto.Body, dto.Tags, dto.Context, dto.ExpectedHash), ct);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (WikiConflictException ex)
            {
                // Client-side optimistic-concurrency token mismatched — 409, reload+retry.
                return Results.Json(new { error = ex.Message },
                    statusCode: StatusCodes.Status409Conflict);
            }
            catch (VaultException ex)
            {
                // Bounded conflict retries exhausted (external editor racing us) —
                // surfaced, never a silent clobber (§6.7).
                return Results.Json(new { error = ex.Message },
                    statusCode: StatusCodes.Status409Conflict);
            }

            if (entry is null)
                return Results.NotFound(new { error = $"wiki entry '{id}' not found" });

            // §6.1 Wave 3a: editing a wiki entry is a user interaction.
            if (interaction is not null)
                await interaction.LogAsync(WorklogEntryRecord.KindInteraction,
                    $"wiki edit: {id}");

            return Results.Json(ToDto(entry));
        });

        api.MapDelete("/wiki/{id}", async (
            string id,
            WikiService wiki,
            WorklogInteractionLogger? interaction,
            CancellationToken ct) =>
        {
            var deleted = await wiki.DeleteAsync(id, ct);
            if (!deleted)
                return Results.NotFound(new { error = $"wiki entry '{id}' not found" });

            // §6.1 Wave 3a: deleting a wiki entry is a user interaction.
            if (interaction is not null)
                await interaction.LogAsync(WorklogEntryRecord.KindInteraction,
                    $"wiki delete: {id}");

            return Results.NoContent();
        });

        // -- chat-context toggle (§5.5: "entries can be toggled as chat context") --------------
        //    A body with an explicit "context" value SETS it; NO body TOGGLES it.
        api.MapPost("/wiki/{id}/context", async (
            string id,
            [FromBody] WikiContextToggleDto? dto,
            WikiService wiki,
            CancellationToken ct) =>
        {
            WikiEntry? entry;
            try
            {
                entry = await wiki.SetContextAsync(id, dto?.Context, ct);
            }
            catch (VaultException ex)
            {
                return Results.Json(new { error = ex.Message },
                    statusCode: StatusCodes.Status409Conflict);
            }

            return entry is null
                ? Results.NotFound(new { error = $"wiki entry '{id}' not found" })
                : Results.Json(ToDto(entry));
        });

        return api;
    }

    // -- helpers -----------------------------------------------------------------------------------

    private static WikiEntryDto ToDto(WikiEntry entry) => new(
        entry.Id,
        entry.Title,
        entry.Body,
        entry.Tags,
        WikiVocabulary.ToWire(entry.Source),
        entry.Context,
        entry.CreatedAt,
        entry.UpdatedAt,
        entry.SourceContext,
        entry.Hash);

    private static WikiInboxDto ToInboxDto(WikiInboxProposal proposal) => new(
        proposal.Id,
        proposal.Title,
        proposal.Tags,
        proposal.Source,
        proposal.SourceContext,
        proposal.Confidence,
        proposal.CreatedAt,
        proposal.UpdatedAt);
}
