using Microsoft.Data.Sqlite;

namespace Eva.Backend.Services.Storage;

/// <summary>A cached conversation (conversations + messages, §6.7; FTS5 search over messages).</summary>
public sealed record ConversationRow(
    string Id, string Provider, string? ExternalConversationId, string? Title, string? CreatedAt);

public sealed record MessageRow(
    string Id, string ConversationId, string Role, string Content, string? CreatedAt, string? AttachmentJson);

/// <summary>One FTS5 hit with the conversation title resolved by the search JOIN itself
/// (one query — no per-hit conversation lookup).</summary>
public sealed record MessageSearchRow(
    string Id, string ConversationId, string Role, string Content, string? CreatedAt,
    string? AttachmentJson, string? ConversationTitle);

public sealed class ConversationRepository : CacheRepositoryBase
{
    public ConversationRepository(EvaCache cache) : base(cache) { }

    public async Task UpsertConversationAsync(ConversationRow conversation, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO conversations(id, provider, external_conversation_id, title, created_at)
            VALUES ($id, $provider, $external, $title, $created)
            ON CONFLICT(id) DO UPDATE SET
              provider = excluded.provider, external_conversation_id = excluded.external_conversation_id,
              title = excluded.title, created_at = excluded.created_at;
            """;
        cmd.Parameters.AddWithValue("$id", conversation.Id);
        cmd.Parameters.AddWithValue("$provider", conversation.Provider);
        cmd.Parameters.AddWithValue("$external", (object?)conversation.ExternalConversationId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$title", (object?)conversation.Title ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created", (object?)conversation.CreatedAt ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task UpsertMessageAsync(MessageRow message, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO messages(id, conversation_id, role, content, created_at, attachment_json)
            VALUES ($id, $conv, $role, $content, $created, $attach)
            ON CONFLICT(id) DO UPDATE SET
              conversation_id = excluded.conversation_id, role = excluded.role,
              content = excluded.content, created_at = excluded.created_at,
              attachment_json = excluded.attachment_json;
            """;
        cmd.Parameters.AddWithValue("$id", message.Id);
        cmd.Parameters.AddWithValue("$conv", message.ConversationId);
        cmd.Parameters.AddWithValue("$role", message.Role);
        cmd.Parameters.AddWithValue("$content", message.Content);
        cmd.Parameters.AddWithValue("$created", (object?)message.CreatedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$attach", (object?)message.AttachmentJson ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>All cached conversations, newest first (Chat tab sidebar, §5.5 tab 3).</summary>
    public async Task<IReadOnlyList<ConversationRow>> ListAsync(CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT id, provider, external_conversation_id, title, created_at " +
            "FROM conversations ORDER BY created_at DESC;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<ConversationRow>();
        while (await reader.ReadAsync(ct))
        {
            result.Add(new ConversationRow(
                reader.GetString(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4)));
        }
        return result;
    }

    public async Task<ConversationRow?> GetAsync(string conversationId, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT id, provider, external_conversation_id, title, created_at " +
            "FROM conversations WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", conversationId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;
        return new ConversationRow(
            reader.GetString(0), reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4));
    }

    public async Task<IReadOnlyList<MessageRow>> SearchAsync(string query, int limit = 50, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT m.id, m.conversation_id, m.role, m.content, m.created_at, m.attachment_json
            FROM messages_fts f
            JOIN messages m ON m.rowid = f.rowid
            WHERE messages_fts MATCH $q
            ORDER BY rank
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$q", query);
        cmd.Parameters.AddWithValue("$limit", limit);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<MessageRow>();
        while (await reader.ReadAsync(ct))
        {
            result.Add(new MessageRow(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5)));
        }
        return result;
    }

    /// <summary>
    /// FTS5 search returning hits WITH conversation titles — a single
    /// <c>LEFT JOIN conversations</c>, identical ranking/limit semantics to
    /// <see cref="SearchAsync"/> (N+1-free; used by /api/search/messages).
    /// </summary>
    public async Task<IReadOnlyList<MessageSearchRow>> SearchWithTitlesAsync(
        string query, int limit = 50, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT m.id, m.conversation_id, m.role, m.content, m.created_at, m.attachment_json, c.title
            FROM messages_fts f
            JOIN messages m ON m.rowid = f.rowid
            LEFT JOIN conversations c ON c.id = m.conversation_id
            WHERE messages_fts MATCH $q
            ORDER BY rank
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$q", query);
        cmd.Parameters.AddWithValue("$limit", limit);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<MessageSearchRow>();
        while (await reader.ReadAsync(ct))
        {
            result.Add(new MessageSearchRow(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6)));
        }
        return result;
    }

    public async Task<IReadOnlyList<MessageRow>> GetByConversationAsync(string conversationId, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, conversation_id, role, content, created_at, attachment_json " +
                          "FROM messages WHERE conversation_id = $conv ORDER BY created_at;";
        cmd.Parameters.AddWithValue("$conv", conversationId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<MessageRow>();
        while (await reader.ReadAsync(ct))
        {
            result.Add(new MessageRow(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5)));
        }
        return result;
    }
}
