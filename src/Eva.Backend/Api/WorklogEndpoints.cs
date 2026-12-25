using System.Globalization;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Worklog;
using Microsoft.AspNetCore.Mvc;

namespace Eva.Backend.Api;

/// <summary>
/// Worklog API surface (§5.5 tab 2 Work Log, §6.1 pipeline triggers,
/// §6.7 batched sync). Mapped under /api by <see cref="ApiEndpoints.MapEvaApi"/> — it
/// rides the existing loopback bind + <see cref="LocalOriginMiddleware"/> discipline
/// (§9) like every other endpoint. All JSON is camelCase (ASP.NET defaults).
///
/// Wave 2b (CR 2026-12-25): the §5.4 recording-toggle route
/// (<c>POST /api/state/recording/screen</c>) is RETIRED — the worklog pipeline is
/// interim always-on and segments are derived from the activity stream, not a user
/// toggle. Wave 3 replaces the interim behavior with the
/// interaction/inactivity/idle-capture kinds.
/// </summary>
public static class WorklogEndpoints
{
    public static IEndpointRouteBuilder MapWorklogEndpoints(this RouteGroupBuilder api)
    {
        // -- Work Log tab reads (§5.5 tab 2) ----------------------------------------------

        api.MapGet("/worklog", async (
            string? from,
            string? to,
            string? activity,
            string? project,
            string? kind,
            WorklogQueryService worklog,
            CancellationToken ct) =>
        {
            if (!TryParseRange(from, to, out var fromTs, out var toTs, out var error))
                return Results.BadRequest(new { error });

            // Empty-string filters bind to NULL (unfiltered) — an empty `activity=` must
            // not become `WHERE activity = ''` (QA phase4 MAJOR, second facet).
            // Review NIT: a NON-empty kind outside the §6.1 vocabulary is a client bug
            // → 400 (silently returning an empty 200 hides the typo).
            var kindNorm = string.IsNullOrWhiteSpace(kind) ? null : kind.Trim().ToLowerInvariant();
            if (kindNorm is not null && !WorklogEntryRecord.AllKinds.Contains(kindNorm, StringComparer.Ordinal))
                return Results.BadRequest(new
                {
                    error = $"unknown kind '{kind}' — expected one of: {string.Join(", ", WorklogEntryRecord.AllKinds)}",
                });

            var rows = await worklog.GetEntriesAsync(
                fromTs, toTs,
                string.IsNullOrWhiteSpace(activity) ? null : activity,
                string.IsNullOrWhiteSpace(project) ? null : project,
                kindNorm,
                ct);
            var spans = WorklogQueryService.DeriveSpans(rows);

            // Day-grouped by the UTC date of the entry start (the ISO "O" prefix).
            var days = new List<WorklogDayGroupDto>();
            string? currentDate = null;
            List<WorklogEntryDto>? currentEntries = null;
            foreach (var row in rows)
            {
                var day = row.StartedAt.Length >= 10 ? row.StartedAt[..10] : row.StartedAt;
                if (!string.Equals(day, currentDate, StringComparison.Ordinal))
                {
                    if (currentEntries is not null)
                        days.Add(new WorklogDayGroupDto(currentDate!, currentEntries));
                    currentDate = day;
                    currentEntries = [];
                }
                currentEntries!.Add(ToDto(row));
            }
            if (currentEntries is not null)
                days.Add(new WorklogDayGroupDto(currentDate!, currentEntries));

            return Results.Json(new WorklogListDto(
                days,
                spans.Select(s => new WorklogSpanDto(
                    s.Project, s.Task, s.StartedAt, s.EndedAt, s.EntryCount, s.EntryIds)).ToList()));
        });

        api.MapGet("/worklog/segments", async (
            string? from,
            string? to,
            WorklogQueryService worklog,
            CancellationToken ct) =>
        {
            if (!TryParseRange(from, to, out var fromTs, out var toTs, out var error))
                return Results.BadRequest(new { error });

            var rows = await worklog.GetSegmentsAsync(fromTs, toTs, ct);
            return Results.Json(new WorklogSegmentsDto(rows.Select(s => new WorklogSegmentDto(
                s.Id, s.Kind,
                DateTimeOffset.Parse(s.StartedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                s.EndedAt is null
                    ? null
                    : DateTimeOffset.Parse(s.EndedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                s.Trigger)).ToList()));
        });

        api.MapGet("/worklog/export", async (
            string? format,
            string? from,
            string? to,
            string? kind,
            WorklogQueryService worklog,
            CancellationToken ct) =>
        {
            if (!TryParseRange(from, to, out var fromTs, out var toTs, out var error))
                return Results.BadRequest(new { error });

            var fmt = (format ?? "markdown").Trim().ToLowerInvariant();
            if (fmt is not ("markdown" or "csv"))
                return Results.BadRequest("format must be 'markdown' or 'csv'");

            // Review NIT (export kind facet): the kind filter passes through when given
            // (same vocabulary + 400 shape as the list endpoint; empty = unfiltered).
            var kindNorm = string.IsNullOrWhiteSpace(kind) ? null : kind.Trim().ToLowerInvariant();
            if (kindNorm is not null && !WorklogEntryRecord.AllKinds.Contains(kindNorm, StringComparer.Ordinal))
                return Results.BadRequest(new
                {
                    error = $"unknown kind '{kind}' — expected one of: {string.Join(", ", WorklogEntryRecord.AllKinds)}",
                });

            var rows = await worklog.GetEntriesAsync(fromTs, toTs, activity: null, project: null, kind: kindNorm, ct);

            var (contentType, extension) = fmt == "csv"
                ? ("text/csv; charset=utf-8", "csv")
                : ("text/markdown; charset=utf-8", "md");
            var filename = ExportFilename(fromTs, toTs, extension);
            var content = fmt == "csv" ? WorklogQueryService.ToCsv(rows) : WorklogQueryService.ToMarkdown(rows);

            return Results.File(
                System.Text.Encoding.UTF8.GetBytes(content),
                contentType,
                filename);
        });

        // -- manual entry (§6.1 "Add to worklog", Wave 3a) -------------------------------------
        //    The Wave-4 widget action and the WorkLog tab both post here: a user-written
        //    entry of kind `manual` (text required, jiraTicket optional). Vault-first +
        //    cache mirror + SSE `worklog-updated` happen inside the session service under
        //    the same gate as ticks/edits.

        api.MapPost("/worklog", async (
            [FromBody] WorklogEntryCreateDto dto,
            WorklogSessionService session,
            CancellationToken ct) =>
        {
            WorklogEntryRow created;
            try
            {
                created = await session.AddManualEntryAsync(dto, ct);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            return Results.Created($"/api/worklog/{created.Id}", ToDto(created));
        });

        // -- user review/edit (§6.7 user-owned partition) ----------------------------------
        //    The WHOLE edit runs inside WorklogSessionService.EditEntryAsync under the
        //    session gate (review M1): cache-read → validate → vault-write → open-entry
        //    sync → SSE publish happen as ONE serialized step, so a concurrent tick can
        //    never interleave a stale vault write that would clobber the user's edit.

        api.MapPatch("/worklog/{id}", async (
            string id,
            [FromBody] WorklogEntryPatchDto dto,
            WorklogSessionService session,
            CancellationToken ct) =>
        {
            WorklogEntryRow? updated;
            try
            {
                updated = await session.EditEntryAsync(id, dto, ct);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            if (updated is null)
                return Results.NotFound(new { error = $"worklog entry '{id}' not found" });

            return Results.Json(ToDto(updated));
        });

        // -- explicit batched vault commit (§6.7) -------------------------------------------

        api.MapPost("/worklog/sync", async (
            WorklogVaultService vault,
            CancellationToken ct) =>
        {
            var commit = await vault.SyncAsync(ct);
            return Results.Json(new WorklogSyncDto(commit is not null, commit));
        });

        return api;
    }

    // -- helpers ---------------------------------------------------------------------------

    private static WorklogEntryDto ToDto(WorklogEntryRow row) => new(
        row.Id,
        DateTimeOffset.Parse(row.StartedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        row.EndedAt is null
            ? null
            : DateTimeOffset.Parse(row.EndedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        row.Project, row.Task, row.Activity, row.Source, row.WindowTitle, row.ProcessName,
        row.Confidence, row.Notes,
        // v10 (Wave 3a, §6.1): kind/jiraTicket/capturePath on the API surface — the
        // repository's tolerant read already defaults a legacy NULL kind to "activity".
        row.Kind, row.JiraTicket, row.CapturePath);

    private static bool TryParseRange(
        string? from, string? to, out DateTimeOffset? fromTs, out DateTimeOffset? toTs, out string? error)
    {
        fromTs = null;
        toTs = null;
        error = null;

        // Empty/whitespace query params mean "unfiltered" — the Blazor client and any
        // hand-rolled caller may send `to=` for an unset bound (QA phase4 MAJOR: the
        // Work Log tab 400'd on its own empty params). Absent == whitespace == no bound.
        if (!string.IsNullOrWhiteSpace(from))
        {
            if (!DateTimeOffset.TryParse(
                    from, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var f))
            {
                error = "from must be an ISO-8601 timestamp";
                return false;
            }
            fromTs = f;
        }

        if (!string.IsNullOrWhiteSpace(to))
        {
            if (!DateTimeOffset.TryParse(
                    to, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t))
            {
                error = "to must be an ISO-8601 timestamp";
                return false;
            }
            toTs = t;
        }

        return true;
    }

    private static string ExportFilename(DateTimeOffset? from, DateTimeOffset? to, string extension)
    {
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var range = from is null && to is null
            ? string.Empty
            : $"-{(from?.ToString("yyyyMMdd", CultureInfo.InvariantCulture) ?? "start")}_{(to?.ToString("yyyyMMdd", CultureInfo.InvariantCulture) ?? "end")}";
        return $"worklog{range}-{stamp}.{extension}";
    }
}
