using Microsoft.Data.Sqlite;

namespace Eva.Backend.Services.Storage;

/// <summary>A todo row (§5.5 / §6.7 todos + todo_actions cache tables).</summary>
public sealed record TodoRow(
    string Id,
    string? Title,
    string? Body,
    string? Status,
    string? Due,
    string? CreatedAt,
    string? UpdatedAt,
    string? Source,
    string? AttachmentPath,
    string? WikiPath);

/// <summary>Todo cache CRUD (Phases 1–5 build on this; the vault is the source of truth).</summary>
public sealed class TodoRepository : CacheRepositoryBase
{
    public TodoRepository(EvaCache cache) : base(cache) { }

    public async Task<IReadOnlyList<TodoRow>> GetAllAsync(CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, title, body, status, due, created_at, updated_at, source, " +
                          "attachment_path, wiki_path FROM todos ORDER BY created_at;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<TodoRow>();
        while (await reader.ReadAsync(ct))
        {
            result.Add(new TodoRow(
                reader.GetString(0),
                Nullable(reader, 1), Nullable(reader, 2), Nullable(reader, 3), Nullable(reader, 4),
                Nullable(reader, 5), Nullable(reader, 6), Nullable(reader, 7),
                Nullable(reader, 8), Nullable(reader, 9)));
        }
        return result;
    }

    public async Task UpsertAsync(TodoRow todo, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO todos(id, title, body, status, due, created_at, updated_at, source, attachment_path, wiki_path)
            VALUES ($id, $title, $body, $status, $due, $created, $updated, $source, $attach, $wiki)
            ON CONFLICT(id) DO UPDATE SET
              title = excluded.title, body = excluded.body, status = excluded.status,
              due = excluded.due, updated_at = excluded.updated_at, source = excluded.source,
              attachment_path = excluded.attachment_path, wiki_path = excluded.wiki_path;
            """;
        cmd.Parameters.AddWithValue("$id", todo.Id);
        cmd.Parameters.AddWithValue("$title", (object?)todo.Title ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$body", (object?)todo.Body ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$status", (object?)todo.Status ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$due", (object?)todo.Due ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created", (object?)todo.CreatedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$updated", (object?)todo.CreatedAt ?? DateTimeOffset.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$source", (object?)todo.Source ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$attach", (object?)todo.AttachmentPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$wiki", (object?)todo.WikiPath ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM todos WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static string? Nullable(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
}
