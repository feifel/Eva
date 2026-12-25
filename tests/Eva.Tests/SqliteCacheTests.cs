using Eva.Backend.Services.Storage;
using Microsoft.Data.Sqlite;

namespace Eva.Tests;

/// <summary>§6.7 schema migration: every table, FTS5 virtual table and sync trigger exists,
/// initialization is idempotent and versioned.</summary>
public sealed class SqliteCacheTests : IDisposable
{
    private string? _dbPath;

    public void Dispose()
    {
        if (_dbPath is not null)
            EvaCache.GcTryDelete(_dbPath);
    }

    private async Task<EvaCache> InitAsync()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"eva-cache-test-{Guid.NewGuid():N}.db");
        var cache = new EvaCache(_dbPath);
        await cache.InitializeAsync();
        return cache;
    }

    [Fact]
    public async Task Initialize_CreatesAllSpecTables()
    {
        using var cache = await InitAsync();
        await using var conn = cache.CreateConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type IN ('table','view') ORDER BY name;";
        var names = new HashSet<string>();
        await using (var reader = await cmd.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                names.Add(reader.GetString(0));

        foreach (var table in new[]
                 {
                     "worklog_entries", "segments", "conversations", "messages", "todos",
                     "todo_actions", "transcripts", "wiki_entries", "wiki_inbox",
                     "counters", "settings", "record_hashes",
                 })
            Assert.Contains(table, names);

        // Wave 2b (CR 2026-12-25): the template system is REMOVED — a fresh database
        // never gets a templates table (schema v9; pre-existing DBs drop it).
        Assert.DoesNotContain("templates", names);
    }

    [Fact]
    public async Task Initialize_CreatesFts5VirtualTables()
    {
        using var cache = await InitAsync();
        await using var conn = cache.CreateConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name, sql FROM sqlite_master WHERE type = 'table' AND sql LIKE '%fts5%';";
        var fts = new Dictionary<string, string>();
        await using (var reader = await cmd.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                fts[reader.GetString(0)] = reader.GetString(1);

        Assert.True(fts.ContainsKey("worklog_fts"));
        Assert.True(fts.ContainsKey("messages_fts"));
        Assert.Contains("content=worklog_entries", fts["worklog_fts"]);
        Assert.Contains("content=messages", fts["messages_fts"]);
        Assert.True(fts.ContainsKey("todos_fts")); // Phase 5 todo search (§6.7)
        Assert.Contains("content=todos", fts["todos_fts"]);
    }

    [Fact]
    public async Task Initialize_CreatesFtsSyncTriggers()
    {
        using var cache = await InitAsync();
        await using var conn = cache.CreateConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'trigger';";
        var triggers = new HashSet<string>();
        await using (var reader = await cmd.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                triggers.Add(reader.GetString(0));

        Assert.Contains("worklog_entries_ai", triggers);
        Assert.Contains("worklog_entries_ad", triggers);
        Assert.Contains("worklog_entries_au", triggers);
        Assert.Contains("messages_ai", triggers);
        Assert.Contains("todos_ai", triggers);
        Assert.Contains("todos_ad", triggers);
        Assert.Contains("todos_au", triggers);
    }

    [Fact]
    public async Task Initialize_IsIdempotent_AndVersionsSchema()
    {
        using var cache = await InitAsync();
        await cache.InitializeAsync(); // second run must not throw
        await cache.InitializeAsync(); // nor a third

        await using var conn = cache.CreateConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        Assert.Equal(EvaCache.SchemaVersion, (long)(await cmd.ExecuteScalarAsync() ?? 0L));
    }

    [Fact]
    public async Task Fts_TriggersKeepWorklogSearchInSync()
    {
        using var cache = await InitAsync();
        var repo = new WorklogRepository(cache);
        await repo.UpsertEntryAsync(new WorklogEntryRow(
            Id: "w1", StartedAt: "2026-12-20T10:00:00Z", EndedAt: null,
            Project: "Eva", Task: "Refactoring der Datenbankpipeline", Activity: "coding",
            Source: "stage0", WindowTitle: "Rider", ProcessName: "rider",
            Confidence: 0.9, Notes: null, ExportedJiraId: null, ExportedWikiPath: null,
            Kind: "activity", JiraTicket: null, CapturePath: null));

        var hits = await repo.SearchAsync("Datenbankpipeline");
        Assert.Single(hits);
        Assert.Equal("w1", hits[0].Id);

        // Update keeps FTS in sync (delete+reinsert trigger).
        await repo.UpsertEntryAsync(hits[0] with { Task = "ganz anderes Thema" });
        Assert.Empty(await repo.SearchAsync("Datenbankpipeline"));
        Assert.Single(await repo.SearchAsync("Thema"));
    }

    // -- started_at indexes (review m8) ---------------------------------------------------------

    [Fact]
    public async Task Initialize_FreshDb_CreatesStartedAtIndexes_UsedByRangeQuery()
    {
        using var cache = await InitAsync();
        await using var conn = cache.CreateConnection();

        var names = await IndexNamesAsync(conn);
        Assert.Contains("idx_worklog_entries_started_at", names);
        Assert.Contains("idx_segments_started_at", names);

        // The range query (GET /api/worklog) actually USES the index — not a full
        // scan + sort.
        await using var plan = conn.CreateCommand();
        plan.CommandText = "EXPLAIN QUERY PLAN SELECT id FROM worklog_entries WHERE started_at >= $from ORDER BY started_at;";
        plan.Parameters.AddWithValue("$from", "2026-01-01");
        var detail = string.Join("\n", await PlanDetailsAsync(plan));
        Assert.Contains("idx_worklog_entries_started_at", detail);
    }

    [Fact]
    public async Task Initialize_UpgradedDb_GainsStartedAtIndexes()
    {
        // An EXISTING cache DB created before the indexes landed (pre-migration shape:
        // the tables, no indexes) must gain them on the next InitializeAsync — the
        // schema script re-runs in full (every statement IF NOT EXISTS), so no separate
        // migration step is needed (review m8).
        _dbPath = Path.Combine(Path.GetTempPath(), $"eva-cache-test-{Guid.NewGuid():N}.db");
        using (var legacy = new SqliteConnection($"Data Source={_dbPath}"))
        {
            legacy.Open();
            await using var cmd = legacy.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE worklog_entries (
                  id TEXT PRIMARY KEY, started_at TEXT NOT NULL, ended_at TEXT,
                  project TEXT, task TEXT, activity TEXT, source TEXT NOT NULL,
                  window_title TEXT, process_name TEXT, confidence REAL, notes TEXT,
                  exported_jira_id TEXT, exported_wiki_path TEXT);
                CREATE TABLE segments (
                  id TEXT PRIMARY KEY, kind TEXT NOT NULL, started_at TEXT NOT NULL,
                  ended_at TEXT, trigger TEXT NOT NULL);
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        using var cache = new EvaCache(_dbPath);
        await cache.InitializeAsync();
        await using var conn = cache.CreateConnection();

        var names = await IndexNamesAsync(conn);
        Assert.Contains("idx_worklog_entries_started_at", names);
        Assert.Contains("idx_segments_started_at", names);
    }

    [Fact]
    public async Task Initialize_LegacyV1Db_MigratesTodosShape_AndResetsTodoActions()
    {
        // An EXISTING v1 cache DB (Phase 1–4 shape): todos without the Phase-5 columns
        // and todo_actions in the §6.7 draft shape. InitializeAsync must bring it to v2:
        // new columns added (idempotent), todo_actions reshaped to the durable vault
        // record (dropped + recreated — cache data is rebuildable and no writer ever
        // produced action rows).
        _dbPath = Path.Combine(Path.GetTempPath(), $"eva-cache-test-{Guid.NewGuid():N}.db");
        using (var legacy = new SqliteConnection($"Data Source={_dbPath}"))
        {
            legacy.Open();
            await using var cmd = legacy.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE todos (
                  id TEXT PRIMARY KEY, title TEXT, body TEXT,
                  status TEXT, due TEXT, created_at TEXT, updated_at TEXT,
                  source TEXT, attachment_path TEXT, wiki_path TEXT);
                CREATE TABLE todo_actions (
                  id TEXT PRIMARY KEY, todo_id TEXT REFERENCES todos(id),
                  proposal TEXT NOT NULL, handler_id TEXT,
                  status TEXT NOT NULL, outcome TEXT, created_at TEXT);
                PRAGMA user_version = 1;
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        using var cache = new EvaCache(_dbPath);
        await cache.InitializeAsync();
        await using var conn = cache.CreateConnection();

        // todos gained the Phase-5 columns …
        foreach (var column in new[]
                 {
                     "project", "vault_path", "attachment_kind", "attachment_mime_type",
                     "attachment_size_bytes", "attachment_name",
                 })
        {
            await using var check = conn.CreateCommand();
            check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('todos') WHERE name = $name;";
            check.Parameters.AddWithValue("$name", column);
            Assert.Equal(1L, (long)(await check.ExecuteScalarAsync() ?? 0L));
        }

        // … todo_actions is now the v2 shape (the draft's `proposal`/`outcome` are gone).
        var actionColumns = new HashSet<string>();
        await using var cols = conn.CreateCommand();
        cols.CommandText = "SELECT name FROM pragma_table_info('todo_actions');";
        await using (var reader = await cols.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                actionColumns.Add(reader.GetString(0));
        Assert.DoesNotContain("proposal", actionColumns);
        Assert.DoesNotContain("outcome", actionColumns);
        foreach (var column in new[]
                 {
                     "todo_id", "handler_id", "title", "body", "context", "status",
                     "created_at", "executed_at", "outcome_text", "error", "conversation_id",
                 })
            Assert.Contains(column, actionColumns);

        // The v2 table still works end-to-end (insert a todo + an action row).
        var repo = new Eva.Backend.Services.Storage.TodoRepository(cache);
        await repo.UpsertAsync(new Eva.Backend.Services.Storage.TodoRow(
            "t1", "Migrated todo", null, "open", null, null, null, "manual",
            "Eva", "todos/2026-12-22-t1.md", null, null, null, null, null, null));
        await repo.UpsertActionsAsync("t1",
        [
            new Eva.Backend.Services.Storage.TodoActionRow(
                "a1", "t1", "todo.create", null, null, null,
                "pending", "2026-12-22T10:00:00Z", null, null, null, null),
        ]);
        Assert.Single(await repo.GetActionsAsync("t1"));

        await using var version = conn.CreateCommand();
        version.CommandText = "PRAGMA user_version;";
        Assert.Equal(EvaCache.SchemaVersion, (long)(await version.ExecuteScalarAsync() ?? 0L));

        // Re-initialization is a no-op (idempotent migration).
        await cache.InitializeAsync();
    }

    [Fact]
    public async Task Fts_TriggersKeepTodoSearchInSync()
    {
        using var cache = await InitAsync();
        var repo = new Eva.Backend.Services.Storage.TodoRepository(cache);
        await repo.UpsertAsync(new Eva.Backend.Services.Storage.TodoRow(
            "t1", "Database migration", "tighten the schema", "open", null,
            "2026-12-20T10:00:00Z", "2026-12-20T10:00:00Z", "manual",
            null, null, null, null, null, null, null, null));

        Assert.Single(await repo.SearchAsync("migration"));
        Assert.Single(await repo.SearchAsync("schema")); // body is indexed too

        // Update keeps FTS in sync (delete+reinsert trigger).
        var row = (await repo.GetAllAsync())[0];
        await repo.UpsertAsync(row with { Title = "Ganz anderes Thema", Body = null });
        Assert.Empty(await repo.SearchAsync("migration"));
        Assert.Single(await repo.SearchAsync("Thema"));

        // Delete removes the index entry.
        await repo.DeleteAsync("t1");
        Assert.Empty(await repo.SearchAsync("Thema"));
    }

    private static async Task<HashSet<string>> IndexNamesAsync(SqliteConnection conn)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index';";
        var names = new HashSet<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            names.Add(reader.GetString(0));
        return names;
    }

    private static async Task<List<string>> PlanDetailsAsync(SqliteCommand cmd)
    {
        var details = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            details.Add(reader.GetString(3)); // the EXPLAIN QUERY PLAN "detail" column
        return details;
    }
}
