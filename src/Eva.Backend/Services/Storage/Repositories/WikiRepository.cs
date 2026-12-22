using Microsoft.Data.Sqlite;

namespace Eva.Backend.Services.Storage;

/// <summary>
/// A cached accepted wiki entry (wiki_entries, §6.7). The durable form is one Markdown
/// + YAML frontmatter file under <c>wiki/</c>; rows are the rebuildable mirror — the
/// vault file is the source of truth. <paramref name="VaultPath"/> points at the
/// durable file; <paramref name="Body"/> mirrors the Markdown body (added in cache
/// schema v4) so FTS search and chat-context assembly never read the vault per query.
/// Embedding columns stay NULL/'none'/0 until Unit 2 fills them.
/// </summary>
public sealed record WikiEntryRow(
    string Id,
    string? Title,
    string VaultPath,
    string? Tags,
    string? CreatedAt,
    string? UpdatedAt,
    string? Body,
    bool Context,
    string? Source,
    string? SourceContext);

/// <summary>A cached pending inbox proposal (wiki_inbox, §6.7). NO FTS over this
/// table — pending proposals are structurally excluded from search until approval
/// (§6.7/§16 "Wiki inbox").</summary>
public sealed record WikiInboxRow(
    string Id,
    string? Title,
    string VaultPath,
    string? Source,
    string? SourceContext,
    double? Confidence,
    string? CreatedAt,
    string? UpdatedAt);

/// <summary>One wiki search hit (accepted entries only — the inbox has no FTS leg).</summary>
/// <param name="Score">Relevance, meaning depends on <c>searchMode</c> (§6.7 hybrid search):
/// FTS leg → bm25 rank (smaller = better; 0 for the LIKE-fallback path, which has no
/// ranking); HYBRID leg → the fused RRF score (LARGER = better, ≥ 0).</param>
public sealed record WikiSearchHit(string Id, string Title, string Snippet, double Score);

/// <summary>Embedding metadata of one cached entry (skip/idempotence decision).</summary>
/// <param name="Model">The provider ModelId the stored vector was computed with
/// ('none' when no vector is stored).</param>
/// <param name="Hash">SHA-256 (lower hex) of the document string the vector came from,
/// or null (legacy/never-embedded).</param>
public sealed record WikiEmbeddingMeta(string Model, int Dimensions, string? Hash);

/// <summary>One stored vector row for the hybrid-search leg (decoded by the caller via
/// <c>EmbeddingVectors.FromBlob</c> — Storage stays free of Embeddings dependencies).</summary>
public sealed record WikiVectorRow(string Id, string? Title, string? Body, byte[] Blob);

/// <summary>One row the rebuild pass still needs a vector for (missing or reset).</summary>
public sealed record WikiUnembeddedRow(string Id, string? Title, string? Tags, string? Body);

/// <summary>
/// Wiki cache CRUD + FTS5 search (the vault is the source of truth).
///
/// EMBEDDING LEGS (Unit 2, Phase 6): vectors live in <c>wiki_entries.embedding</c> as a
/// BLOB of 2048 little-endian float32 values (L2-normalized — §6.7 contract) plus
/// <c>embedding_model</c>/<c>embedding_dimensions</c>/<c>embedding_hash</c> metadata.
/// sqlite-vec is NOT used. Spike verdict (Microsoft.Data.Sqlite 10.0.x): the managed API
/// DOES expose EnableExtensions()/LoadExtension() and the bundled e_sqlite3 exports
/// sqlite3_load_extension, so the extension is mechanically loadable — but only with a
/// per-RID native vec0 library shipped beside the app and loaded on EVERY connection
/// (every repository call opens one). For a single-user wiki corpus, BLOB + manual cosine
/// in managed code is dependency-free, identical on Linux/Windows (net10.0 rule) and fast
/// enough. The generic <see cref="UpsertAsync"/> cache mirror still NEVER touches the
/// embedding columns (only <see cref="SetEmbeddingAsync"/> writes them); the rebuild pass
/// re-embeds from the vault files.
/// </summary>
public sealed class WikiRepository : CacheRepositoryBase
{
    private const string EntrySelectColumns = """
        SELECT id, title, path, tags, created_at, updated_at, body, context, source, source_context
        FROM wiki_entries
        """;

