using Microsoft.Data.Sqlite;

namespace Eva.Backend.Services.Storage;

/// <summary>
/// A transcript row (§6.7 transcripts cache table; the durable form is one JSONL line
/// per transcript in <c>voice/transcripts/YYYY-MM-DD.jsonl</c> — the vault is the source
/// of truth). <paramref name="VaultPath"/> points at the durable daily file; audio is
/// NEVER persisted (§6.1), so there are no audio columns — only the STT text.
/// <paramref name="ExtractedAt"/> is the extraction watermark (cache metadata: null =
/// the LLM todo-extraction pass has not processed this transcript yet).
/// </summary>
public sealed record TranscriptRow(
    string Id,
    string StartedAt,
    string EndedAt,
    string Language,
    string Text,
    string CreatedAt,
    string? ExtractedAt,
    string? VaultPath);

/// <summary>
/// A voice todo proposal row (§5.4: the extraction pass proposes todo entries; the
/// user accepts/edits/rejects them — mirrored from the durable
/// <c>voice/proposals.json</c> vault file). Status: pending | accepted | rejected.
/// <paramref name="TranscriptIds"/> is a JSON array of the transcript ids the proposal
/// was derived from; <paramref name="TodoId"/> is set once the proposal is accepted.
/// </summary>
public sealed record VoiceProposalRow(
    string Id,
    string Status,
    string Title,
    string? Notes,
    string? Due,
    string? TranscriptIds,
    string? TranscriptExcerpt,
    string? TodoId,
    string CreatedAt,
    string? DecidedAt,
    string? VaultPath);

/// <summary>
/// Voice-domain cache CRUD (§6.7): transcripts (incl. FTS5 search + the extraction
/// watermark) and voice proposals. The vault stays the source of truth — every row is
/// rebuildable from <c>voice/transcripts/*.jsonl</c> and <c>voice/proposals.json</c>.
/// </summary>
public sealed class VoiceTodoRepository : CacheRepositoryBase
{
    private const string TranscriptSelect = """
        SELECT id, started_at, ended_at, language, text, created_at, extracted_at, vault_path
        FROM transcripts
        """;

    private const string ProposalSelect = """
        SELECT id, status, title, notes, due, transcript_ids, transcript_excerpt,
               todo_id, created_at, decided_at, vault_path
        FROM voice_proposals
        """;

    public VoiceTodoRepository(EvaCache cache) : base(cache) { }

    // -- transcripts -------------------------------------------------------------------

