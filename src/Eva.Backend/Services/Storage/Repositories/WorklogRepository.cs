using Eva.Backend.Services.Worklog;
using Microsoft.Data.Sqlite;

namespace Eva.Backend.Services.Storage;

/// <summary>A worklog entry (worklog_entries cache table, §6.7; durable form: JSONL in vault worklog/).
/// Wave 3a (CR 2026-12-25): <see cref="Kind"/> (legacy NULL reads as "activity" — the §6.1
/// tolerant read), <see cref="JiraTicket"/> (the Tempo anchor, §6.1) and <see cref="CapturePath"/>
/// (the OUTSIDE-the-vault idle-capture PNG reference, §6.1 retention) joined the row.</summary>
public sealed record WorklogEntryRow(
    string Id,
    string StartedAt,
    string? EndedAt,
    string? Project,
    string? Task,
    string? Activity,
    string Source,
    string? WindowTitle,
    string? ProcessName,
    double? Confidence,
    string? Notes,
    string? ExportedJiraId,
    string? ExportedWikiPath,
    string Kind,
    string? JiraTicket,
    string? CapturePath);

/// <summary>A work segment or break (segments cache table, §6.7 / §6.1).</summary>
public sealed record SegmentRow(
    string Id, string Kind, string StartedAt, string? EndedAt, string Trigger);

public sealed class WorklogRepository : CacheRepositoryBase
{
    public WorklogRepository(EvaCache cache) : base(cache) { }