    private const string InboxSelectColumns = """
        SELECT id, title, path, source, source_context, confidence, created_at, updated_at
        FROM wiki_inbox
        """;

    public WikiRepository(EvaCache cache) : base(cache) { }

    // -- accepted entries ------------------------------------------------------------------

    public async Task<WikiEntryRow?> GetAsync(string id, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = EntrySelectColumns + " WHERE id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", id);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadEntry(reader) : null;
    }

    /// <summary>
    /// All accepted entries (chat-context assembly + list fallback). Null parameters
    /// are no-ops; the caller sorts/tags in memory — the corpus is a single-user wiki.
    /// </summary>
    public async Task<IReadOnlyList<WikiEntryRow>> GetAllAsync(CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = EntrySelectColumns + ";";
        return await ReadEntriesAsync(cmd, ct);
    }

    /// <summary>
    /// Entries toggled as chat context (§5.5), newest-updated first — the
    /// {wiki_context} producer's query (the service caps the total character budget).
    /// </summary>
    public async Task<IReadOnlyList<WikiEntryRow>> GetContextEntriesAsync(CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = EntrySelectColumns + " WHERE context = 1 ORDER BY updated_at DESC;";
        return await ReadEntriesAsync(cmd, ct);
    }

    public async Task UpsertAsync(WikiEntryRow entry, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        // NOTE: the embedding columns are deliberately NOT in this statement — a cache
        // mirror must never clobber vectors Unit 2 has written (§6.7). A full rebuild
        // (VaultCacheBuilder) re-imports everything from the vault instead.
        cmd.CommandText = """
            INSERT INTO wiki_entries(id, title, path, tags, created_at, updated_at,
                body, context, source, source_context)
            VALUES ($id, $title, $path, $tags, $created, $updated, $body, $context, $source, $source_context)
            ON CONFLICT(id) DO UPDATE SET
              title = excluded.title, path = excluded.path, tags = excluded.tags,
              created_at = excluded.created_at, updated_at = excluded.updated_at,
              body = excluded.body, context = excluded.context,
              source = excluded.source, source_context = excluded.source_context;
            """;
        cmd.Parameters.AddWithValue("$id", entry.Id);
        AddParam(cmd, "$title", entry.Title);
        cmd.Parameters.AddWithValue("$path", entry.VaultPath);
        AddParam(cmd, "$tags", entry.Tags);
        AddParam(cmd, "$created", entry.CreatedAt);
        AddParam(cmd, "$updated", entry.UpdatedAt);
        AddParam(cmd, "$body", entry.Body);
        cmd.Parameters.AddWithValue("$context", entry.Context ? 1 : 0);
        AddParam(cmd, "$source", entry.Source);
        AddParam(cmd, "$source_context", entry.SourceContext);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> DeleteAsync(string id, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM wiki_entries WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    // -- embedding legs (Unit 2, §6.7 contract) ------------------------------------------------

    /// <summary>
    /// Stores one embedding: BLOB (little-endian float32 vector), provider ModelId,
    /// dimensions and the document-string content hash (the idempotence key). The ONLY
    /// writer of the embedding columns — the generic cache mirror never clobbers them.
    /// </summary>
    public async Task SetEmbeddingAsync(
        string id, byte[] blob, string model, int dimensions, string contentHash, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE wiki_entries
            SET embedding = $blob, embedding_model = $model,
                embedding_dimensions = $dims, embedding_hash = $hash
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$blob", blob);
        cmd.Parameters.AddWithValue("$model", model);
        cmd.Parameters.AddWithValue("$dims", dimensions);
        cmd.Parameters.AddWithValue("$hash", contentHash);
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Embedding metadata of one entry (null when the row is unknown).</summary>
    public async Task<WikiEmbeddingMeta?> GetEmbeddingMetaAsync(string id, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT embedding_model, embedding_dimensions, embedding_hash
            FROM wiki_entries WHERE id = $id LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;
        return new WikiEmbeddingMeta(reader.GetString(0), reader.GetInt32(1), Nullable(reader, 2));
    }

    /// <summary>
    /// Resets ONE row's embedding columns to their no-vector defaults (embed failure on a
    /// mutation — the row never claims a vector it does not have; the rebuild pass
    /// re-embeds it). Best-effort by contract (callers wrap it).
    /// </summary>
    public async Task ClearEmbeddingAsync(string id, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE wiki_entries
            SET embedding = NULL, embedding_model = 'none', embedding_dimensions = 0, embedding_hash = NULL
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// IDENTITY INVALIDATION (§6.7 "old and new vectors must never be mixed"): resets
    /// EVERY row's embedding columns. Returns the number of rows that actually held a
    /// vector. Used when the stored index identity ≠ the current provider identity.
    /// </summary>
    public async Task<int> ClearAllEmbeddingsAsync(CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE wiki_entries
            SET embedding = NULL, embedding_model = 'none', embedding_dimensions = 0, embedding_hash = NULL
            WHERE embedding IS NOT NULL OR embedding_model <> 'none' OR embedding_dimensions <> 0;
            """;
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Rows the rebuild pass still needs a vector for (missing, reset after an embed
    /// failure, or legacy rows without <c>embedding_hash</c>), bounded + deterministic
    /// (newest-updated first, id as tie-break).
    /// </summary>
    public async Task<IReadOnlyList<WikiUnembeddedRow>> GetUnembeddedAsync(int limit, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, title, tags, body
            FROM wiki_entries
            WHERE embedding IS NULL OR embedding_model = 'none'
               OR embedding_dimensions = 0 OR embedding_hash IS NULL
            ORDER BY updated_at DESC, id
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<WikiUnembeddedRow>();
        while (await reader.ReadAsync(ct))
            rows.Add(new WikiUnembeddedRow(reader.GetString(0), Nullable(reader, 1), Nullable(reader, 2), Nullable(reader, 3)));
        return rows;
    }

    /// <summary>
    /// All stored vectors under ONE model identity (§6.7 never mix): id/title/body for
    /// the merged hit output + the raw BLOB (caller decodes via
    /// <c>EmbeddingVectors.FromBlob</c>).
    /// </summary>
    public async Task<IReadOnlyList<WikiVectorRow>> GetEmbeddingsAsync(
        string model, int dimensions, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, title, body, embedding
            FROM wiki_entries
            WHERE embedding IS NOT NULL AND embedding_model = $model AND embedding_dimensions = $dims;
            """;
        cmd.Parameters.AddWithValue("$model", model);
        cmd.Parameters.AddWithValue("$dims", dimensions);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<WikiVectorRow>();
        while (await reader.ReadAsync(ct))
        {
            if (reader.IsDBNull(3))
                continue;
            var blob = (byte[])reader.GetValue(3);
            rows.Add(new WikiVectorRow(reader.GetString(0), Nullable(reader, 1), Nullable(reader, 2), blob));
        }
        return rows;
    }

    /// <summary>
    /// FTS5 search over accepted entries (wiki_entries_fts: title/tags/body) —
    /// relevance-ordered (bm25 rank, smaller = better). The caller sanitizes the query
    /// (ApiEndpoints.SanitizeFtsQuery); an empty result is normal.
    /// </summary>
    public async Task<IReadOnlyList<WikiSearchHit>> SearchAsync(string query, int limit = 50, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT w.id, COALESCE(w.title, ''),
                   COALESCE(snippet(wiki_entries_fts, 2, '', '', '…', 12), '') AS snippet,
                   rank
            FROM wiki_entries_fts f
            JOIN wiki_entries w ON w.rowid = f.rowid
            WHERE wiki_entries_fts MATCH $q
            ORDER BY rank
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$q", query);
        cmd.Parameters.AddWithValue("$limit", limit);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var hits = new List<WikiSearchHit>();
        while (await reader.ReadAsync(ct))
            hits.Add(new WikiSearchHit(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetDouble(3)));
        return hits;
    }

    /// <summary>
    /// Degraded LIKE search — the safety net when a FTS5 MATCH still raises (a syntax
    /// error that survived sanitization must NEVER surface as a 500, §5.5 tab 4).
    /// Case-insensitive substring match over title/tags/body, unranked (Score 0),
    /// snippet hand-built around the first match.
    /// </summary>
    public async Task<IReadOnlyList<WikiSearchHit>> SearchLikeAsync(string query, int limit = 50, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        var pattern = $"%{EscapeLike(query)}%";
        cmd.CommandText = """
            SELECT id, COALESCE(title, ''), COALESCE(tags, '') || ' ' || COALESCE(body, '')
            FROM wiki_entries
            WHERE title LIKE $pattern ESCAPE '\'
               OR tags LIKE $pattern ESCAPE '\'
               OR body LIKE $pattern ESCAPE '\'
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$pattern", pattern);
        cmd.Parameters.AddWithValue("$limit", limit);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var hits = new List<WikiSearchHit>();
        while (await reader.ReadAsync(ct))
        {
            var text = reader.GetString(2);
            var at = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
            var start = Math.Max(0, at - 60);
            var length = Math.Min(text.Length - start, 180);
            var snippet = (start > 0 ? "…" : string.Empty)
                          + text.Substring(start, length).Trim()
                          + (start + length < text.Length ? "…" : string.Empty);
            hits.Add(new WikiSearchHit(reader.GetString(0), reader.GetString(1), snippet, 0));
        }
        return hits;
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    // -- inbox proposals ---------------------------------------------------------------------

    public async Task<WikiInboxRow?> GetInboxAsync(string id, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = InboxSelectColumns + " WHERE id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", id);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadInbox(reader) : null;
    }

    public async Task<IReadOnlyList<WikiInboxRow>> GetAllInboxAsync(CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = InboxSelectColumns + " ORDER BY created_at DESC;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<WikiInboxRow>();
        while (await reader.ReadAsync(ct))
            rows.Add(ReadInbox(reader));
        return rows;
    }

    public async Task UpsertInboxAsync(WikiInboxRow row, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO wiki_inbox(id, title, path, source, source_context, confidence, created_at, updated_at)
            VALUES ($id, $title, $path, $source, $source_context, $confidence, $created, $updated)
            ON CONFLICT(id) DO UPDATE SET
              title = excluded.title, path = excluded.path, source = excluded.source,
              source_context = excluded.source_context, confidence = excluded.confidence,
              created_at = excluded.created_at, updated_at = excluded.updated_at;
            """;
        cmd.Parameters.AddWithValue("$id", row.Id);
        AddParam(cmd, "$title", row.Title);
        cmd.Parameters.AddWithValue("$path", row.VaultPath);
        AddParam(cmd, "$source", row.Source);
        AddParam(cmd, "$source_context", row.SourceContext);
        cmd.Parameters.AddWithValue("$confidence", row.Confidence.HasValue
            ? (object)row.Confidence.Value
            : DBNull.Value);
        AddParam(cmd, "$created", row.CreatedAt);
        AddParam(cmd, "$updated", row.UpdatedAt);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> DeleteInboxAsync(string id, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM wiki_inbox WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    // -- mapping ---------------------------------------------------------------------------

    private async Task<IReadOnlyList<WikiEntryRow>> ReadEntriesAsync(SqliteCommand cmd, CancellationToken ct)
    {
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<WikiEntryRow>();
        while (await reader.ReadAsync(ct))
            rows.Add(ReadEntry(reader));
        return rows;
    }

    private static WikiEntryRow ReadEntry(SqliteDataReader r) => new(
        r.GetString(0),
        Nullable(r, 1),
        r.GetString(2),
        Nullable(r, 3),
        Nullable(r, 4),
        Nullable(r, 5),
        Nullable(r, 6),
        !r.IsDBNull(7) && r.GetInt64(7) != 0,
        Nullable(r, 8),
        Nullable(r, 9));

    private static WikiInboxRow ReadInbox(SqliteDataReader r) => new(
        r.GetString(0),
        Nullable(r, 1),
        r.GetString(2),
        Nullable(r, 3),
        Nullable(r, 4),
        r.IsDBNull(5) ? null : r.GetDouble(5),
        Nullable(r, 6),
        Nullable(r, 7));

    private static void AddParam(SqliteCommand cmd, string name, string? value) =>
        cmd.Parameters.AddWithValue(name, (object?)value ?? DBNull.Value);

    private static string? Nullable(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
}