    public async Task<TranscriptRow?> GetTranscriptAsync(string id, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = TranscriptSelect + " WHERE id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", id);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadTranscript(reader) : null;
    }

    /// <summary>
    /// The unextracted transcripts (extraction watermark <c>extracted_at IS NULL</c>),
    /// oldest first — the extraction pass works through them in order.
    /// </summary>
    public async Task<IReadOnlyList<TranscriptRow>> GetUnextractedTranscriptsAsync(
        int limit, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = TranscriptSelect + "\n" + """
            WHERE extracted_at IS NULL
            ORDER BY started_at
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        return await ReadTranscriptsAsync(cmd, ct);
    }

    /// <summary>
    /// Stamps the extraction watermark on the given transcripts (one statement per id —
    /// the batch is small and the UPDATE is trivially indexed).
    /// </summary>
    public async Task MarkTranscriptsExtractedAsync(
        IReadOnlyList<string> ids, DateTimeOffset when, CancellationToken ct = default)
    {
        if (ids.Count == 0)
            return;

        await using var conn = Open();
        await using var tx = conn.BeginTransaction();
        foreach (var id in ids)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE transcripts SET extracted_at = $when WHERE id = $id;";
            cmd.Parameters.AddWithValue("$when", when.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// FTS5 search over transcript text (transcripts_fts) — relevance-ordered. The
    /// caller sanitizes the query (ApiEndpoints.SanitizeFtsQuery).
    /// </summary>
    public async Task<IReadOnlyList<TranscriptRow>> SearchTranscriptsAsync(
        string query, int limit = 50, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT t.id, t.started_at, t.ended_at, t.language, t.text, t.created_at,
                   t.extracted_at, t.vault_path
            FROM transcripts_fts f
            JOIN transcripts t ON t.rowid = f.rowid
            WHERE transcripts_fts MATCH $q
            ORDER BY rank
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$q", query);
        cmd.Parameters.AddWithValue("$limit", limit);
        return await ReadTranscriptsAsync(cmd, ct);
    }

    public async Task UpsertTranscriptAsync(TranscriptRow row, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO transcripts(id, started_at, ended_at, language, text, created_at,
                                    extracted_at, vault_path)
            VALUES ($id, $started, $ended, $language, $text, $created, $extracted, $vault)
            ON CONFLICT(id) DO UPDATE SET
              started_at = excluded.started_at, ended_at = excluded.ended_at,
              language = excluded.language, text = excluded.text,
              created_at = excluded.created_at, extracted_at = excluded.extracted_at,
              vault_path = excluded.vault_path;
            """;
        cmd.Parameters.AddWithValue("$id", row.Id);
        cmd.Parameters.AddWithValue("$started", row.StartedAt);
        cmd.Parameters.AddWithValue("$ended", row.EndedAt);
        cmd.Parameters.AddWithValue("$language", row.Language);
        cmd.Parameters.AddWithValue("$text", row.Text);
        cmd.Parameters.AddWithValue("$created", row.CreatedAt);
        AddParam(cmd, "$extracted", row.ExtractedAt);
        AddParam(cmd, "$vault", row.VaultPath);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // -- voice proposals ---------------------------------------------------------------

    public async Task<VoiceProposalRow?> GetProposalAsync(string id, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = ProposalSelect + " WHERE id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", id);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadProposal(reader) : null;
    }

    /// <summary>
    /// Proposal list (newest first); null status = every status (the UI lists pending
    /// by default and can page through accepted/rejected).
    /// </summary>
    public async Task<IReadOnlyList<VoiceProposalRow>> ListProposalsAsync(
        string? status, int limit = 100, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = ProposalSelect + "\n" + """
            WHERE ($status IS NULL OR status = $status)
            ORDER BY created_at DESC, rowid DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$status", (object?)status ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$limit", limit);
        return await ReadProposalsAsync(cmd, ct);
    }

    public async Task UpsertProposalAsync(VoiceProposalRow row, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO voice_proposals(id, status, title, notes, due, transcript_ids,
                                        transcript_excerpt, todo_id, created_at, decided_at, vault_path)
            VALUES ($id, $status, $title, $notes, $due, $transcript_ids,
                    $excerpt, $todo, $created, $decided, $vault)
            ON CONFLICT(id) DO UPDATE SET
              status = excluded.status, title = excluded.title, notes = excluded.notes,
              due = excluded.due, transcript_ids = excluded.transcript_ids,
              transcript_excerpt = excluded.transcript_excerpt, todo_id = excluded.todo_id,
              created_at = excluded.created_at, decided_at = excluded.decided_at,
              vault_path = excluded.vault_path;
            """;
        cmd.Parameters.AddWithValue("$id", row.Id);
        cmd.Parameters.AddWithValue("$status", row.Status);
        cmd.Parameters.AddWithValue("$title", row.Title);
        AddParam(cmd, "$notes", row.Notes);
        AddParam(cmd, "$due", row.Due);
        AddParam(cmd, "$transcript_ids", row.TranscriptIds);
        AddParam(cmd, "$excerpt", row.TranscriptExcerpt);
        AddParam(cmd, "$todo", row.TodoId);
        cmd.Parameters.AddWithValue("$created", row.CreatedAt);
        AddParam(cmd, "$decided", row.DecidedAt);
        AddParam(cmd, "$vault", row.VaultPath);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Deletes proposal rows by id (Phase 10D-2a migration consumption: the migrated
    /// PENDING proposals leave the legacy store for good — accepted/rejected rows are
    /// never addressed by this). Returns the number of rows removed.
    /// </summary>
    public async Task<int> DeleteProposalsAsync(IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0)
            return 0;

        await using var conn = Open();
        await using var tx = conn.BeginTransaction();
        var removed = 0;
        foreach (var id in ids)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM voice_proposals WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            removed += await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return removed;
    }

    /// <summary>
    /// Titles of the most recent proposals (ANY status) — the extraction pass's dedupe
    /// set: a re-spoken "remind me about X" must not spawn a second proposal while the
    /// first one is still pending/accepted/rejected.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetRecentProposalTitlesAsync(
        int limit, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT title FROM voice_proposals
            ORDER BY created_at DESC, rowid DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        return await ReadStringsAsync(cmd, ct);
    }

    /// <summary>
    /// Titles of existing voice-source todos — the other half of the dedupe set
    /// (an accepted proposal became a todo; the same words must not propose again).
    /// </summary>
    public async Task<IReadOnlyList<string>> GetVoiceTodoTitlesAsync(
        int limit, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT title FROM todos
            WHERE source = 'voice'
            ORDER BY created_at DESC, rowid DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        return await ReadStringsAsync(cmd, ct);
    }

    // -- helpers -------------------------------------------------------------------------

    private static void AddParam(SqliteCommand cmd, string name, string? value) =>
        cmd.Parameters.AddWithValue(name, (object?)value ?? DBNull.Value);

    private async Task<IReadOnlyList<TranscriptRow>> ReadTranscriptsAsync(SqliteCommand cmd, CancellationToken ct)
    {
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<TranscriptRow>();
        while (await reader.ReadAsync(ct))
            result.Add(ReadTranscript(reader));
        return result;
    }

    private static TranscriptRow ReadTranscript(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
        r.GetString(5), Nullable(r, 6), Nullable(r, 7));

    private async Task<IReadOnlyList<VoiceProposalRow>> ReadProposalsAsync(SqliteCommand cmd, CancellationToken ct)
    {
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<VoiceProposalRow>();
        while (await reader.ReadAsync(ct))
            result.Add(ReadProposal(reader));
        return result;
    }

    private static VoiceProposalRow ReadProposal(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2),
        Nullable(r, 3), Nullable(r, 4), Nullable(r, 5), Nullable(r, 6),
        Nullable(r, 7), r.GetString(8), Nullable(r, 9), Nullable(r, 10));

    private static async Task<IReadOnlyList<string>> ReadStringsAsync(SqliteCommand cmd, CancellationToken ct)
    {
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<string>();
        while (await reader.ReadAsync(ct))
            result.Add(reader.GetString(0));
        return result;
    }

    private static string? Nullable(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
}