    public async Task UpsertEntryAsync(WorklogEntryRow entry, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO worklog_entries(id, started_at, ended_at, project, task, activity, source,
                                        window_title, process_name, confidence, notes,
                                        exported_jira_id, exported_wiki_path,
                                        kind, jira_ticket, capture_path)
            VALUES ($id, $started, $ended, $project, $task, $activity, $source,
                    $window, $process, $confidence, $notes, $jira, $wiki,
                    $kind, $jiraTicket, $capturePath)
            ON CONFLICT(id) DO UPDATE SET
              started_at = excluded.started_at, ended_at = excluded.ended_at,
              project = excluded.project, task = excluded.task, activity = excluded.activity,
              source = excluded.source, window_title = excluded.window_title,
              process_name = excluded.process_name, confidence = excluded.confidence,
              notes = excluded.notes, exported_jira_id = excluded.exported_jira_id,
              exported_wiki_path = excluded.exported_wiki_path,
              kind = excluded.kind, jira_ticket = excluded.jira_ticket,
              capture_path = excluded.capture_path;
            """;
        cmd.Parameters.AddWithValue("$id", entry.Id);
        cmd.Parameters.AddWithValue("$started", entry.StartedAt);
        cmd.Parameters.AddWithValue("$ended", (object?)entry.EndedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$project", (object?)entry.Project ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$task", (object?)entry.Task ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$activity", (object?)entry.Activity ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$source", entry.Source);
        cmd.Parameters.AddWithValue("$window", (object?)entry.WindowTitle ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$process", (object?)entry.ProcessName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$confidence", (object?)entry.Confidence ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$notes", (object?)entry.Notes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$jira", (object?)entry.ExportedJiraId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$wiki", (object?)entry.ExportedWikiPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$kind", WorklogEntryRecord.NormalizeKind(entry.Kind));
        cmd.Parameters.AddWithValue("$jiraTicket", (object?)entry.JiraTicket ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$capturePath", (object?)entry.CapturePath ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<WorklogEntryRow>> SearchAsync(string query, int limit = 100, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT w.id, w.started_at, w.ended_at, w.project, w.task, w.activity, w.source,
                   w.window_title, w.process_name, w.confidence, w.notes,
                   w.exported_jira_id, w.exported_wiki_path,
                   w.kind, w.jira_ticket, w.capture_path
            FROM worklog_fts f
            JOIN worklog_entries w ON w.rowid = f.rowid
            WHERE worklog_fts MATCH $q
            ORDER BY rank
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$q", query);
        cmd.Parameters.AddWithValue("$limit", limit);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<WorklogEntryRow>();
        while (await reader.ReadAsync(ct))
        {
            result.Add(new WorklogEntryRow(
                reader.GetString(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetDouble(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.IsDBNull(12) ? null : reader.GetString(12),
                reader.IsDBNull(13) ? WorklogEntryRecord.KindActivity : reader.GetString(13),
                reader.IsDBNull(14) ? null : reader.GetString(14),
                reader.IsDBNull(15) ? null : reader.GetString(15)));
        }
        return result;
    }

    public async Task UpsertSegmentAsync(SegmentRow segment, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO segments(id, kind, started_at, ended_at, trigger)
            VALUES ($id, $kind, $started, $ended, $trigger)
            ON CONFLICT(id) DO UPDATE SET
              kind = excluded.kind, ended_at = excluded.ended_at, trigger = excluded.trigger;
            """;
        cmd.Parameters.AddWithValue("$id", segment.Id);
        cmd.Parameters.AddWithValue("$kind", segment.Kind);
        cmd.Parameters.AddWithValue("$started", segment.StartedAt);
        cmd.Parameters.AddWithValue("$ended", (object?)segment.EndedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$trigger", segment.Trigger);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Fetches one entry by its durable vault id (null when absent).</summary>
    public async Task<WorklogEntryRow?> GetAsync(string id, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = SelectColumns + " WHERE id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", id);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadEntry(reader) : null;
    }

    /// <summary>
    /// Range/filter query for the Work Log tab (§5.5 tab 2). Filters are inclusive on
    /// started_at; null parameters are no-ops. ISO-8601 "O" strings sort
    /// lexicographically = chronologically (all pipeline timestamps are UTC).
    /// <paramref name="kind"/> filters the §6.1 entry kind (Wave 3a — the WorkLog tab's
    /// kind facet); null = all kinds.
    /// </summary>
    public async Task<IReadOnlyList<WorklogEntryRow>> QueryAsync(
        DateTimeOffset? from, DateTimeOffset? to, string? activity, string? project,
        string? kind = null, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        // "\n" separator: the SelectColumns raw literal carries no trailing newline —
        // without it the table name and WHERE would fuse into one token.
        cmd.CommandText = SelectColumns + "\n" + """
            WHERE ($from IS NULL OR started_at >= $from)
              AND ($to IS NULL OR started_at <= $to)
              AND ($activity IS NULL OR activity = $activity)
              AND ($project IS NULL OR project = $project)
              AND ($kind IS NULL OR kind = $kind)
            ORDER BY started_at;
            """;
        cmd.Parameters.AddWithValue("$from", from is null ? DBNull.Value : from.Value.ToUniversalTime().ToString("O"));
        cmd.Parameters.AddWithValue("$to", to is null ? DBNull.Value : to.Value.ToUniversalTime().ToString("O"));
        cmd.Parameters.AddWithValue("$activity", (object?)activity ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$project", (object?)project ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$kind", string.IsNullOrWhiteSpace(kind) ? DBNull.Value : kind);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<WorklogEntryRow>();
        while (await reader.ReadAsync(ct))
            result.Add(ReadEntry(reader));
        return result;
    }

    /// <summary>Segment/break timeline query (§5.4), ordered by start.</summary>
    public async Task<IReadOnlyList<SegmentRow>> GetSegmentsAsync(
        DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, kind, started_at, ended_at, trigger
            FROM segments
            WHERE ($from IS NULL OR started_at >= $from)
              AND ($to IS NULL OR started_at <= $to)
            ORDER BY started_at;
            """;
        cmd.Parameters.AddWithValue("$from", from is null ? DBNull.Value : from.Value.ToUniversalTime().ToString("O"));
        cmd.Parameters.AddWithValue("$to", to is null ? DBNull.Value : to.Value.ToUniversalTime().ToString("O"));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<SegmentRow>();
        while (await reader.ReadAsync(ct))
        {
            result.Add(new SegmentRow(
                reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4)));
        }
        return result;
    }

    private const string SelectColumns = """
        SELECT id, started_at, ended_at, project, task, activity, source,
               window_title, process_name, confidence, notes,
               exported_jira_id, exported_wiki_path,
               kind, jira_ticket, capture_path
        FROM worklog_entries
        """;

    private static WorklogEntryRow ReadEntry(Microsoft.Data.Sqlite.SqliteDataReader reader) => new(
        reader.GetString(0), reader.GetString(1),
        reader.IsDBNull(2) ? null : reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.IsDBNull(8) ? null : reader.GetString(8),
        reader.IsDBNull(9) ? null : reader.GetDouble(9),
        reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.IsDBNull(11) ? null : reader.GetString(11),
        reader.IsDBNull(12) ? null : reader.GetString(12),
        // v10 (Wave 3a): legacy rows carry NULL kind — the §6.1 tolerant read defaults
        // them to "activity" (the pre-Wave-3 always-on tick entries).
        reader.IsDBNull(13) ? WorklogEntryRecord.KindActivity : reader.GetString(13),
        reader.IsDBNull(14) ? null : reader.GetString(14),
        reader.IsDBNull(15) ? null : reader.GetString(15));
}
