using Microsoft.Data.Sqlite;

namespace Eva.Backend.Services.Storage;

/// <summary>A worklog entry (worklog_entries cache table, §6.7; durable form: JSONL in vault worklog/).</summary>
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
    string? ExportedWikiPath);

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
                                        exported_jira_id, exported_wiki_path)
            VALUES ($id, $started, $ended, $project, $task, $activity, $source,
                    $window, $process, $confidence, $notes, $jira, $wiki)
            ON CONFLICT(id) DO UPDATE SET
              started_at = excluded.started_at, ended_at = excluded.ended_at,
              project = excluded.project, task = excluded.task, activity = excluded.activity,
              source = excluded.source, window_title = excluded.window_title,
              process_name = excluded.process_name, confidence = excluded.confidence,
              notes = excluded.notes, exported_jira_id = excluded.exported_jira_id,
              exported_wiki_path = excluded.exported_wiki_path;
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
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<WorklogEntryRow>> SearchAsync(string query, int limit = 100, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT w.id, w.started_at, w.ended_at, w.project, w.task, w.activity, w.source,
                   w.window_title, w.process_name, w.confidence, w.notes,
                   w.exported_jira_id, w.exported_wiki_path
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
                reader.IsDBNull(12) ? null : reader.GetString(12)));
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
}
