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
    /// 4 = Phase 6 Unit 1 (Wiki): `wiki_entries` gains the cache-side document columns
    ///     (body, context toggle, source, source_context) and `wiki_entries_fts` lands
    ///     — the accepted-wiki FTS leg of §5.5 tab 4 search. Embedding columns stay
    ///     as they are (NULL/'none'/0 until Unit 2 fills them).
    /// 5 = Phase 6 Unit 2 (Wiki embeddings): `wiki_entries` gains `embedding_hash`
    ///     (SHA-256 of the deterministic §6.7 document string the stored vector was
    ///     computed from) — the idempotence mechanism: an unchanged document + unchanged
    ///     model identity never re-embeds. §6.7 index identity (model/revision/SHA/dims)
    ///     lives in the `settings` table (`wiki_embeddings_identity`); a mismatch clears
    ///     ALL vectors so old and new never mix.
    /// 6 = Phase 8/9: `counters` gains `source` (who produced the value).
    /// 7 = Phase 10B (Request pipeline, §6.10): `requests`, `request_actions` and
    ///     `skills` land — the cache mirror of the request pipeline (pointer workflow
    ///     folders + data folders + vault skill contracts). Additive: the legacy
    ///     proposal mirrors (`wiki_inbox`, `voice_proposals`, `todo_actions`) are only
    ///     RETIRED in Phase 10D — 10B ships alongside them untouched.
    /// 8 = Phase 10D-2a: `requests` gains `source_ref` (the `metadata.json
    ///     source.reference` value) so the `GET /api/requests?sourceRef=` filter and the
    ///     producer dedupe/idempotence queries run over the cache mirror, not a vault
    ///     scan. Additive column — fresh databases get it from the CREATE TABLE, a
    ///     pre-existing v7 database via ALTER TABLE ADD COLUMN.
    /// 9 = Wave 2b (CR 2026-12-25): the template system is REMOVED (§5.3 retired) —
    ///     the `templates` cache table is DROPPED on pre-existing databases (fresh
    ///     databases never get a CREATE for it anymore). The vault `templates/` folder
    ///     is user data and stays untouched on disk.
    /// 10 = Wave 3a (CR 2026-12-25): the §6.1 interaction-based worklog model —
    ///     `worklog_entries` gains `kind` (interaction/inactivity/idle-capture/manual/
    ///     activity; legacy NULL rows read as "activity" at every read site — the
    ///     tolerant default, NO vault rewrite), `jira_ticket` (the Tempo anchor, §6.1)
    ///     and `capture_path` (the OUTSIDE-the-vault idle-capture PNG reference, §6.1
    ///     5-day retention). `worklog_fts` is reshaped to index kind + jira_ticket:
    ///     FTS5 cannot ALTER a virtual table, so the migration drops the old triggers
    ///     + table and recreates them from the shared constants, then one 'rebuild'.
    /// </summary>
    /// 11 = Wave 5a (CR 2026-12-25): todos ARE <c>ToDo</c> requests (§16) — the
    ///     <c>requests</c> mirror gains the todo projection (<c>body</c> for the
    ///     wire-stable <c>/api/todos</c> list, <c>source_kind</c>, <c>todo_due</c>,
    ///     <c>todo_done</c>, <c>todo_project</c> + attachment metadata columns) and
    ///     <c>request_actions</c> gains <c>conversation_id</c> (the chat-confirm
    ///     binding lookup). All ADDITIVE columns — a pre-existing database keeps its
    ///     rows (NULL todo fields read as "not done, no due/project").
    /// 12 = Wave 12 (CR 2026-12-27, Requests UI unification): <c>request_actions</c>
    ///     gains the persisted ReviewApp review fields <c>selected</c> (the checkbox
    ///     state, default true) and <c>removed</c> (add/remove audit flag, default
    ///     false) — the mirrors of the <c>action-NN.md</c> frontmatter fields. Both
    ///     ADDITIVE (a pre-existing database keeps its rows; NULL reads as the
    ///     defaults).
    public const int SchemaVersion = 12;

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

        // v4 pre-pass: an EXISTING (pre-v4) wiki_entries table must gain the new
        // columns BEFORE the shared schema script below creates wiki_entries_fts and
        // its triggers — SQLite validates trigger column references (new.body …) at
        // CREATE TRIGGER time and would reject them otherwise. Fresh databases skip
        // this (the table does not exist yet; SchemaStatements creates the full v4
        // shape in order). MigrateV3ToV4Async re-runs the same idempotent helper.
        if (await TableExistsAsync(conn, "wiki_entries", ct))
            await EnsureWikiV4ColumnsAsync(conn, ct);

        // v5 pre-pass: an EXISTING (pre-v5) wiki_entries table gains embedding_hash
        // (Unit 2 idempotence mechanism). Independent of the v4 pre-pass — a v3 table
        // gets both column sets before the schema script + triggers run.
        if (await TableExistsAsync(conn, "wiki_entries", ct))
            await EnsureWikiV5ColumnsAsync(conn, ct);

        // v10 pre-pass (Wave 3a, §6.1): an EXISTING (pre-v10) worklog_entries table
        // must gain kind/jira_ticket/capture_path BEFORE the shared schema script
        // below creates the worklog FTS triggers — SQLite validates trigger column
        // references (new.kind …) at CREATE TRIGGER time and would reject them
        // otherwise (the same reason the v4/v5 wiki pre-passes exist). Fresh
        // databases skip this (the table does not exist yet; SchemaStatements
        // creates the full v10 shape in order). The v10 migration below re-runs the
        // same idempotent helper.
        if (await TableExistsAsync(conn, "worklog_entries", ct))
            await EnsureWorklogV10ColumnsAsync(conn, ct);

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
            if (current < 4)
                await MigrateV3ToV4Async(conn, ct);
            if (current < 5)
                await MigrateV4ToV5Async(conn, ct);
            if (current < 6 && !await ColumnExistsAsync(conn, "counters", "source", ct))
            {
                await using var add = conn.CreateCommand();
                add.CommandText = "ALTER TABLE counters ADD COLUMN source TEXT;";
                await add.ExecuteNonQueryAsync(ct);
            }
            // v7 (Phase 10B, §6.10): `requests`/`request_actions`/`skills` are pure
            // ADDITIVE tables — they arrive through SchemaStatements (IF NOT EXISTS) on
            // every initialization, so a pre-existing v6 database needs no reshaping.
            // The legacy proposal mirrors are retired in Phase 10D, NOT here (10B is
            // additive: Todo/Wiki/voice stores stay untouched).

            // v8 (Phase 10D-2a): `requests` gains `source_ref` (the metadata.json
            // source.reference value) — a pre-existing v7 database needs the column
            // added (fresh databases get it from the CREATE TABLE in SchemaStatements).
            if (current < 8 && !await ColumnExistsAsync(conn, "requests", "source_ref", ct))
            {
                await using var addRef = conn.CreateCommand();
                addRef.CommandText = "ALTER TABLE requests ADD COLUMN source_ref TEXT;";
                await addRef.ExecuteNonQueryAsync(ct);
            }

            // v9 (Wave 2b): the template system is removed (§5.3 retired) — a
            // pre-existing database still carries the `templates` table; drop it so
            // the cache shape matches the code (no TemplateRepository exists anymore).
            // Idempotent via IF EXISTS; fresh databases never create it.
            if (current < 9)
            {
                await using var dropTemplates = conn.CreateCommand();
                dropTemplates.CommandText = "DROP TABLE IF EXISTS templates;";
                await dropTemplates.ExecuteNonQueryAsync(ct);
            }

            // v10 (Wave 3a, §6.1): the worklog entries table gains kind/jira_ticket/
            // capture_path (additive columns — a pre-existing table keeps its rows;
            // their NULL kind reads as "activity" everywhere, the tolerant legacy
            // default). worklog_fts CANNOT be reshaped in place (FTS5 virtual tables
            // have no ALTER): drop the old triggers + table, recreate them from the
            // shared v10 constants (the same ones SchemaStatements uses for fresh
            // databases) and re-derive the whole index with one 'rebuild' — the same
            // pattern the v4→v5 wiki migration uses. Idempotent for fresh databases
            // (the columns exist → ALTERs skip; the drop/recreate just re-runs).
            if (current < 10)
            {
                await EnsureWorklogV10ColumnsAsync(conn, ct);

                foreach (var statement in WorklogFtsReshapeStatements)
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = statement;
                    await cmd.ExecuteNonQueryAsync(ct);
                }
            }

            // v11 (Wave 5a): todos ARE ToDo requests (§16) — additive projection
            // columns on requests + the chat-confirm binding column on request_actions.
            // Table/column names are hardcoded constants (never user input). Fresh
            // databases already carry the columns from SchemaStatements — the ALTERs
            // skip via the ColumnExists guard; the lookup index is created here for
            // BOTH paths (a fresh v11 database also runs this block: current < 11).
            if (current < 11)
            {
                var additiveColumns = new (string Table, string Column, string Type)[]
                {
                    ("requests", "body", "TEXT"),
                    ("requests", "source_kind", "TEXT"),
                    ("requests", "todo_due", "TEXT"),
                    ("requests", "todo_done", "INTEGER"),
                    ("requests", "todo_project", "TEXT"),
                    ("requests", "todo_att_kind", "TEXT"),
                    ("requests", "todo_att_mime", "TEXT"),
                    ("requests", "todo_att_size", "INTEGER"),
                    ("requests", "todo_att_name", "TEXT"),
                    ("request_actions", "conversation_id", "TEXT"),
                };
                foreach (var (table, column, type) in additiveColumns)
                {
                    if (await ColumnExistsAsync(conn, table, column, ct))
                        continue;
                    await using var add = conn.CreateCommand();
                    add.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {type};";
                    await add.ExecuteNonQueryAsync(ct);
                }

                await using var addConvIndex = conn.CreateCommand();
                addConvIndex.CommandText =
                    "CREATE INDEX IF NOT EXISTS idx_request_actions_conversation " +
                    "ON request_actions(task_type, conversation_id);";
                await addConvIndex.ExecuteNonQueryAsync(ct);
            }

            // v12 (Wave 12): request_actions gains the persisted ReviewApp review
            // fields (selected/removed — mirrors of the action-NN.md frontmatter).
            // ADDITIVE only: a pre-existing v11 database keeps its rows (NULL reads
            // as the defaults — selected true / removed false, the tolerant read the
            // repository applies).
            if (current < 12)
            {
                var v12Columns = new (string Table, string Column, string Type)[]
                {
                    ("request_actions", "selected", "INTEGER"),
                    ("request_actions", "removed", "INTEGER"),
                };
                foreach (var (table, column, type) in v12Columns)
                {
                    if (await ColumnExistsAsync(conn, table, column, ct))
                        continue;
                    await using var add = conn.CreateCommand();
                    add.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {type};";
                    await add.ExecuteNonQueryAsync(ct);
                }
            }

            await using var set = conn.CreateCommand();
            set.CommandText = $"PRAGMA user_version = {SchemaVersion};";
            await set.ExecuteNonQueryAsync(ct);
        }

        // v8 (Phase 10D-2a): the source_ref index is created HERE — after the version
        // migrations — because a pre-existing v7 database only gains the column via the
        // ALTER TABLE above; running CREATE INDEX from SchemaStatements (which executes
        // BEFORE the migrations) would reference a not-yet-existing column. IF NOT
        // EXISTS makes this idempotent for fresh databases (column from the CREATE
        // TABLE) and already-v8 databases.
        await using var refIndex = conn.CreateCommand();
        refIndex.CommandText = RequestsSourceRefSql;
        await refIndex.ExecuteNonQueryAsync(ct);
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

    /// <summary>
    /// v3 → v4 (Phase 6 Unit 1, Wiki):
    /// <list type="bullet">
    ///   <item><c>wiki_entries</c> gains the cache-side document columns: <c>body</c>
    ///     (the Markdown body mirrored from the vault file — the FTS leg needs it and
    ///     the cache must never require a vault read per search), <c>context</c>
    ///     (the §5.5 chat-context toggle), <c>source</c> (provenance) and
    ///     <c>source_context</c> (the inbox proposal's origin note, kept on the
    ///     accepted entry as provenance). Added one by one, only when missing
    ///     (idempotent) — a pre-existing v3 table keeps its rows.</item>
    ///   <item><c>wiki_entries_fts</c> lands (external-content FTS5 over title/tags/
    ///     body, same trigger pattern as todos/transcripts). INBOX proposals are NEVER
    ///     indexed here — pending entries stay excluded from search until approval
    ///     (§6.7/§16 "Wiki inbox"), structurally: there is no inbox FTS table.</item>
    /// </list>
    /// Embedding columns (<c>embedding</c>/<c>embedding_model</c>/
    /// <c>embedding_dimensions</c>) are untouched: Unit 2 fills them; the spike verdict
    /// (see <see cref="WikiSchemaStatements"/> comment + Services/Wiki/WikiRepository.cs)
    /// keeps the BLOB fallback — no sqlite-vec native dependency.
    /// </summary>
    private static async Task MigrateV3ToV4Async(SqliteConnection conn, CancellationToken ct)
    {
        await EnsureWikiV4ColumnsAsync(conn, ct);

        foreach (var statement in WikiSchemaStatements)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = statement;
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>
    /// v4 → v5 (Phase 6 Unit 2, Wiki embeddings):
    /// <list type="bullet">
    ///   <item><c>wiki_entries</c> gains <c>embedding_hash</c> — the SHA-256 (lower hex)
    ///     of the deterministic §6.7 document string (title + tags + body, truncated per
    ///     the §6.7 text-prep rule) that the stored vector was computed from. Skip rule:
    ///     unchanged document + unchanged model identity ⇒ never re-embed. Added one by
    ///     one, only when missing (idempotent) — a pre-existing v4 table keeps its rows
    ///     (their embedding_hash stays NULL → the rebuild pass treats them as needing a
    ///     vector).</item>
    /// </list>
    /// The index identity itself (model ID + revision + GGUF SHA-256 + dimensions, §6.7)
    /// is NOT a column — it lives in the <c>settings</c> table under
    /// <c>wiki_embeddings_identity</c> (one value per cache, not per row).
    /// </summary>
    private static async Task MigrateV4ToV5Async(SqliteConnection conn, CancellationToken ct)
    {
        await EnsureWikiV5ColumnsAsync(conn, ct);

        // The FTS table is external-content over wiki_entries and its triggers only
        // fire on FUTURE mutations — a legacy DB whose rows predate the triggers (or
        // whose FTS table was missing entirely and got created empty by SchemaStatements
        // above) would silently lose search. One 'rebuild' command re-derives the whole
        // index from the content table; idempotent and cheap for a single-user corpus.
        await using var rebuild = conn.CreateCommand();
        rebuild.CommandText = "INSERT INTO wiki_entries_fts(wiki_entries_fts) VALUES('rebuild');";
        await rebuild.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Adds the v5 wiki_entries columns one by one, only when missing (idempotent) —
    /// called from the InitializeAsync pre-pass (existing pre-v5 tables) and from
    /// <see cref="MigrateV4ToV5Async"/>.
    /// </summary>
    private static async Task EnsureWikiV5ColumnsAsync(SqliteConnection conn, CancellationToken ct)
    {
        foreach (var (column, definition) in new[]
                 {
                     ("embedding_hash", "TEXT"),
                 })
        {
            if (!await ColumnExistsAsync(conn, "wiki_entries", column, ct))
            {
                await using var add = conn.CreateCommand();
                add.CommandText = $"ALTER TABLE wiki_entries ADD COLUMN {column} {definition};";
                await add.ExecuteNonQueryAsync(ct);
            }
        }
    }

    /// <summary>
    /// Adds the v4 wiki_entries columns one by one, only when missing (idempotent) —
    /// called from the InitializeAsync pre-pass (existing pre-v4 tables) and from
    /// <see cref="MigrateV3ToV4Async"/>. A pre-existing v3 table keeps its rows.
    /// </summary>
    private static async Task EnsureWikiV4ColumnsAsync(SqliteConnection conn, CancellationToken ct)
    {
        foreach (var (column, definition) in new[]
                 {
                     ("body", "TEXT"),
                     ("context", "INTEGER NOT NULL DEFAULT 0"),
                     ("source", "TEXT"),
                     ("source_context", "TEXT"),
                 })
        {
            if (!await ColumnExistsAsync(conn, "wiki_entries", column, ct))
            {
                await using var add = conn.CreateCommand();
                add.CommandText = $"ALTER TABLE wiki_entries ADD COLUMN {column} {definition};";
                await add.ExecuteNonQueryAsync(ct);
            }
        }
    }

    /// <summary>
    /// Adds the v10 worklog_entries columns one by one, only when missing
    /// (idempotent) — called from the InitializeAsync pre-pass (existing pre-v10
    /// tables, BEFORE the FTS triggers are created) and from the v10 migration.
    /// A pre-existing table keeps its rows; their NULL kind reads as "activity"
    /// at every read site (the §6.1 tolerant default — no vault rewrite).
    /// </summary>
    private static async Task EnsureWorklogV10ColumnsAsync(SqliteConnection conn, CancellationToken ct)
    {
        foreach (var (column, definition) in new[]
                 {
                     ("kind", "TEXT"),
                     ("jira_ticket", "TEXT"),
                     ("capture_path", "TEXT"),
                 })
        {
            if (!await ColumnExistsAsync(conn, "worklog_entries", column, ct))
            {
                await using var add = conn.CreateCommand();
                add.CommandText = $"ALTER TABLE worklog_entries ADD COLUMN {column} {definition};";
                await add.ExecuteNonQueryAsync(ct);
            }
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

    // -- wiki schema statements (v4, Phase 6 Unit 1) ---------------------------------
    //    Defined ONCE and referenced from both SchemaStatements (fresh databases) and
    //    MigrateV3ToV4Async (pre-existing v1–v3 databases, which gain the new
    //    wiki_entries columns first). All statements are IF NOT EXISTS.
    //
    //    EMBEDDING DECISION (sqlite-vec spike, §15 risk 7): the `wiki_entries.embedding`
    //    BLOB column is the vector store — sqlite-vec is NOT used. Microsoft.Data.Sqlite
    //    10.0.x DOES expose EnableExtensions()/LoadExtension() and the bundled e_sqlite3
    //    exports sqlite3_load_extension, so loading is mechanically possible — but only
    //    with a per-RID native vec0 shared library shipped beside the app and loaded on
    //    EVERY connection (every repository call opens one). For a single-user wiki
    //    corpus, BLOB + manual cosine in managed code is dependency-free, identical on
    //    Linux/Windows (net10.0 rule) and fast enough. Unit 2 implements the embedding
    //    leg that way.
    //
    //    FTS scope: ONLY accepted entries land here. wiki_inbox has NO FTS table —
    //    pending proposals are structurally excluded from search (§6.7/§16).
    private const string WikiEntriesFtsSql = """
        CREATE VIRTUAL TABLE IF NOT EXISTS wiki_entries_fts USING fts5(
          title, tags, body, content=wiki_entries, content_rowid=rowid);
        """;

    private const string WikiEntriesAiSql = """
        CREATE TRIGGER IF NOT EXISTS wiki_entries_ai AFTER INSERT ON wiki_entries BEGIN
          INSERT INTO wiki_entries_fts(rowid, title, tags, body)
          VALUES (new.rowid, new.title, new.tags, new.body);
        END;
        """;

    private const string WikiEntriesAdSql = """
        CREATE TRIGGER IF NOT EXISTS wiki_entries_ad AFTER DELETE ON wiki_entries BEGIN
          INSERT INTO wiki_entries_fts(wiki_entries_fts, rowid, title, tags, body)
          VALUES ('delete', old.rowid, old.title, old.tags, old.body);
        END;
        """;

    private const string WikiEntriesAuSql = """
        CREATE TRIGGER IF NOT EXISTS wiki_entries_au AFTER UPDATE ON wiki_entries BEGIN
          INSERT INTO wiki_entries_fts(wiki_entries_fts, rowid, title, tags, body)
          VALUES ('delete', old.rowid, old.title, old.tags, old.body);
          INSERT INTO wiki_entries_fts(rowid, title, tags, body)
          VALUES (new.rowid, new.title, new.tags, new.body);
        END;
        """;

    /// <summary>
    /// The v4 wiki FTS statement set — shared by <see cref="SchemaStatements"/> (fresh
    /// databases) and <c>MigrateV3ToV4Async</c> (pre-existing databases).
    /// </summary>
    public static IReadOnlyList<string> WikiSchemaStatements { get; } =
    [
        WikiEntriesFtsSql,
        WikiEntriesAiSql,
        WikiEntriesAdSql,
        WikiEntriesAuSql,
    ];

    // -- request pipeline schema (v7, Phase 10B, §6.10) ---------------------------------------
    //    Columns EXACTLY per the §6.7 schema-v7 block: the cache mirror of the request
    //    pipeline (vault = source of truth; every row maps to a durable record id and is
    //    regenerated from the vault). Additive — no legacy table is touched (the mirrors
    //    are retired in Phase 10D). No FTS over requests in 10B (the §6.10 surfaces are
    //    stage views over the workflow pointers, not free-text search).

    /// <summary>§6.7 v7: the request table (id/task_type/path/external_id/status/
    /// priority/subject/created_at/updated_at). The key is COMPOSITE (task_type, id):
    /// §6.10/SPECS2 §3.2 allocate the sequence per task type per day, so the same
    /// <c>yyyy-MM-dd-#####</c> id can exist under two task types — id alone is NOT
    /// globally unique (see §16 decision log).</summary>
    private const string RequestsTableSql = """
        CREATE TABLE IF NOT EXISTS requests (
          id TEXT NOT NULL, task_type TEXT NOT NULL, path TEXT NOT NULL,
          external_id TEXT, status TEXT NOT NULL,
          priority TEXT, subject TEXT, created_at TEXT, updated_at TEXT,
          source_ref TEXT,
          body TEXT, source_kind TEXT,
          todo_due TEXT, todo_done INTEGER, todo_project TEXT,
          todo_att_kind TEXT, todo_att_mime TEXT, todo_att_size INTEGER, todo_att_name TEXT,
          PRIMARY KEY (task_type, id)
        );
        """;

    private const string RequestsTaskTypeSql = """
        CREATE INDEX IF NOT EXISTS idx_requests_task_type ON requests(task_type);
        """;

    private const string RequestsStatusSql = """
        CREATE INDEX IF NOT EXISTS idx_requests_status ON requests(status);
        """;

    private const string RequestsSourceRefSql = """
        CREATE INDEX IF NOT EXISTS idx_requests_source_ref ON requests(source_ref);
        """;

    /// <summary>§6.7 v7: pipeline actions of a request (skill/status/summary/
    /// approved_at/executed_at/outcome). Keyed (task_type, request_id, id) — the
    /// action id <c>action-NN</c> is unique only WITHIN a request (and request ids
    /// only within a task type), so the key must carry the full namespace.</summary>
    private const string RequestActionsTableSql = """
        CREATE TABLE IF NOT EXISTS request_actions (
          id TEXT NOT NULL, task_type TEXT NOT NULL, request_id TEXT NOT NULL,
          skill TEXT NOT NULL, status TEXT NOT NULL,
          summary TEXT, approved_at TEXT, executed_at TEXT, outcome TEXT,
          conversation_id TEXT,
          selected INTEGER, removed INTEGER,
          PRIMARY KEY (task_type, request_id, id),
          FOREIGN KEY (task_type, request_id) REFERENCES requests(task_type, id)
        );
        """;

    private const string RequestActionsRequestSql = """
        CREATE INDEX IF NOT EXISTS idx_request_actions_request_id ON request_actions(request_id);
        """;

    /// <summary>§6.7 v7: vault skill contracts (<c>skills/&lt;Name&gt;/Skill.md</c>).</summary>
    private const string SkillsTableSql = """
        CREATE TABLE IF NOT EXISTS skills (
          name TEXT PRIMARY KEY, path TEXT NOT NULL, purpose TEXT, when_to_use TEXT,
          task_types TEXT, implemented_by TEXT NOT NULL
        );
        """;

    /// <summary>
    /// The complete v7 request-pipeline statement set — referenced from
    /// <see cref="SchemaStatements"/> (fresh databases) and available for a future
    /// explicit migration (all statements are IF NOT EXISTS, so re-running is safe).
    /// </summary>
    public static IReadOnlyList<string> RequestSchemaStatements { get; } =
    [
        RequestsTableSql,
        RequestsTaskTypeSql,
        RequestsStatusSql,
        RequestActionsTableSql,
        RequestActionsRequestSql,
        SkillsTableSql,
    ];

    // -- worklog FTS statements (v10, Wave 3a, §6.1) ---------------------------------------
    //    Defined ONCE and referenced from both SchemaStatements (fresh databases) and
    //    WorklogFtsReshapeStatements (the v10 migration on pre-existing databases —
    //    FTS5 virtual tables cannot be ALTERed, so the migration drops the old table +
    //    triggers and recreates them from these very constants, then rebuilds).

    private const string WorklogFtsSql = """
        CREATE VIRTUAL TABLE IF NOT EXISTS worklog_fts USING fts5(
          project, task, notes, kind, jira_ticket, content=worklog_entries, content_rowid=rowid);
        """;

    private const string WorklogFtsAiSql = """
        CREATE TRIGGER IF NOT EXISTS worklog_entries_ai AFTER INSERT ON worklog_entries BEGIN
          INSERT INTO worklog_fts(rowid, project, task, notes, kind, jira_ticket)
          VALUES (new.rowid, new.project, new.task, new.notes, new.kind, new.jira_ticket);
        END;
        """;

    private const string WorklogFtsAdSql = """
        CREATE TRIGGER IF NOT EXISTS worklog_entries_ad AFTER DELETE ON worklog_entries BEGIN
          INSERT INTO worklog_fts(worklog_fts, rowid, project, task, notes, kind, jira_ticket)
          VALUES ('delete', old.rowid, old.project, old.task, old.notes, old.kind, old.jira_ticket);
        END;
        """;

    private const string WorklogFtsAuSql = """
        CREATE TRIGGER IF NOT EXISTS worklog_entries_au AFTER UPDATE ON worklog_entries BEGIN
          INSERT INTO worklog_fts(worklog_fts, rowid, project, task, notes, kind, jira_ticket)
          VALUES ('delete', old.rowid, old.project, old.task, old.notes, old.kind, old.jira_ticket);
          INSERT INTO worklog_fts(rowid, project, task, notes, kind, jira_ticket)
          VALUES (new.rowid, new.project, new.task, new.notes, new.kind, new.jira_ticket);
        END;
        """;

    /// <summary>
    /// The v10 FTS reshape on a PRE-EXISTING database (v9 or older): the old
    /// (project, task, notes) triggers + virtual table are dropped and recreated from
    /// the v10 constants (kind + jira_ticket indexed), then one 'rebuild' re-derives
    /// the whole index from the content table — the same pattern the v4→v5 wiki
    /// migration uses. Idempotent (every step is IF [NOT] EXISTS / DROP IF EXISTS).
    /// </summary>
    public static IReadOnlyList<string> WorklogFtsReshapeStatements { get; } =
    [
        "DROP TRIGGER IF EXISTS worklog_entries_ai;",
        "DROP TRIGGER IF EXISTS worklog_entries_ad;",
        "DROP TRIGGER IF EXISTS worklog_entries_au;",
        "DROP TABLE IF EXISTS worklog_fts;",
        WorklogFtsSql,
        WorklogFtsAiSql,
        WorklogFtsAdSql,
        WorklogFtsAuSql,
        "INSERT INTO worklog_fts(worklog_fts) VALUES('rebuild');",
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
        //    v10 (Wave 3a, §6.1): kind/jira_ticket/capture_path joined the table —
        //    kind defaults to "activity" at every READ site for legacy NULL rows (the
        //    tolerant default; no vault rewrite). The FTS table indexes kind +
        //    jira_ticket too (searching a ticket number or a kind is a legitimate
        //    WorkLog-tab query); FTS5 has no ALTER, so the v10 migration reshapes an
        //    existing table via WorklogFtsReshapeStatements (drop → recreate → rebuild).
        """
        CREATE TABLE IF NOT EXISTS worklog_entries (
          id TEXT PRIMARY KEY,
          started_at TEXT NOT NULL, ended_at TEXT,
          project TEXT, task TEXT, activity TEXT,
          source TEXT NOT NULL,
          window_title TEXT, process_name TEXT,
          confidence REAL, notes TEXT,
          exported_jira_id TEXT, exported_wiki_path TEXT,
          kind TEXT, jira_ticket TEXT, capture_path TEXT
        );
        """,
        // Range queries (GET /api/worklog) filter + sort on started_at — without the
        // index every query is a full scan + sort (review m8).
        """
        CREATE INDEX IF NOT EXISTS idx_worklog_entries_started_at ON worklog_entries(started_at);
        """,
        WorklogFtsSql,
        WorklogFtsAiSql,
        WorklogFtsAdSql,
        WorklogFtsAuSql,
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
        // -- settings ----------------------------------------------------------------
        // (Wave 2b: the `templates` table is GONE — template system removed, §5.3
        // retired; pre-existing databases drop it via the v9 migration.)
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
        //    v4 (Phase 6 Unit 1): body/context/source/source_context mirror the durable
        //    vault file so search + chat-context assembly never need a vault read per
        //    query. v5 (Phase 6 Unit 2): embedding_hash is the SHA-256 of the document
        //    string the stored vector came from (idempotence); the embedding columns
        //    themselves stay NULL/'none'/0 until the embed lifecycle fills them
        //    (BLOB + manual cosine — sqlite-vec spike verdict documented above
        //    WikiSchemaStatements).
        """
        CREATE TABLE IF NOT EXISTS wiki_entries (
          id TEXT PRIMARY KEY, title TEXT, path TEXT NOT NULL,
          tags TEXT, created_at TEXT, updated_at TEXT,
          body TEXT,
          context INTEGER NOT NULL DEFAULT 0,
          source TEXT,
          source_context TEXT,
          embedding BLOB,
          embedding_model TEXT NOT NULL DEFAULT 'none',
          embedding_dimensions INTEGER NOT NULL DEFAULT 0,
          embedding_hash TEXT
        );
        """,
        """
        CREATE TABLE IF NOT EXISTS wiki_inbox (
          id TEXT PRIMARY KEY, title TEXT, path TEXT NOT NULL,
          source TEXT, source_context TEXT, confidence REAL,
          created_at TEXT, updated_at TEXT
        );
        """,
        // Accepted-entry FTS (v4) — shared definition with MigrateV3ToV4Async.
        WikiEntriesFtsSql,
        WikiEntriesAiSql,
        WikiEntriesAdSql,
        WikiEntriesAuSql,
        // -- counters & settings ---------------------------------------------------
        """
        CREATE TABLE IF NOT EXISTS counters (
          id TEXT PRIMARY KEY, value INTEGER, fetched_at TEXT, stale INTEGER DEFAULT 0, source TEXT
        );
        """,
        """
        CREATE TABLE IF NOT EXISTS settings (key TEXT PRIMARY KEY, value TEXT);
        """,
        // -- request pipeline (v7, Phase 10B, §6.10) ---------------------------------
        //    Additive cache mirror of the request pipeline: requests (data folders),
        //    request_actions (action-NN.md files) and skills (vault skill contracts).
        //    Shared definition with a future explicit migration (IF NOT EXISTS).
        ..RequestSchemaStatements,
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
