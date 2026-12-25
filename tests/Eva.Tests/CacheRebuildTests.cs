using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;

namespace Eva.Tests;

/// <summary>Cache rebuild from the vault (§6.7): vault records → SQLite cache → FTS hits.</summary>
public sealed class CacheRebuildTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eva-rebuild-test-{Guid.NewGuid():N}");
    private readonly string _dbPath;
    private readonly EvaCache _cache;
    private readonly VaultStore _vault;

    public CacheRebuildTests()
    {
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "cache.db");
        _cache = new EvaCache(_dbPath);
        _vault = new VaultStore(_root, hashes: new SqliteRecordHashStore(_cache));
        _vault.EnsureRepositoryAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        EvaCache.GcTryDelete(_dbPath);
        TestDirectory.Delete(_root);
    }

    private async Task SeedVaultAsync()
    {
        await _cache.InitializeAsync(); // record_hashes must exist before vault writes
        await _vault.EnsureRepositoryAsync();

        await _vault.WriteRecordAsync("worklog/2026-12-20.jsonl", string.Join('\n',
            """{"id":"w1","started_at":"2026-12-20T10:00:00Z","ended_at":"2026-12-20T10:05:00Z","project":"Eva","task":"Refactoring der Datenbankpipeline","activity":"coding","source":"stage0","window_title":"Rider","process_name":"rider","confidence":0.9,"notes":"tightened the schema"}""",
            """{"id":"w2","started_at":"2026-12-20T11:00:00Z","project":"Eva","task":"Unrelated meeting","activity":"meeting","source":"stage0"}"""),
            "worklog: day 2026-12-20");

        await _vault.WriteRecordAsync("todos/todo-1.md", """
            ---
            id: todo-1
            title: Buy milk
            status: open
            source: manual
            created_at: 2026-12-20T09:00:00Z
            ---
            Buy oat milk on the way home.
            """, "todos: add todo-1");

        await _vault.WriteRecordAsync("conversations/conv-1.json", """
            {
              "id": "conv-1",
              "provider": "local",
              "title": "First chat",
              "created_at": "2026-12-20T09:30:00Z",
              "messages": [
                { "id": "m1", "role": "user", "content": "How do I rebuild the cache?", "created_at": "2026-12-20T09:30:00Z" },
                { "id": "m2", "role": "assistant", "content": "Call RebuildFromVaultAsync on the vault cache builder.", "created_at": "2026-12-20T09:30:05Z" }
              ]
            }
            """, "conversations: add conv-1");

        await _vault.WriteRecordAsync("wiki/storage.md", """
            ---
            id: wiki-storage
            title: Storage architecture
            tags: storage,sqlite
            created_at: 2026-12-20T08:00:00Z
            ---
            The Git vault is the source of truth; SQLite is a rebuildable cache.
            """, "wiki: add storage entry");

        await _vault.WriteRecordAsync("wiki/inbox/proposal-1.md", """
            ---
            id: inbox-1
            title: Draft entry
            source: template-3
            confidence: 0.7
            created_at: 2026-12-20T12:00:00Z
            ---
            AI-generated draft, not yet approved.
            """, "wiki: inbox proposal");

        await _vault.WriteRecordAsync("settings/settings.json", """{"language":"de","theme":"dark"}""", "settings: update");
    }

    [Fact]
    public async Task RebuildFromVault_ImportsAllRecordKinds()
    {
        await SeedVaultAsync();
        await _cache.InitializeAsync();

        var builder = new VaultCacheBuilder(_cache, _vault);
        var result = await builder.RebuildFromVaultAsync();

        Assert.Equal(2, result.WorklogEntries);
        Assert.Equal(1, result.Todos);
        Assert.Equal(1, result.Conversations);
        Assert.Equal(2, result.Messages);
        Assert.Equal(1, result.WikiEntries);
        Assert.Equal(1, result.WikiInbox);
        Assert.Equal(2, result.Settings);
        Assert.True(result.RecordsHashed >= 6);
    }

    [Fact]
    public async Task RebuildFromVault_FtsFindsWorklogEntry()
    {
        await SeedVaultAsync();
        await _cache.InitializeAsync();

        var builder = new VaultCacheBuilder(_cache, _vault);
        await builder.RebuildFromVaultAsync();

        var worklogs = new WorklogRepository(_cache);
        var hits = await worklogs.SearchAsync("Datenbankpipeline");
        Assert.Single(hits);
        Assert.Equal("w1", hits[0].Id);
        Assert.Equal("Refactoring der Datenbankpipeline", hits[0].Task);

        // FTS over messages works too.
        var conversations = new ConversationRepository(_cache);
        var chatHits = await conversations.SearchAsync("RebuildFromVaultAsync");
        Assert.Single(chatHits);
        Assert.Equal("conv-1", chatHits[0].ConversationId);
    }

    [Fact]
    public async Task RebuildFromVault_PopulatesTodosWikiAndSettings()
    {
        await SeedVaultAsync();
        await _cache.InitializeAsync();

        var builder = new VaultCacheBuilder(_cache, _vault);
        await builder.RebuildFromVaultAsync();

        var todos = await new TodoRepository(_cache).GetAllAsync();
        Assert.Single(todos);
        Assert.Equal("Buy milk", todos[0].Title);
        Assert.Equal("open", todos[0].Status);

        await using var conn = _cache.CreateConnection();
        await using var wiki = conn.CreateCommand();
        wiki.CommandText = "SELECT title, path FROM wiki_entries;";
        await using var reader = await wiki.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("Storage architecture", reader.GetString(0));
        Assert.Equal("wiki/storage.md", reader.GetString(1));
        Assert.False(await reader.ReadAsync());

        await using var inbox = conn.CreateCommand();
        inbox.CommandText = "SELECT title, confidence FROM wiki_inbox;";
        await using var inboxReader = await inbox.ExecuteReaderAsync();
        Assert.True(await inboxReader.ReadAsync());
        Assert.Equal("Draft entry", inboxReader.GetString(0));
        Assert.Equal(0.7, inboxReader.GetDouble(1), 3);

        var settings = await new SettingsRepository(_cache).GetAllAsync();
        Assert.Equal("de", settings["language"]);
        Assert.Equal("dark", settings["theme"]);
    }

    [Fact]
    public async Task RebuildFromVault_IsRepeatable_AndDetectsNoExternalChangesAfterwards()
    {
        await SeedVaultAsync();
        await _cache.InitializeAsync();

        var builder = new VaultCacheBuilder(_cache, _vault);
        await builder.RebuildFromVaultAsync();
        await builder.RebuildFromVaultAsync(); // idempotent

        Assert.Empty(await _vault.DetectExternalChangesAsync());
    }

    [Fact]
    public async Task RebuildFromVault_MissingVaultDirectories_AreSkippedNotFatal()
    {
        // MINOR 5: a vault may legitimately lack worklog/ or wiki/inbox/.
        await _vault.EnsureRepositoryAsync();
        Directory.Delete(Path.Combine(_root, "worklog"), recursive: true);
        Directory.Delete(Path.Combine(_root, "wiki", "inbox"), recursive: true);

        var builder = new VaultCacheBuilder(_cache, _vault);
        var result = await builder.RebuildFromVaultAsync(); // must not throw

        Assert.Equal(0, result.WorklogEntries);
        Assert.Equal(0, result.WikiInbox);
    }

    [Fact]
    public async Task Rebuild_AfterCacheDeleted_RestoresSettingsFromVault()
    {
        // MAJOR 2 required test: cache DB is disposable — the vault must bring
        // settings back on rebuild. Wave 2b (CR 2026-12-25): the template system is
        // REMOVED (§5.3 retired) — a leftover vault templates/ folder stays user data
        // on disk and is NEVER imported (no templates table in the schema anymore).
        var paths = new EvaPaths
        {
            ConfigDir = Path.Combine(_root, "config"),
            DataDir = Path.Combine(_root, "data"),
            VaultDir = _root,
            Port = 5080,
        };
        await _cache.InitializeAsync(); // schema must exist before the first write
        var settingsService = new SettingsService(new SettingsRepository(_cache), paths, _vault);

        await settingsService.UpdateAsync(new Dictionary<string, string> { ["language"] = "de" });

        // A legacy user template file on disk — the rebuild must survive it.
        await _vault.WriteRecordAsync("templates/t-user.json", """
            {"id":"t-user","name":"My template","body":"mine {text}","sortOrder":3,"enabled":true}
            """, "templates: legacy user file");

        // Wipe the cache entirely (the "cache DB löschen" scenario).
        EvaCache.GcTryDelete(_dbPath);
        using var freshCache = new EvaCache(_dbPath);
        await freshCache.InitializeAsync();

        var builder = new VaultCacheBuilder(freshCache, _vault);
        var result = await builder.RebuildFromVaultAsync();

        Assert.Equal(1, result.Settings);
        Assert.Equal("de", (await new SettingsRepository(freshCache).GetAllAsync())["language"]);

        // The templates file survived on disk (user data) and the fresh cache has no
        // templates table at all (schema v9 drops it).
        Assert.True(File.Exists(Path.Combine(_root, "templates", "t-user.json")));
        await using (var conn = new Microsoft.Data.Sqlite.SqliteConnection(freshCache.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='templates';";
            Assert.Equal(0L, (long)(await cmd.ExecuteScalarAsync() ?? 0L));
        }
    }
}
