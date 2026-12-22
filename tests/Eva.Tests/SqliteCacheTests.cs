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
                     "todo_actions", "templates", "transcripts", "wiki_entries", "wiki_inbox",
                     "counters", "settings", "record_hashes",
                 })
            Assert.Contains(table, names);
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
            Confidence: 0.9, Notes: null, ExportedJiraId: null, ExportedWikiPath: null));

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
