using Microsoft.Data.Sqlite;

namespace Eva.Backend.Services.Storage;

/// <summary>
/// SQLite cache/index per SPECS §6.7 — local, rebuildable from the Git vault, never the
/// source of truth. FTS5 is included in Microsoft.Data.Sqlite; sqlite-vec is NOT used
/// (BLOB fallback columns suffice, §15 risk 7).
/// </summary>
public sealed class EvaCache : IDisposable
{
    /// <summary>
    /// 1 = initial §6.7 draft schema (Phase 1).
    /// 2 = Phase 5 todo domain: `todos` gains project/vault_path/attachment-metadata
    ///     columns, `todo_actions` is reshaped to mirror the durable vault action
    ///     record (SPECS §6.8 outcomes logged back onto the todo), `todos_fts` lands.
    /// 3 = Phase 5 Unit 2 (Audio→TODO): `transcripts` is reshaped from the §6.7 draft
    ///     (chunk_path/todo_proposal_ids) to the real pipeline shape (started/ended,
    ///     language, text, extraction watermark, vault pointer — audio is NEVER
    ///     persisted, §6.1), `transcripts_fts` lands, and `voice_proposals` tracks the
    ///     LLM todo proposals with their pending/accepted/rejected lifecycle.
    /// </summary>
    public const int SchemaVersion = 3;

    public string ConnectionString { get; }

