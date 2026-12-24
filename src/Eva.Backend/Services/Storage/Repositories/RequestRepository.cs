using Microsoft.Data.Sqlite;

namespace Eva.Backend.Services.Storage;

/// <summary>
/// A cached request row (<c>requests</c>, §6.7 schema v7). The durable form is the
/// request data folder (<c>requests/&lt;Type&gt;/Data/yyyy/MM/dd/#####/</c>); rows are
/// the rebuildable mirror — the vault is the source of truth. <paramref name="Path"/>
/// is the vault-relative data folder. Key: (TaskType, Id) — §6.10 sequences are per
/// task type per day, so Id alone is not globally unique.
/// </summary>
public sealed record RequestRow(
    string Id,
    string TaskType,
    string Path,
    string? ExternalId,
    string Status,
    string? Priority,
    string? Subject,
    string? CreatedAt,
    string? UpdatedAt,
    string? SourceRef = null);

/// <summary>
/// A cached pipeline action (<c>request_actions</c>, §6.7 schema v7) — the mirror of one
/// <c>action-NN.md</c> in a request data folder. <paramref name="Outcome"/> holds the
/// Result-section text (filled by the executor). The key is (TaskType, RequestId, Id):
/// action ids are unique only within a request, request ids only within a task type.
/// </summary>
public sealed record RequestActionRow(
    string Id,
    string TaskType,
    string RequestId,
    string Skill,
    string Status,
    string? Summary,
    string? ApprovedAt,
    string? ExecutedAt,
    string? Outcome);

/// <summary>A cached vault skill contract (<c>skills</c>, §6.7 schema v7 — mirror of
/// <c>skills/&lt;Name&gt;/Skill.md</c> frontmatter).</summary>
public sealed record SkillRow(
    string Name,
    string Path,
    string? Purpose,
    string? WhenToUse,
    string? TaskTypes,
    string ImplementedBy);

/// <summary>
/// Request-pipeline cache CRUD (§6.7 schema v7, Phase 10B). The vault (pointer workflow
/// folders + data folders) is the source of truth; these rows are the rebuildable mirror
/// that backs <c>GET /api/requests</c> list/filter/paging without a vault scan per query.
/// </summary>
public sealed class RequestRepository : CacheRepositoryBase
{
    private const string RequestSelectColumns = """
        SELECT id, task_type, path, external_id, status, priority, subject, created_at, updated_at, source_ref
        FROM requests
        """;

    public RequestRepository(EvaCache cache) : base(cache) { }

    // -- requests ------------------------------------------------------------------------------

