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
}
