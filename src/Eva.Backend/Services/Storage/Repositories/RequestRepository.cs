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
    string? SourceRef = null,
    // -- Wave 5a v11: the todo projection (only populated for taskType "ToDo") ----------
    string? Body = null,
    string? SourceKind = null,
    string? TodoDue = null,
    bool? TodoDone = null,
    string? TodoProject = null,
    string? TodoAttKind = null,
    string? TodoAttMime = null,
    long? TodoAttSize = null,
    string? TodoAttName = null);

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
    string? Outcome,
    // -- Wave 5a v11: chat-confirm binding (payload conversationId key, §5.5) -----------
    string? ConversationId = null);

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
        SELECT id, task_type, path, external_id, status, priority, subject, created_at, updated_at, source_ref,
               body, source_kind, todo_due, todo_done, todo_project,
               todo_att_kind, todo_att_mime, todo_att_size, todo_att_name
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
        string taskType, int limit, string? sourceKind = null, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        // Wave 5a: optional source filter — the voice extraction dedupe window wants
        // ONLY the voice-originated ToDo requests (manual todos must not suppress a
        // re-spoken title).
        cmd.CommandText = sourceKind is null
            ? """
              SELECT subject FROM requests
              WHERE task_type = $taskType AND subject IS NOT NULL
              ORDER BY created_at DESC, id DESC LIMIT $limit;
              """
            : """
              SELECT subject FROM requests
              WHERE task_type = $taskType AND subject IS NOT NULL AND source_kind = $sourceKind
              ORDER BY created_at DESC, id DESC LIMIT $limit;
              """;
        cmd.Parameters.AddWithValue("$taskType", taskType);
        if (sourceKind is not null)
            cmd.Parameters.AddWithValue("$sourceKind", sourceKind);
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
        // body uses COALESCE(excluded.body, body): transition mirrors pass a NULL body
        // (the record carries no body) and must not clobber the mirrored text.
        cmd.CommandText = """
            INSERT INTO requests(id, task_type, path, external_id, status, priority, subject,
                created_at, updated_at, source_ref, body, source_kind,
                todo_due, todo_done, todo_project,
                todo_att_kind, todo_att_mime, todo_att_size, todo_att_name)
            VALUES ($id, $taskType, $path, $externalId, $status, $priority, $subject,
                    $created, $updated, $sourceRef, $body, $sourceKind,
                    $todoDue, $todoDone, $todoProject,
                    $todoAttKind, $todoAttMime, $todoAttSize, $todoAttName)
            ON CONFLICT(task_type, id) DO UPDATE SET
              path = excluded.path,
              external_id = excluded.external_id, status = excluded.status,
              priority = excluded.priority, subject = excluded.subject,
              created_at = excluded.created_at, updated_at = excluded.updated_at,
              source_ref = excluded.source_ref,
              body = COALESCE(excluded.body, body),
              source_kind = COALESCE(excluded.source_kind, source_kind),
              todo_due = excluded.todo_due, todo_done = excluded.todo_done,
              todo_project = excluded.todo_project,
              todo_att_kind = excluded.todo_att_kind, todo_att_mime = excluded.todo_att_mime,
              todo_att_size = excluded.todo_att_size, todo_att_name = excluded.todo_att_name;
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
        AddParam(cmd, "$body", row.Body);
        AddParam(cmd, "$sourceKind", row.SourceKind);
        AddParam(cmd, "$todoDue", row.TodoDue);
        AddParam(cmd, "$todoDone", row.TodoDone);
        AddParam(cmd, "$todoProject", row.TodoProject);
        AddParam(cmd, "$todoAttKind", row.TodoAttKind);
        AddParam(cmd, "$todoAttMime", row.TodoAttMime);
        AddParam(cmd, "$todoAttSize", row.TodoAttSize);
        AddParam(cmd, "$todoAttName", row.TodoAttName);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// The wire-stable <c>/api/todos</c> list query (Wave 5a): <c>ToDo</c> requests,
    /// REJECTED excluded (a rejected todo is discarded — the data folder stays as the
    /// audit record, Tab 5 terminal still shows it). Filters: <paramref name="done"/>
    /// (todo_done), <paramref name="source"/> (source_kind), <paramref name="project"/>
    /// (todo_project), <paramref name="q"/> — a LIKE search over subject+body (requests
    /// have no FTS; the caller sanitizes/escapes — §16 documented deviation).
    /// </summary>
    public async Task<IReadOnlyList<RequestRow>> QueryTodosAsync(
        bool? done, string? source, string? project, string? q,
        int offset, int limit, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        var sql = new System.Text.StringBuilder(RequestSelectColumns +
            " WHERE task_type = 'ToDo' AND status != 'rejected'");
        if (done.HasValue)
        {
            sql.Append(done.Value ? " AND todo_done = 1" : " AND (todo_done = 0 OR todo_done IS NULL)");
        }
        if (source is not null)
        {
            sql.Append(" AND source_kind = $source");
            cmd.Parameters.AddWithValue("$source", source);
        }
        if (project is not null)
        {
            sql.Append(" AND todo_project = $project");
            cmd.Parameters.AddWithValue("$project", project);
        }
        if (!string.IsNullOrWhiteSpace(q))
        {
            // LIKE with an explicit ESCAPE — the caller already sanitized the query
            // (SanitizeFtsQuery-ish tokenization); here we escape the LIKE metacharacters.
            var escaped = q.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_").Replace("[", @"\[");
            sql.Append(" AND (subject LIKE $q ESCAPE '\\' OR body LIKE $q ESCAPE '\\')");
            cmd.Parameters.AddWithValue("$q", "%" + escaped + "%");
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
            SELECT id, task_type, request_id, skill, status, summary, approved_at, executed_at, outcome,
                   conversation_id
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
                Nullable(reader, 5), Nullable(reader, 6), Nullable(reader, 7), Nullable(reader, 8),
                Nullable(reader, 9)));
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
            "SELECT id, task_type, request_id, skill, status, summary, approved_at, executed_at, outcome, " +
            "conversation_id FROM request_actions WHERE ");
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
                Nullable(reader, 5), Nullable(reader, 6), Nullable(reader, 7), Nullable(reader, 8),
                Nullable(reader, 9)));
        return rows;
    }

    public async Task UpsertActionAsync(RequestActionRow row, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO request_actions(id, task_type, request_id, skill, status, summary,
                approved_at, executed_at, outcome, conversation_id)
            VALUES ($id, $taskType, $requestId, $skill, $status, $summary,
                    $approvedAt, $executedAt, $outcome, $conversationId)
            ON CONFLICT(task_type, request_id, id) DO UPDATE SET
              skill = excluded.skill, status = excluded.status,
              summary = excluded.summary, approved_at = excluded.approved_at,
              executed_at = excluded.executed_at, outcome = excluded.outcome,
              conversation_id = excluded.conversation_id;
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
        AddParam(cmd, "$conversationId", row.ConversationId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // -- Wave 5a: the todo facade + chat-confirm/execute lookups -------------------------------

    /// <summary>
    /// The LATEST proposed action bound to <paramref name="conversationId"/> of
    /// <paramref name="taskType"/> (chat confirmation, §5.5 "ok, please do this").
    /// request_actions carries no timestamp — request ids sort chronologically
    /// (yyyy-MM-dd-#####), so newest request wins. Null when nothing is bound.
    /// </summary>
    public async Task<RequestActionRow?> FindActionByConversationAsync(
        string taskType, string conversationId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(conversationId))
            return null;

        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, task_type, request_id, skill, status, summary, approved_at, executed_at, outcome,
                   conversation_id
            FROM request_actions
            WHERE task_type = $taskType AND conversation_id = $conversationId AND status = 'proposed'
            ORDER BY request_id DESC LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$taskType", taskType);
        cmd.Parameters.AddWithValue("$conversationId", conversationId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadAction(reader) : null;
    }

    /// <summary>
    /// One action of <paramref name="taskType"/> by its (request-local) id — the
    /// wire-stable <c>POST /api/actions/{actionId}/execute</c> resolution (action ids
    /// are unique only WITHIN a request, so newest request first).
    /// <paramref name="status"/> null = any status.
    /// </summary>
    public async Task<RequestActionRow?> FindActionByIdAsync(
        string taskType, string actionId, string? status, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        var sql = """
            SELECT id, task_type, request_id, skill, status, summary, approved_at, executed_at, outcome,
                   conversation_id
            FROM request_actions
            WHERE task_type = $taskType AND id = $actionId
            """;
        if (status is not null)
            sql += " AND status = $status";
        sql += " ORDER BY request_id DESC LIMIT 1;";
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$taskType", taskType);
        cmd.Parameters.AddWithValue("$actionId", actionId);
        if (status is not null)
            cmd.Parameters.AddWithValue("$status", status);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadAction(reader) : null;
    }

    private static RequestActionRow ReadAction(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
        Nullable(r, 5), Nullable(r, 6), Nullable(r, 7), Nullable(r, 8), Nullable(r, 9));

    /// <summary>
    /// Proposed actions of <paramref name="taskType"/> carrying <paramref name="skill"/>
    /// (mirror query — NO payload column: the reminder sweep re-reads the action FILE
    /// vault-first to parse <c>dueAt</c>). Newest requests first, bounded.
    /// </summary>
    public async Task<IReadOnlyList<RequestActionRow>> QueryProposedActionsBySkillAsync(
        string taskType, string skill, int limit, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, task_type, request_id, skill, status, summary, approved_at, executed_at, outcome,
                   conversation_id
            FROM request_actions
            WHERE task_type = $taskType AND skill = $skill AND status = 'proposed'
            ORDER BY request_id DESC, id DESC LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$taskType", taskType);
        cmd.Parameters.AddWithValue("$skill", skill);
        cmd.Parameters.AddWithValue("$limit", limit);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<RequestActionRow>();
        while (await reader.ReadAsync(ct))
            rows.Add(ReadAction(reader));
        return rows;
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

    private static RequestRow ReadRequest(SqliteDataReader r)
    {
        // v11: the todo projection columns (10..18) — todo_done is INTEGER 0/1/NULL.
        bool? done = r.IsDBNull(13) ? null : r.GetInt64(13) != 0;
        return new RequestRow(
            r.GetString(0), r.GetString(1), r.GetString(2),
            Nullable(r, 3), r.GetString(4), Nullable(r, 5), Nullable(r, 6),
            Nullable(r, 7), Nullable(r, 8), Nullable(r, 9),
            Nullable(r, 10), Nullable(r, 11), Nullable(r, 12), done, Nullable(r, 14),
            Nullable(r, 15), Nullable(r, 16),
            r.IsDBNull(17) ? null : r.GetInt64(17), Nullable(r, 18));
    }

    private static void AddParam(SqliteCommand cmd, string name, string? value) =>
        cmd.Parameters.AddWithValue(name, (object?)value ?? DBNull.Value);

    private static void AddParam(SqliteCommand cmd, string name, bool? value) =>
        cmd.Parameters.AddWithValue(name, value.HasValue ? (value.Value ? 1L : 0L) : (object)DBNull.Value);

    private static void AddParam(SqliteCommand cmd, string name, long? value) =>
        cmd.Parameters.AddWithValue(name, (object?)value ?? DBNull.Value);

    private static string? Nullable(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
}