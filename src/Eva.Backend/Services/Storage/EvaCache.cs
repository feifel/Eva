using Microsoft.Data.Sqlite;

namespace Eva.Backend.Services.Storage;

/// <summary>
/// SQLite cache/index per SPECS §6.7 — local, rebuildable from the Git vault, never the
/// source of truth. FTS5 is included in Microsoft.Data.Sqlite; sqlite-vec is NOT used
/// (BLOB fallback columns suffice, §15 risk 7).
/// </summary>
public sealed class EvaCache : IDisposable
{
    public const int SchemaVersion = 1;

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
            await using var set = conn.CreateCommand();
            set.CommandText = $"PRAGMA user_version = {SchemaVersion};";
            await set.ExecuteNonQueryAsync(ct);
        }
    }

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
        """
        CREATE TABLE IF NOT EXISTS todos (
          id TEXT PRIMARY KEY, title TEXT, body TEXT,
          status TEXT, due TEXT, created_at TEXT, updated_at TEXT,
          source TEXT,
          attachment_path TEXT,
          wiki_path TEXT
        );
        """,
        """
        CREATE TABLE IF NOT EXISTS todo_actions (
          id TEXT PRIMARY KEY, todo_id TEXT REFERENCES todos(id),
          proposal TEXT NOT NULL, handler_id TEXT,
          status TEXT NOT NULL,
          outcome TEXT, created_at TEXT
        );
        """,
        // -- templates & settings -------------------------------------------------
        """
        CREATE TABLE IF NOT EXISTS templates (
          id TEXT PRIMARY KEY, name TEXT NOT NULL, body TEXT NOT NULL,
          context_requirements TEXT, target TEXT,
          sort_order INTEGER, enabled INTEGER DEFAULT 1
        );
        """,
        """
        CREATE TABLE IF NOT EXISTS transcripts (
          id TEXT PRIMARY KEY, chunk_path TEXT, text TEXT,
          language TEXT, created_at TEXT, todo_proposal_ids TEXT
        );
        """,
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
