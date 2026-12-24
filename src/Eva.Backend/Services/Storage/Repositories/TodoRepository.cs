using Microsoft.Data.Sqlite;

namespace Eva.Backend.Services.Storage;

/// <summary>
/// A todo row (§5.5 / §6.7 todos cache table; the durable form is one Markdown + YAML
/// frontmatter file per todo under <c>todos/</c> in the Git vault).
/// <paramref name="VaultPath"/> points at the durable file (vault-relative) — the
/// rebuild-time pointer that keeps a cache miss from needing a directory scan.
/// Attachment columns carry METADATA only (§6.1: image bytes are never persisted).
/// </summary>
public sealed record TodoRow(
    string Id,
    string? Title,
    string? Body,
    string? Status,
    string? Due,
    string? CreatedAt,
    string? UpdatedAt,
    string? Source,
    string? Project,
    string? VaultPath,
    string? AttachmentPath,
    string? AttachmentKind,
    string? AttachmentMimeType,
    long? AttachmentSizeBytes,
    string? AttachmentName,
    string? WikiPath);

/// <summary>
/// A logged action outcome on a todo (§6.8: "outcomes are logged back onto the todo").
/// Mirrors one entry of the durable vault record's <c>actions:</c> frontmatter list —
/// the vault file is the source of truth, rows are rebuildable.
/// Status: pending | executed | failed | rejected.
/// </summary>
public sealed record TodoActionRow(
    string Id,
    string TodoId,
    string HandlerId,
    string? Title,
    string? Body,
    string? Context,
    string Status,
    string CreatedAt,
    string? ExecutedAt,
    string? OutcomeText,
    string? Error,
    string? ConversationId);

/// <summary>Todo cache CRUD + FTS5 search (the vault is the source of truth).</summary>
public sealed class TodoRepository : CacheRepositoryBase
{
    private const string SelectColumns = """
        SELECT id, title, body, status, due, created_at, updated_at, source,
               project, vault_path, attachment_path, attachment_kind,
               attachment_mime_type, attachment_size_bytes, attachment_name, wiki_path
        FROM todos
        """;

    public TodoRepository(EvaCache cache) : base(cache) { }

    public async Task<IReadOnlyList<TodoRow>> GetAllAsync(CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = SelectColumns + " ORDER BY created_at DESC;";
        return await ReadTodosAsync(cmd, ct);
    }