    public async Task<RequestRow?> GetAsync(
        string taskType, string id, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = RequestSelectColumns +
            " WHERE task_type = $taskType AND id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$taskType", taskType);
        cmd.Parameters.AddWithValue("$id", id);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadRequest(reader) : null;
    }

    /// <summary>
    /// Filtered, paginated list (newest-first). Null filters are no-ops; the caller
    /// validates the filter values before calling. <paramref name="sourceRef"/> matches
    /// the cached <c>source_ref</c> (the <c>metadata.json source.reference</c> value)
    /// exactly (Phase 10D-2a — the 10D-2b review bands address requests by their source
    /// reference, e.g. a todo id or a transcript id).
    /// </summary>
    public async Task<IReadOnlyList<RequestRow>> QueryAsync(
        string? taskType,
        string? status,
        string? sourceRef,
        int offset,
        int limit,
        CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        var sql = new System.Text.StringBuilder(RequestSelectColumns + " WHERE 1 = 1");
        if (taskType is not null)
        {
            sql.Append(" AND task_type = $taskType");
            cmd.Parameters.AddWithValue("$taskType", taskType);
        }
        if (status is not null)
        {
            sql.Append(" AND status = $status");
            cmd.Parameters.AddWithValue("$status", status);
        }
        if (sourceRef is not null)
        {
            sql.Append(" AND source_ref = $sourceRef");
            cmd.Parameters.AddWithValue("$sourceRef", sourceRef);
        }
        sql.Append(" ORDER BY created_at DESC, id DESC LIMIT $limit OFFSET $offset;");
        cmd.Parameters.AddWithValue("$limit", limit);
        cmd.Parameters.AddWithValue("$offset", offset);

        cmd.CommandText = sql.ToString();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<RequestRow>();
        while (await reader.ReadAsync(ct))
            rows.Add(ReadRequest(reader));
        return rows;
    }

    /// <summary>
    /// The most recent <c>subject</c> values of a task type (newest-first, capped) —
    /// the voice-extraction dedupe window over Voice requests (Phase 10D-2a: re-spoken
    /// utterances must not duplicate an existing Voice request).
    /// </summary>
    public async Task<IReadOnlyList<string>> QueryRecentSubjectsAsync(
        string taskType, int limit, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT subject FROM requests
            WHERE task_type = $taskType AND subject IS NOT NULL
            ORDER BY created_at DESC, id DESC LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$taskType", taskType);
        cmd.Parameters.AddWithValue("$limit", limit);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var subjects = new List<string>();
        while (await reader.ReadAsync(ct))
            subjects.Add(reader.GetString(0));
        return subjects;
    }

    /// <summary>
    /// True when a request of <paramref name="taskType"/> already carries
    /// <paramref name="sourceRef"/> (any status) — the producer idempotence check
    /// (Phase 10D-2a: one TodoFollowUp request per todo, one Voice request per source
    /// reference). Backed by the cached <c>source_ref</c> column (no vault scan).
    /// </summary>
    public async Task<bool> ExistsBySourceRefAsync(
        string taskType, string sourceRef, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT 1 FROM requests
            WHERE task_type = $taskType AND source_ref = $sourceRef LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$taskType", taskType);
        cmd.Parameters.AddWithValue("$sourceRef", sourceRef);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    public async Task UpsertAsync(RequestRow row, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO requests(id, task_type, path, external_id, status, priority, subject,
                created_at, updated_at, source_ref)
            VALUES ($id, $taskType, $path, $externalId, $status, $priority, $subject,
                    $created, $updated, $sourceRef)
            ON CONFLICT(task_type, id) DO UPDATE SET
              path = excluded.path,
              external_id = excluded.external_id, status = excluded.status,
              priority = excluded.priority, subject = excluded.subject,
              created_at = excluded.created_at, updated_at = excluded.updated_at,
              source_ref = excluded.source_ref;
            """;
        cmd.Parameters.AddWithValue("$id", row.Id);
        cmd.Parameters.AddWithValue("$taskType", row.TaskType);
        cmd.Parameters.AddWithValue("$path", row.Path);
        AddParam(cmd, "$externalId", row.ExternalId);
        cmd.Parameters.AddWithValue("$status", row.Status);
        AddParam(cmd, "$priority", row.Priority);
        AddParam(cmd, "$subject", row.Subject);
        AddParam(cmd, "$created", row.CreatedAt);
        AddParam(cmd, "$updated", row.UpdatedAt);
        AddParam(cmd, "$sourceRef", row.SourceRef);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // No DeleteAsync here (review 10B-MINOR-7): request rows are never deleted — the
    // data folder is the permanent audit record (§6.10) and the cache rebuild
    // (VaultCacheBuilder) replaces the mirror with raw SQL inside one transaction.
    // A stale row self-heals on the next rebuild; deleting mirror rows would only
    // hide vault state.

    // -- request actions ---------------------------------------------------------------------------

    public async Task<IReadOnlyList<RequestActionRow>> GetActionsAsync(
        string taskType, string requestId, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, task_type, request_id, skill, status, summary, approved_at, executed_at, outcome
            FROM request_actions WHERE task_type = $taskType AND request_id = $requestId
            ORDER BY id;
            """;
        cmd.Parameters.AddWithValue("$taskType", taskType);
        cmd.Parameters.AddWithValue("$requestId", requestId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<RequestActionRow>();
        while (await reader.ReadAsync(ct))
            rows.Add(new RequestActionRow(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4),
                Nullable(reader, 5), Nullable(reader, 6), Nullable(reader, 7), Nullable(reader, 8)));
        return rows;
    }

    /// <summary>
    /// Bulk variant for the LIST view (Phase 10D-2b): one query for a whole page of
    /// requests — the (task_type, request_id) PAIR is the key because request ids are
    /// only unique WITHIN a task type (§6.10). Empty keys → empty result.
    /// </summary>
    public async Task<IReadOnlyList<RequestActionRow>> GetActionsByKeysAsync(
        IReadOnlyList<(string TaskType, string RequestId)> keys, CancellationToken ct = default)
    {
        if (keys.Count == 0)
            return [];

        await using var conn = Open();
        var sql = new System.Text.StringBuilder(
            "SELECT id, task_type, request_id, skill, status, summary, approved_at, executed_at, outcome " +
            "FROM request_actions WHERE ");
        for (var i = 0; i < keys.Count; i++)
        {
            if (i > 0) sql.Append(" OR ");
            sql.Append($"(task_type = $tt{i} AND request_id = $rid{i})");
        }
        sql.Append(" ORDER BY task_type, request_id, id;");

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql.ToString();
        for (var i = 0; i < keys.Count; i++)
        {
            cmd.Parameters.AddWithValue($"$tt{i}", keys[i].TaskType);
            cmd.Parameters.AddWithValue($"$rid{i}", keys[i].RequestId);
        }
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<RequestActionRow>();
        while (await reader.ReadAsync(ct))
            rows.Add(new RequestActionRow(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4),
                Nullable(reader, 5), Nullable(reader, 6), Nullable(reader, 7), Nullable(reader, 8)));
        return rows;
    }

    public async Task UpsertActionAsync(RequestActionRow row, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO request_actions(id, task_type, request_id, skill, status, summary,
                approved_at, executed_at, outcome)
            VALUES ($id, $taskType, $requestId, $skill, $status, $summary,
                    $approvedAt, $executedAt, $outcome)
            ON CONFLICT(task_type, request_id, id) DO UPDATE SET
              skill = excluded.skill, status = excluded.status,
              summary = excluded.summary, approved_at = excluded.approved_at,
              executed_at = excluded.executed_at, outcome = excluded.outcome;
            """;
        cmd.Parameters.AddWithValue("$id", row.Id);
        cmd.Parameters.AddWithValue("$taskType", row.TaskType);
        AddParam(cmd, "$requestId", row.RequestId);
        cmd.Parameters.AddWithValue("$skill", row.Skill);
        cmd.Parameters.AddWithValue("$status", row.Status);
        AddParam(cmd, "$summary", row.Summary);
        AddParam(cmd, "$approvedAt", row.ApprovedAt);
        AddParam(cmd, "$executedAt", row.ExecutedAt);
        AddParam(cmd, "$outcome", row.Outcome);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // No DeleteActionsAsync here (review 10B-MINOR-7): action rows are never deleted —
    // the action files live forever in the request data folder (§6.10) and the rebuild
    // re-imports them wholesale.

    // -- skills (§6.10 vault skill contracts — mirror only in 10B; discovery is 10C) ----------------

    // No UpsertSkillAsync here (review 10B-MINOR-7): the skills mirror is written by
    // VaultCacheBuilder's rebuild (raw SQL, one transaction); nothing else consumes it
    // yet — 10C's skill discovery reads the rebuild output. Re-add the method together
    // with its first caller (no speculative API surface).

    // -- mapping -----------------------------------------------------------------------------------

    private static RequestRow ReadRequest(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2),
        Nullable(r, 3), r.GetString(4), Nullable(r, 5), Nullable(r, 6),
        Nullable(r, 7), Nullable(r, 8), Nullable(r, 9));

    private static void AddParam(SqliteCommand cmd, string name, string? value) =>
        cmd.Parameters.AddWithValue(name, (object?)value ?? DBNull.Value);

    private static string? Nullable(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
}