    public EvaCache(string dbPath)
    {
        ConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            // §6.7 schema declares FK constraints, but Microsoft.Data.Sqlite defaults
            // them OFF per connection — enable via the connection string so EVERY
            // connection enforces them (the pragma in InitializeAsync only covered
            // that one connection).
            ForeignKeys = true,
        }.ToString();
    }

    public SqliteConnection CreateConnection()
    {
        var conn = new SqliteConnection(ConnectionString);
        conn.Open();
        return conn;
    }

    /// <summary>Opens the connection if needed and applies the schema (idempotent).</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var conn = CreateConnection();
        await using var pragma = conn.CreateCommand();
        // Foreign keys are enabled per connection via the connection string
        // (ForeignKeys = true in the constructor) — only journal mode needs a pragma.
        pragma.CommandText = "PRAGMA journal_mode=WAL;";
        await pragma.ExecuteNonQueryAsync(ct);

        foreach (var statement in SchemaStatements)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = statement;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await using var version = conn.CreateCommand();
        version.CommandText = "PRAGMA user_version;";
        var current = (long)(await version.ExecuteScalarAsync(ct) ?? 0L);
        if (current < SchemaVersion)
        {
            // Version-gated migrations for changes that CREATE TABLE IF NOT EXISTS cannot
            // express on a PRE-EXISTING database (new columns on an existing table, a
            // reshaped table). Fresh databases already get the full v2 shape from
            // SchemaStatements above, so migrations are no-ops for them.
            if (current < 2)
                await MigrateV1ToV2Async(conn, ct);
            if (current < 3)
                await MigrateV2ToV3Async(conn, ct);

            await using var set = conn.CreateCommand();
            set.CommandText = $"PRAGMA user_version = {SchemaVersion};";
            await set.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>
    /// v1 → v2 (Phase 5 todo domain):
    /// <list type="bullet">
    ///   <item><c>todos</c> gains project, vault_path and attachment-metadata columns —
    ///     added one by one, only when missing (idempotent).</item>
    ///   <item><c>todo_actions</c> is reshaped from the §6.7 draft
    ///     (proposal/handler_id/status/outcome) to the durable vault action record
    ///     (handler/title/body/context/status/createdAt/executedAt/outcomeText/error/
    ///     conversationId). The old table is dropped and recreated: the cache is
    ///     rebuildable by definition (§6.7) and no code path has ever written action
    ///     rows (the Phase-1 scaffold shipped the table without a writer).</item>
    /// </list>
    /// </summary>
    private static async Task MigrateV1ToV2Async(SqliteConnection conn, CancellationToken ct)
    {
        foreach (var (column, definition) in new[]
                 {
                     ("project", "TEXT"),
                     ("vault_path", "TEXT"),
                     ("attachment_kind", "TEXT"),
                     ("attachment_mime_type", "TEXT"),
                     ("attachment_size_bytes", "INTEGER"),
                     ("attachment_name", "TEXT"),
                 })
        {
            if (!await ColumnExistsAsync(conn, "todos", column, ct))
            {
                await using var add = conn.CreateCommand();
                add.CommandText = $"ALTER TABLE todos ADD COLUMN {column} {definition};";
                await add.ExecuteNonQueryAsync(ct);
            }
        }

        if (await ColumnExistsAsync(conn, "todo_actions", "proposal", ct))
        {
            // v1 draft shape — replace with the v2 shape (cache data is rebuildable).
            await using var drop = conn.CreateCommand();
            drop.CommandText = "DROP TABLE todo_actions;";
            await drop.ExecuteNonQueryAsync(ct);
        }

        if (!await TableExistsAsync(conn, "todo_actions", ct))
        {
            await using var create = conn.CreateCommand();
            create.CommandText = TodoActionsSchema;
            await create.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>
    /// v2 → v3 (Phase 5 Unit 2, Audio→TODO):
    /// <list type="bullet">
    ///   <item>The §6.7 draft <c>transcripts</c> table (id/chunk_path/text/language/
    ///     created_at/todo_proposal_ids) is reshaped to the real pipeline shape. The
    ///     draft shipped with NO writer and <c>chunk_path</c> implied persisting audio
    ///     — which §6.1 forbids — so drop + recreate is lossless: the cache is
    ///     rebuildable by definition and the vault (<c>voice/transcripts/*.jsonl</c>)
    ///     is the source of truth.</item>
    ///   <item><c>voice_proposals</c> lands (LLM todo-proposal lifecycle:
    ///     pending | accepted | rejected).</item>
    /// </list>
    /// The statements are shared with <see cref="SchemaStatements"/> via
    /// <see cref="VoiceSchemaStatements"/> — fresh databases get the full v3 shape from
    /// the schema pass; this migration only fires on PRE-EXISTING (v1/v2) databases.
    /// </summary>
    private static async Task MigrateV2ToV3Async(SqliteConnection conn, CancellationToken ct)
    {
        if (await TableExistsAsync(conn, "transcripts", ct) &&
            await ColumnExistsAsync(conn, "transcripts", "chunk_path", ct))
        {
            // v1 draft shape — replace with the v3 shape (dropping the table also drops
            // any triggers attached to it; VoiceSchemaStatements recreates everything).
            await using var drop = conn.CreateCommand();
            drop.CommandText = "DROP TABLE transcripts;";
            await drop.ExecuteNonQueryAsync(ct);
        }

        foreach (var statement in VoiceSchemaStatements)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = statement;
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    private static async Task<bool> ColumnExistsAsync(
        SqliteConnection conn, string table, string column, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table});";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            if (string.Equals(reader.GetString(1), column, StringComparison.Ordinal))
                return true;
        return false;
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection conn, string table, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1;";
        cmd.Parameters.AddWithValue("$name", table);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    // -- voice schema statements (v3, Phase 5 Unit 2) ---------------------------------
    //    Defined ONCE and referenced from both SchemaStatements (fresh databases) and
    //    MigrateV2ToV3Async (pre-existing v1/v2 databases). All statements are
    //    IF NOT EXISTS so re-running them is always safe.

    /// <summary>
    /// v3 transcripts shape — the real Audio→TODO pipeline record (§5.4): started/ended
    /// window, STT language, text, the extraction watermark (<c>extracted_at</c> — cache
    /// metadata, never vault data) and the vault pointer. NO audio columns: audio is
    /// RAM-only and never persisted (§6.1/§9).
    /// </summary>
    private const string TranscriptsTableSql = """
        CREATE TABLE IF NOT EXISTS transcripts (
          id TEXT PRIMARY KEY,
          started_at TEXT NOT NULL, ended_at TEXT NOT NULL,
          language TEXT NOT NULL, text TEXT NOT NULL,
          created_at TEXT NOT NULL,
          extracted_at TEXT,
          vault_path TEXT
        );
        """;

    private const string TranscriptsStartedAtSql = """
        CREATE INDEX IF NOT EXISTS idx_transcripts_started_at ON transcripts(started_at);
        """;

    private const string TranscriptsExtractedAtSql = """
        CREATE INDEX IF NOT EXISTS idx_transcripts_extracted_at ON transcripts(extracted_at);
        """;

    /// <summary>FTS5 over transcript text (transcripts_fts, §6.7) — GET /api/search/transcripts.</summary>
    private const string TranscriptsFtsSql = """
        CREATE VIRTUAL TABLE IF NOT EXISTS transcripts_fts USING fts5(
          text, content=transcripts, content_rowid=rowid);
        """;

    private const string TranscriptsAiSql = """
        CREATE TRIGGER IF NOT EXISTS transcripts_ai AFTER INSERT ON transcripts BEGIN
          INSERT INTO transcripts_fts(rowid, text) VALUES (new.rowid, new.text);
        END;
        """;

    private const string TranscriptsAdSql = """
        CREATE TRIGGER IF NOT EXISTS transcripts_ad AFTER DELETE ON transcripts BEGIN
          INSERT INTO transcripts_fts(transcripts_fts, rowid, text)
          VALUES ('delete', old.rowid, old.text);
        END;
        """;

    private const string TranscriptsAuSql = """
        CREATE TRIGGER IF NOT EXISTS transcripts_au AFTER UPDATE ON transcripts BEGIN
          INSERT INTO transcripts_fts(transcripts_fts, rowid, text)
          VALUES ('delete', old.rowid, old.text);
          INSERT INTO transcripts_fts(rowid, text) VALUES (new.rowid, new.text);
        END;
        """;

    /// <summary>
    /// Voice todo proposals (§5.4 "one-click accept/edit/reject", §6.7): the LLM
    /// extraction pass proposes {title, notes?, due?} per transcript batch; the
    /// lifecycle lives HERE (pending → accepted/rejected), mirrored from the durable
    /// <c>voice/proposals.json</c> vault file. <c>transcript_ids</c> is a JSON array of
    /// the transcripts the proposal was derived from (no FK — it is a list);
    /// <c>todo_id</c> is set on accept (no FK — deleting a todo must not break the
    /// proposal history).
    /// </summary>
    private const string VoiceProposalsTableSql = """
        CREATE TABLE IF NOT EXISTS voice_proposals (
          id TEXT PRIMARY KEY,
          status TEXT NOT NULL,
          title TEXT NOT NULL,
          notes TEXT,
          due TEXT,
          transcript_ids TEXT,
          transcript_excerpt TEXT,
          todo_id TEXT,
          created_at TEXT NOT NULL,
          decided_at TEXT,
          vault_path TEXT
        );
        """;

    private const string VoiceProposalsStatusSql = """
        CREATE INDEX IF NOT EXISTS idx_voice_proposals_status ON voice_proposals(status);
        """;

    private const string VoiceProposalsCreatedAtSql = """
        CREATE INDEX IF NOT EXISTS idx_voice_proposals_created_at ON voice_proposals(created_at);
        """;

    /// <summary>
    /// The complete v3 voice statement set — shared by <see cref="SchemaStatements"/>
    /// (fresh databases) and <c>MigrateV2ToV3Async</c> (pre-existing databases, which
    /// also DROP the v1 draft transcripts table first when it carries <c>chunk_path</c>).
    /// </summary>
    public static IReadOnlyList<string> VoiceSchemaStatements { get; } =
    [
        TranscriptsTableSql,
        TranscriptsStartedAtSql,
        TranscriptsExtractedAtSql,
        TranscriptsFtsSql,
        TranscriptsAiSql,
        TranscriptsAdSql,
        TranscriptsAuSql,
        VoiceProposalsTableSql,
        VoiceProposalsStatusSql,
        VoiceProposalsCreatedAtSql,
    ];

    /// <summary>
    /// §6.7 "SQLite cache schema draft (v1)". Cache artifacts only — every row maps to a
    /// durable vault record id and can be regenerated from the vault.
    ///
    /// Migration-safe by construction: <see cref="InitializeAsync"/> runs the WHOLE
    /// script (every statement is IF NOT EXISTS) on every initialization, so indexes
    /// added in a later version also land on PRE-EXISTING cache DBs — no separate
    /// migration step is needed (review m8).
    /// </summary>
    public static IReadOnlyList<string> SchemaStatements { get; } =
    [
        // -- worklog ------------------------------------------------------------
        """
        CREATE TABLE IF NOT EXISTS worklog_entries (
          id TEXT PRIMARY KEY,
          started_at TEXT NOT NULL, ended_at TEXT,
          project TEXT, task TEXT, activity TEXT,
          source TEXT NOT NULL,
          window_title TEXT, process_name TEXT,
          confidence REAL, notes TEXT,
          exported_jira_id TEXT, exported_wiki_path TEXT
        );
        """,
        // Range queries (GET /api/worklog) filter + sort on started_at — without the
        // index every query is a full scan + sort (review m8).
        """
        CREATE INDEX IF NOT EXISTS idx_worklog_entries_started_at ON worklog_entries(started_at);
        """,
        """
        CREATE VIRTUAL TABLE IF NOT EXISTS worklog_fts USING fts5(
          project, task, notes, content=worklog_entries, content_rowid=rowid);
        """,
        """
        CREATE TRIGGER IF NOT EXISTS worklog_entries_ai AFTER INSERT ON worklog_entries BEGIN
          INSERT INTO worklog_fts(rowid, project, task, notes)
          VALUES (new.rowid, new.project, new.task, new.notes);
        END;
        """,
        """
        CREATE TRIGGER IF NOT EXISTS worklog_entries_ad AFTER DELETE ON worklog_entries BEGIN
          INSERT INTO worklog_fts(worklog_fts, rowid, project, task, notes)
          VALUES ('delete', old.rowid, old.project, old.task, old.notes);
        END;
        """,
        """
        CREATE TRIGGER IF NOT EXISTS worklog_entries_au AFTER UPDATE ON worklog_entries BEGIN
          INSERT INTO worklog_fts(worklog_fts, rowid, project, task, notes)
          VALUES ('delete', old.rowid, old.project, old.task, old.notes);
          INSERT INTO worklog_fts(rowid, project, task, notes)
          VALUES (new.rowid, new.project, new.task, new.notes);
        END;
        """,
        """
        CREATE TABLE IF NOT EXISTS segments (
          id TEXT PRIMARY KEY,
          kind TEXT NOT NULL,
          started_at TEXT NOT NULL, ended_at TEXT,
          trigger TEXT NOT NULL
        );
        """,
        """
        CREATE INDEX IF NOT EXISTS idx_segments_started_at ON segments(started_at);
        """,
        // -- conversations & messages -------------------------------------------
        """
        CREATE TABLE IF NOT EXISTS conversations (
          id TEXT PRIMARY KEY, provider TEXT NOT NULL,
          external_conversation_id TEXT, title TEXT, created_at TEXT
        );
        """,
        """
        CREATE TABLE IF NOT EXISTS messages (
          id TEXT PRIMARY KEY, conversation_id TEXT REFERENCES conversations(id),
          role TEXT NOT NULL, content TEXT NOT NULL, created_at TEXT,
          attachment_json TEXT
        );
        """,
        """
        CREATE VIRTUAL TABLE IF NOT EXISTS messages_fts USING fts5(
          content, content=messages, content_rowid=rowid);
        """,
        """
        CREATE TRIGGER IF NOT EXISTS messages_ai AFTER INSERT ON messages BEGIN
          INSERT INTO messages_fts(rowid, content) VALUES (new.rowid, new.content);
        END;
        """,
        """
        CREATE TRIGGER IF NOT EXISTS messages_ad AFTER DELETE ON messages BEGIN
          INSERT INTO messages_fts(messages_fts, rowid, content)
          VALUES ('delete', old.rowid, old.content);
        END;
        """,
        """
        CREATE TRIGGER IF NOT EXISTS messages_au AFTER UPDATE ON messages BEGIN
          INSERT INTO messages_fts(messages_fts, rowid, content)
          VALUES ('delete', old.rowid, old.content);
          INSERT INTO messages_fts(rowid, content) VALUES (new.rowid, new.content);
        END;
        """,
        // -- todos & actions ------------------------------------------------------
        //    v2 (Phase 5): project + vault_path (pointer to the durable
        //    todos/<date>-<slug>-<shortid>.md file) + attachment METADATA columns —
        //    §6.1: image bytes are never persisted, only kind/mime/size/name.
        //    attachment_path stays (draft schema) for future explicit file attachments.
        """
        CREATE TABLE IF NOT EXISTS todos (
          id TEXT PRIMARY KEY, title TEXT, body TEXT,
          status TEXT, due TEXT, created_at TEXT, updated_at TEXT,
          source TEXT,
          project TEXT,
          vault_path TEXT,
          attachment_path TEXT,
          attachment_kind TEXT,
          attachment_mime_type TEXT,
          attachment_size_bytes INTEGER,
          attachment_name TEXT,
          wiki_path TEXT
        );
        """,
        """
        CREATE INDEX IF NOT EXISTS idx_todos_created_at ON todos(created_at);
        """,
        // FTS5 over title+body (§6.7 cache artifact, rebuilt with the rest of the
        // index) — the TODO tab's `q` search (GET /api/todos?q=).
        """
        CREATE VIRTUAL TABLE IF NOT EXISTS todos_fts USING fts5(
          title, body, content=todos, content_rowid=rowid);
        """,
        """
        CREATE TRIGGER IF NOT EXISTS todos_ai AFTER INSERT ON todos BEGIN
          INSERT INTO todos_fts(rowid, title, body)
          VALUES (new.rowid, new.title, new.body);
        END;
        """,
        """
        CREATE TRIGGER IF NOT EXISTS todos_ad AFTER DELETE ON todos BEGIN
          INSERT INTO todos_fts(todos_fts, rowid, title, body)
          VALUES ('delete', old.rowid, old.title, old.body);
        END;
        """,
        """
        CREATE TRIGGER IF NOT EXISTS todos_au AFTER UPDATE ON todos BEGIN
          INSERT INTO todos_fts(todos_fts, rowid, title, body)
          VALUES ('delete', old.rowid, old.title, old.body);
          INSERT INTO todos_fts(rowid, title, body)
          VALUES (new.rowid, new.title, new.body);
        END;
        """,
        TodoActionsSchema,
        // -- templates & settings -------------------------------------------------
        """
        CREATE TABLE IF NOT EXISTS templates (
          id TEXT PRIMARY KEY, name TEXT NOT NULL, body TEXT NOT NULL,
          context_requirements TEXT, target TEXT,
          sort_order INTEGER, enabled INTEGER DEFAULT 1
        );
        """,
        // -- voice transcripts & proposals (v3, Phase 5 Unit 2) --------------------
        //    Shared with MigrateV2ToV3Async (VoiceSchemaStatements) — one definition,
        //    fresh DBs get them from this pass, pre-existing DBs from the migration.
        TranscriptsTableSql,
        TranscriptsStartedAtSql,
        TranscriptsExtractedAtSql,
        TranscriptsFtsSql,
        TranscriptsAiSql,
        TranscriptsAdSql,
        TranscriptsAuSql,
        VoiceProposalsTableSql,
        VoiceProposalsStatusSql,
        VoiceProposalsCreatedAtSql,
        // -- wiki -----------------------------------------------------------------
        """
        CREATE TABLE IF NOT EXISTS wiki_entries (
          id TEXT PRIMARY KEY, title TEXT, path TEXT NOT NULL,
          tags TEXT, created_at TEXT, updated_at TEXT,
          embedding BLOB,
          embedding_model TEXT NOT NULL DEFAULT 'none',
          embedding_dimensions INTEGER NOT NULL DEFAULT 0
        );
        """,
        """
        CREATE TABLE IF NOT EXISTS wiki_inbox (
          id TEXT PRIMARY KEY, title TEXT, path TEXT NOT NULL,
          source TEXT, source_context TEXT, confidence REAL,
          created_at TEXT, updated_at TEXT
        );
        """,
        // -- counters & settings ---------------------------------------------------
        """
        CREATE TABLE IF NOT EXISTS counters (
          id TEXT PRIMARY KEY, value INTEGER, fetched_at TEXT, stale INTEGER DEFAULT 0
        );
        """,
        """
        CREATE TABLE IF NOT EXISTS settings (key TEXT PRIMARY KEY, value TEXT);
        """,
        // -- vault reconciliation support (cache artifact; not part of §6.7 draft
        //    but explicitly anticipated by it: "per-record source hash/revision") ---
        """
        CREATE TABLE IF NOT EXISTS record_hashes (
          path TEXT PRIMARY KEY, hash TEXT NOT NULL, updated_at TEXT NOT NULL
        );
        """,
    ];

    /// <summary>
    /// v2 todo_actions shape — mirrors the durable vault action record one-to-one
    /// (§6.8: "every proposal shows its handler and outcome on the todo"). The vault
    /// frontmatter `actions:` list is the source of truth; rows are rebuildable.
    /// Status: pending | executed | failed | rejected.
    /// </summary>
    public const string TodoActionsSchema = """
        CREATE TABLE IF NOT EXISTS todo_actions (
          id TEXT PRIMARY KEY,
          todo_id TEXT NOT NULL REFERENCES todos(id),
          handler_id TEXT NOT NULL,
          title TEXT, body TEXT, context TEXT,
          status TEXT NOT NULL,
          created_at TEXT NOT NULL,
          executed_at TEXT,
          outcome_text TEXT,
          error TEXT,
          conversation_id TEXT
        );
        """;

    /// <summary>Best-effort deletion of a cache DB file plus its WAL/SHM sidecars (tests).</summary>
    public static void GcTryDelete(string dbPath)
    {
        foreach (var path in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (IOException)
            {
                // best effort
            }
        }
    }

    public void Dispose() { }
}