    /// <summary>Fetches one todo by its durable vault id (null when absent).</summary>
    public async Task<TodoRow?> GetAsync(string id, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = SelectColumns + " WHERE id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", id);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadTodo(reader) : null;
    }

    /// <summary>
    /// Filtered list query for the TODO tab (§5.5 tab 1). Null parameters are no-ops;
    /// newest first. Used when no FTS query is given.
    /// </summary>
    public async Task<IReadOnlyList<TodoRow>> QueryAsync(
        string? status, string? source, string? project, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = SelectColumns + """

            WHERE ($status IS NULL OR status = $status)
              AND ($source IS NULL OR source = $source)
              AND ($project IS NULL OR project = $project)
            ORDER BY created_at DESC;
            """;
        cmd.Parameters.AddWithValue("$status", (object?)status ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$source", (object?)source ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$project", (object?)project ?? DBNull.Value);
        return await ReadTodosAsync(cmd, ct);
    }

    /// <summary>
    /// FTS5 search over title+body (todos_fts, §6.7) — relevance-ordered. The caller
    /// sanitizes the query (ApiEndpoints.SanitizeFtsQuery); an empty result is normal.
    /// </summary>
    public async Task<IReadOnlyList<TodoRow>> SearchAsync(string query, int limit = 100, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT t.id, t.title, t.body, t.status, t.due, t.created_at, t.updated_at, t.source,
                   t.project, t.vault_path, t.attachment_path, t.attachment_kind,
                   t.attachment_mime_type, t.attachment_size_bytes, t.attachment_name, t.wiki_path
            FROM todos_fts f
            JOIN todos t ON t.rowid = f.rowid
            WHERE todos_fts MATCH $q
            ORDER BY rank
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$q", query);
        cmd.Parameters.AddWithValue("$limit", limit);
        return await ReadTodosAsync(cmd, ct);
    }

    public async Task UpsertAsync(TodoRow todo, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO todos(id, title, body, status, due, created_at, updated_at, source,
                              project, vault_path, attachment_path, attachment_kind,
                              attachment_mime_type, attachment_size_bytes, attachment_name, wiki_path)
            VALUES ($id, $title, $body, $status, $due, $created, $updated, $source,
                    $project, $vault, $attach, $attach_kind, $attach_mime, $attach_size, $attach_name, $wiki)
            ON CONFLICT(id) DO UPDATE SET
              title = excluded.title, body = excluded.body, status = excluded.status,
              due = excluded.due, updated_at = excluded.updated_at, source = excluded.source,
              project = excluded.project, vault_path = excluded.vault_path,
              attachment_path = excluded.attachment_path, attachment_kind = excluded.attachment_kind,
              attachment_mime_type = excluded.attachment_mime_type,
              attachment_size_bytes = excluded.attachment_size_bytes,
              attachment_name = excluded.attachment_name, wiki_path = excluded.wiki_path;
            """;
        cmd.Parameters.AddWithValue("$id", todo.Id);
        AddParam(cmd, "$title", todo.Title);
        AddParam(cmd, "$body", todo.Body);
        AddParam(cmd, "$status", todo.Status);
        AddParam(cmd, "$due", todo.Due);
        AddParam(cmd, "$created", todo.CreatedAt);
        AddParam(cmd, "$updated", todo.UpdatedAt);
        AddParam(cmd, "$source", todo.Source);
        AddParam(cmd, "$project", todo.Project);
        AddParam(cmd, "$vault", todo.VaultPath);
        AddParam(cmd, "$attach", todo.AttachmentPath);
        AddParam(cmd, "$attach_kind", todo.AttachmentKind);
        AddParam(cmd, "$attach_mime", todo.AttachmentMimeType);
        cmd.Parameters.AddWithValue("$attach_size", todo.AttachmentSizeBytes.HasValue
            ? todo.AttachmentSizeBytes.Value
            : DBNull.Value);
        AddParam(cmd, "$attach_name", todo.AttachmentName);
        AddParam(cmd, "$wiki", todo.WikiPath);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Deletes a todo and its action rows (children first — the connection enforces
    /// the todo_id → todos(id) FK, §6.7). Returns the number of todo rows removed.
    /// </summary>
    public async Task<int> DeleteAsync(string id, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var tx = conn.BeginTransaction();

        await using var actions = conn.CreateCommand();
        actions.Transaction = tx;
        actions.CommandText = "DELETE FROM todo_actions WHERE todo_id = $id;";
        actions.Parameters.AddWithValue("$id", id);
        await actions.ExecuteNonQueryAsync(ct);

        await using var todo = conn.CreateCommand();
        todo.Transaction = tx;
        todo.CommandText = "DELETE FROM todos WHERE id = $id;";
        todo.Parameters.AddWithValue("$id", id);
        var removed = await todo.ExecuteNonQueryAsync(ct);

        await tx.CommitAsync(ct);
        return removed;
    }

    // -- todo_actions (vault `actions:` list mirror) -----------------------------------

    /// <summary>
    /// Replaces the action rows of one todo with <paramref name="actions"/> (delete +
    /// re-insert in ONE transaction) — the durable frontmatter list is the source of
    /// truth, so the cache mirror is always a full sync, never a partial merge.
    /// </summary>
    public async Task UpsertActionsAsync(string todoId, IReadOnlyList<TodoActionRow> actions, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var tx = conn.BeginTransaction();

        await using var clear = conn.CreateCommand();
        clear.Transaction = tx;
        clear.CommandText = "DELETE FROM todo_actions WHERE todo_id = $todo;";
        clear.Parameters.AddWithValue("$todo", todoId);
        await clear.ExecuteNonQueryAsync(ct);

        foreach (var action in actions)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO todo_actions(id, todo_id, handler_id, title, body, context,
                    status, created_at, executed_at, outcome_text, error, conversation_id)
                VALUES ($id, $todo, $handler, $title, $body, $context,
                        $status, $created, $executed, $outcome, $error, $conversation);
                """;
            cmd.Parameters.AddWithValue("$id", action.Id);
            cmd.Parameters.AddWithValue("$todo", action.TodoId);
            cmd.Parameters.AddWithValue("$handler", action.HandlerId);
            AddParam(cmd, "$title", action.Title);
            AddParam(cmd, "$body", action.Body);
            AddParam(cmd, "$context", action.Context);
            cmd.Parameters.AddWithValue("$status", action.Status);
            cmd.Parameters.AddWithValue("$created", action.CreatedAt);
            AddParam(cmd, "$executed", action.ExecutedAt);
            AddParam(cmd, "$outcome", action.OutcomeText);
            AddParam(cmd, "$error", action.Error);
            AddParam(cmd, "$conversation", action.ConversationId);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    /// <summary>All action rows for one todo (creation order).</summary>
    public async Task<IReadOnlyList<TodoActionRow>> GetActionsAsync(string todoId, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = ActionsSelect + " WHERE todo_id = $todo ORDER BY created_at;";
        cmd.Parameters.AddWithValue("$todo", todoId);
        return await ReadActionsAsync(cmd, ct);
    }

    /// <summary>
    /// Action rows for MANY todos in one query (list endpoints avoid an N+1 per hit).
    /// Returns an empty list for an empty id set.
    /// </summary>
    public async Task<IReadOnlyList<TodoActionRow>> GetActionsForAsync(
        IReadOnlyList<string> todoIds, CancellationToken ct = default)
    {
        if (todoIds.Count == 0)
            return [];

        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        var placeholders = string.Join(", ", todoIds.Select((_, i) => $"$todo{i}"));
        cmd.CommandText = ActionsSelect + $" WHERE todo_id IN ({placeholders}) ORDER BY todo_id, created_at;";
        for (var i = 0; i < todoIds.Count; i++)
            cmd.Parameters.AddWithValue($"$todo{i}", todoIds[i]);
        return await ReadActionsAsync(cmd, ct);
    }

    private const string ActionsSelect = """
        SELECT id, todo_id, handler_id, title, body, context,
               status, created_at, executed_at, outcome_text, error, conversation_id
        FROM todo_actions
        """;

    /// <summary>
    /// Finds ONE action by its id across all todos (execution API + chat confirm:
    /// the action id is globally unique — GUID — so the join is unambiguous).
    /// Null when the action is unknown.
    /// </summary>
    public async Task<TodoActionRow?> FindActionAsync(string actionId, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = ActionsSelect + " WHERE id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", actionId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadAction(reader) : null;
    }

    /// <summary>
    /// All PENDING actions of one handler id (the reminder scheduler sweeps
    /// <c>todo.schedule_reminder</c> rows; due-time filtering happens in memory
    /// because <c>dueAt</c> lives inside the context JSON).
    /// </summary>
    public async Task<IReadOnlyList<TodoActionRow>> GetPendingActionsByHandlerAsync(
        string handlerId, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = ActionsSelect + " WHERE handler_id = $handler AND status = 'pending' ORDER BY created_at;";
        cmd.Parameters.AddWithValue("$handler", handlerId);
        return await ReadActionsAsync(cmd, ct);
    }

    /// <summary>
    /// All PENDING actions across ALL todos (oldest first) — the Phase 10D-2a
    /// migration enumerates the legacy proposal surface (the <c>actions:</c>
    /// frontmatter of the todo files) through the cache mirror.
    /// </summary>
    public async Task<IReadOnlyList<TodoActionRow>> GetPendingActionsAsync(CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = ActionsSelect + " WHERE status = 'pending' ORDER BY created_at;";
        return await ReadActionsAsync(cmd, ct);
    }

    /// <summary>
    /// The MOST RECENT pending action bound to a conversation (§5.5: the chat
    /// confirmation "ok, please do this" executes the newest proposal of THIS
    /// conversation — never an unbound one). Null when nothing is pending.
    /// </summary>
    public async Task<TodoActionRow?> FindLatestPendingActionByConversationAsync(
        string conversationId, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        // NOTE: ActionsSelect is a raw string with NO trailing newline, and a raw
        // string literal strips the newline right after the opening """ — without an
        // explicit "\n" separator the clauses would fuse into "todo_actionsWHERE".
        cmd.CommandText = ActionsSelect + "\n" + """
            WHERE conversation_id = $conversation AND status = 'pending'
            ORDER BY created_at DESC, rowid DESC LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$conversation", conversationId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadAction(reader) : null;
    }

    private TodoActionRow ReadAction(SqliteDataReader reader) => new(
        reader.GetString(0), reader.GetString(1), reader.GetString(2),
        Nullable(reader, 3), Nullable(reader, 4), Nullable(reader, 5),
        reader.GetString(6), reader.GetString(7),
        Nullable(reader, 8), Nullable(reader, 9), Nullable(reader, 10),
        Nullable(reader, 11));

    // -- helpers ------------------------------------------------------------------------

    private static void AddParam(SqliteCommand cmd, string name, string? value) =>
        cmd.Parameters.AddWithValue(name, (object?)value ?? DBNull.Value);

    private async Task<IReadOnlyList<TodoRow>> ReadTodosAsync(SqliteCommand cmd, CancellationToken ct)
    {
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<TodoRow>();
        while (await reader.ReadAsync(ct))
            result.Add(ReadTodo(reader));
        return result;
    }

    private static TodoRow ReadTodo(SqliteDataReader r) => new(
        r.GetString(0),
        Nullable(r, 1), Nullable(r, 2), Nullable(r, 3), Nullable(r, 4),
        Nullable(r, 5), Nullable(r, 6), Nullable(r, 7),
        Nullable(r, 8), Nullable(r, 9), Nullable(r, 10), Nullable(r, 11),
        Nullable(r, 12),
        r.IsDBNull(13) ? null : r.GetInt64(13),
        Nullable(r, 14), Nullable(r, 15));

    private async Task<IReadOnlyList<TodoActionRow>> ReadActionsAsync(SqliteCommand cmd, CancellationToken ct)
    {
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<TodoActionRow>();
        while (await reader.ReadAsync(ct))
            result.Add(ReadAction(reader));
        return result;
    }

    private static string? Nullable(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
}