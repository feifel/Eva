using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Wiki;
using Microsoft.Data.Sqlite;

namespace Eva.Tests;

/// <summary>
/// Cache-schema tests for the v4 wiki shape (Phase 6 Unit 1): the legacy v3 → v4
/// migration on a PRE-EXISTING database (columns + FTS table + triggers land, rows are
/// preserved, version bumps to 4, re-run is idempotent), the FTS trigger discipline
/// (insert/update/delete keep the index in sync) and rebuild convergence — the vault
/// files re-import COMPLETELY (body, context flag, source, provenance, confidence)
/// with the embedding columns left at their Unit-2 defaults (NULL / 'none' / 0).
/// </summary>
public sealed class WikiCacheSchemaTests : IDisposable
{
    private readonly string _dbPath =
        Path.Combine(Path.GetTempPath(), $"eva-wiki-schema-test-{Guid.NewGuid():N}.db");

    public void Dispose() => EvaCache.GcTryDelete(_dbPath);

    private static async Task<long> ScalarAsync(SqliteConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return (long)(await cmd.ExecuteScalarAsync() ?? 0L);
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection conn, string table)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
        cmd.Parameters.AddWithValue("$name", table);
        return (long)(await cmd.ExecuteScalarAsync() ?? 0L) > 0;
    }

    private static async Task<bool> TriggerExistsAsync(SqliteConnection conn, string trigger)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'trigger' AND name = $name;";
        cmd.Parameters.AddWithValue("$name", trigger);
        return (long)(await cmd.ExecuteScalarAsync() ?? 0L) > 0;
    }

    private static async Task<bool> ColumnExistsAsync(SqliteConnection conn, string table, string column)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info($table) WHERE name = $column;";
        cmd.Parameters.AddWithValue("$table", table);
        cmd.Parameters.AddWithValue("$column", column);
        return (long)(await cmd.ExecuteScalarAsync() ?? 0L) > 0;
    }

    // -- v3 → v4 migration on a pre-existing database ----------------------------------------------

    [Fact]
    public async Task Initialize_LegacyV3Db_MigratesWikiShape_PreservesRows_Idempotent()
    {
        // An EXISTING v3 cache DB (Phase 1–5 shape): wiki_entries WITHOUT the v4 document
        // columns (the Phase-1 scaffold created it with just id/title/path/tags/timestamps
        // + the embedding placeholders) and wiki_inbox in its unchanged shape. One row
        // pre-exists — the migration must not lose it.
        await using (var legacy = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await legacy.OpenAsync();
            await using var cmd = legacy.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE wiki_entries (
                  id TEXT PRIMARY KEY, title TEXT, path TEXT NOT NULL,
                  tags TEXT, created_at TEXT, updated_at TEXT,
                  embedding BLOB,
                  embedding_model TEXT NOT NULL DEFAULT 'none',
                  embedding_dimensions INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE wiki_inbox (
                  id TEXT PRIMARY KEY, title TEXT, path TEXT NOT NULL,
                  source TEXT, source_context TEXT, confidence REAL,
                  created_at TEXT, updated_at TEXT
                );
                INSERT INTO wiki_entries(id, title, path, tags, created_at, updated_at)
                VALUES ('legacy-1', 'Legacy entry', 'wiki/legacy-1.md', '["old"]',
                        '2026-12-20T09:00:00Z', '2026-12-20T09:00:00Z');
                INSERT INTO wiki_inbox(id, title, path, source, confidence, created_at, updated_at)
                VALUES ('legacy-inbox', 'Legacy proposal', 'wiki/inbox/legacy-inbox.md',
                        'chat', 0.5, '2026-12-20T09:00:00Z', '2026-12-20T09:00:00Z');
                PRAGMA user_version = 3;
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        using var cache = new EvaCache(_dbPath);
        await cache.InitializeAsync();
        await using var conn = cache.CreateConnection();

        // wiki_entries gained the v4 document columns …
        foreach (var column in new[] { "body", "context", "source", "source_context" })
            Assert.True(await ColumnExistsAsync(conn, "wiki_entries", column), $"column {column} missing");

        // … and the embedding placeholders survived untouched (Unit 2 fills them).
        Assert.True(await ColumnExistsAsync(conn, "wiki_entries", "embedding"));
        Assert.True(await ColumnExistsAsync(conn, "wiki_entries", "embedding_model"));
        Assert.True(await ColumnExistsAsync(conn, "wiki_entries", "embedding_dimensions"));

        // … plus the v5 idempotence column (Phase 6 Unit 2).
        Assert.True(await ColumnExistsAsync(conn, "wiki_entries", "embedding_hash"));

        // wiki_entries_fts landed WITH its triggers (the pre-pass ordering guarantees
        // the content columns exist before CREATE TRIGGER validates them).
        Assert.True(await TableExistsAsync(conn, "wiki_entries_fts"));
        Assert.True(await TriggerExistsAsync(conn, "wiki_entries_ai"));
        Assert.True(await TriggerExistsAsync(conn, "wiki_entries_ad"));
        Assert.True(await TriggerExistsAsync(conn, "wiki_entries_au"));

        // The pre-existing rows survived (the cache is rebuildable, but a migration
        // must not destroy what a later rebuild would not restore verbatim).
        Assert.Equal(1L, await ScalarAsync(conn, "SELECT COUNT(*) FROM wiki_entries WHERE id = 'legacy-1';"));
        Assert.Equal(1L, await ScalarAsync(conn, "SELECT COUNT(*) FROM wiki_inbox WHERE id = 'legacy-inbox';"));
        Assert.Equal(0L, await ScalarAsync(conn, "SELECT context FROM wiki_entries WHERE id = 'legacy-1';"));
        Assert.Null(await SingleTextAsync(conn, "SELECT body FROM wiki_entries WHERE id = 'legacy-1';"));

        // Version bumped to the current schema version.
        await using var version = conn.CreateCommand();
        version.CommandText = "PRAGMA user_version;";
        Assert.Equal(EvaCache.SchemaVersion, (long)(await version.ExecuteScalarAsync() ?? 0L));
        // 8 = Phase 10D-2a: requests.source_ref column (the sourceRef list filter).
        // 9 = Wave 2b: the templates table is dropped (template system removed, §5.3).
        // 10 = Wave 3a: worklog_entries kind/jira_ticket/capture_path + FTS reshape (§6.1).
        // 11 = Wave 5a: the requests mirror gains the todo projection + request_actions
        //     gains conversation_id (all ADDITIVE columns, §16).
        // 12 = Wave 12: request_actions gains the persisted ReviewApp review fields
        //     selected/removed (ADDITIVE columns, the action-NN.md frontmatter mirrors).
        // (7 was the Phase 10B request pipeline; the v8 ALTER adds the column + index.)
        Assert.Equal(12, EvaCache.SchemaVersion);

        // The migrated table works end-to-end: a fresh write is FTS-searchable immediately.
        var repo = new WikiRepository(cache);
        await repo.UpsertAsync(new WikiEntryRow(
            "new-1", "Migrated db entry", "wiki/migrated-1.md", "[\"fresh\"]",
            "2026-12-22T09:00:00Z", "2026-12-22T09:00:00Z",
            "body about karate chops", false, "manual", null));
        Assert.Single(await repo.SearchAsync("karate"));

        // Re-initialization is a no-op (idempotent migration).
        await cache.InitializeAsync();
        Assert.Equal(1L, await ScalarAsync(conn, "SELECT COUNT(*) FROM wiki_entries_fts WHERE wiki_entries_fts MATCH 'karate';"));
    }

    private static async Task<string?> SingleTextAsync(SqliteConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var result = await cmd.ExecuteScalarAsync();
        return result is string s ? s : null;
    }

    // -- v4 → v5 migration on a pre-existing database ----------------------------------------------

    [Fact]
    public async Task Initialize_LegacyV4Db_GainsEmbeddingHash_PreservesRows()
    {
        // An EXISTING v4 cache (Phase 6 Unit 1 shape): wiki_entries WITH the document
        // columns but WITHOUT embedding_hash, user_version = 4. One embedded row
        // pre-exists — the migration must keep it (its hash stays NULL → the rebuild
        // pass treats the row as needing a vector).
        await using (var legacy = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await legacy.OpenAsync();
            await using var cmd = legacy.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE wiki_entries (
                  id TEXT PRIMARY KEY, title TEXT, path TEXT NOT NULL,
                  tags TEXT, created_at TEXT, updated_at TEXT,
                  body TEXT,
                  context INTEGER NOT NULL DEFAULT 0,
                  source TEXT,
                  source_context TEXT,
                  embedding BLOB,
                  embedding_model TEXT NOT NULL DEFAULT 'none',
                  embedding_dimensions INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE wiki_inbox (
                  id TEXT PRIMARY KEY, title TEXT, path TEXT NOT NULL,
                  source TEXT, source_context TEXT, confidence REAL,
                  created_at TEXT, updated_at TEXT
                );
                INSERT INTO wiki_entries(id, title, path, tags, created_at, updated_at, body,
                    embedding, embedding_model, embedding_dimensions)
                VALUES ('v4-1', 'Legacy embedded', 'wiki/v4-1.md', '["old"]',
                        '2026-12-21T09:00:00Z', '2026-12-21T09:00:00Z', 'old body',
                        X'0001020304050607', 'mock-embedding-2048', 2048);
                PRAGMA user_version = 4;
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        using var cache = new EvaCache(_dbPath);
        await cache.InitializeAsync();
        await using var conn = cache.CreateConnection();

        Assert.True(await ColumnExistsAsync(conn, "wiki_entries", "embedding_hash"));
        await using (var version = conn.CreateCommand())
        {
            version.CommandText = "PRAGMA user_version;";
            Assert.Equal((long)EvaCache.SchemaVersion, (long)(await version.ExecuteScalarAsync() ?? 0L));
        }

        // The pre-existing row survived with its vector intact …
        await using (var check = conn.CreateCommand())
        {
            check.CommandText = """
                SELECT embedding_model, embedding_dimensions, embedding_hash
                FROM wiki_entries WHERE id = 'v4-1';
                """;
            await using var reader = await check.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("mock-embedding-2048", reader.GetString(0));
            Assert.Equal(2048L, reader.GetInt64(1));
            Assert.True(reader.IsDBNull(2)); // … hash NULL (legacy — rebuild pass re-embeds)
        }

        // … and the row is FTS-searchable.
        await using (var fts = conn.CreateCommand())
        {
            fts.CommandText = "SELECT COUNT(*) FROM wiki_entries_fts WHERE wiki_entries_fts MATCH 'legacy';";
            Assert.Equal(1L, (long)(await fts.ExecuteScalarAsync() ?? 0L));
        }

        // Idempotent re-run.
        await cache.InitializeAsync();
        Assert.True(await ColumnExistsAsync(conn, "wiki_entries", "embedding_hash"));
    }

    // -- v8 → v9 migration on a pre-existing database (Wave 2b templates drop) -------------------

    [Fact]
    public async Task Initialize_LegacyV8Db_DropsTemplatesTable()
    {
        // An EXISTING v8 cache DB that still carries the templates table (created by
        // the retired TemplateStore schema) — the v9 migration drops it. Own db path
        // (the class-level one belongs to the tests above).
        var dbPath = Path.Combine(Path.GetTempPath(), $"eva-wiki-v9-test-{Guid.NewGuid():N}.db");
        try
        {
            await using (var legacy = new SqliteConnection($"Data Source={dbPath}"))
            {
                await legacy.OpenAsync();
                await using var cmd = legacy.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE templates (
                      id TEXT PRIMARY KEY, name TEXT NOT NULL, body TEXT NOT NULL,
                      context_requirements TEXT, target TEXT,
                      sort_order INTEGER, enabled INTEGER DEFAULT 1
                    );
                    INSERT INTO templates(id, name, body) VALUES ('t-legacy', 'Old', 'body');
                    PRAGMA user_version = 8;
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            using var cache = new EvaCache(dbPath);
            await cache.InitializeAsync();
            await using var conn = cache.CreateConnection();

            // The table (and its row) are gone …
            Assert.False(await TableExistsAsync(conn, "templates"));

            // … and the version bumped to the current schema (12, Wave 12). Idempotent re-run.
            await using var version = conn.CreateCommand();
            version.CommandText = "PRAGMA user_version;";
            Assert.Equal(12L, (long)(await version.ExecuteScalarAsync() ?? 0L));

            await cache.InitializeAsync();
            Assert.False(await TableExistsAsync(conn, "templates"));
        }
        finally
        {
            EvaCache.GcTryDelete(dbPath);
        }
    }

    // -- FTS trigger discipline (insert / update / delete) -------------------------------------------

    [Fact]
    public async Task Fts_TriggersKeepWikiSearchInSync()
    {
        using var cache = new EvaCache(_dbPath);
        await cache.InitializeAsync();
        var repo = new WikiRepository(cache);

        // INSERT → indexed (title + tags + body).
        await repo.UpsertAsync(new WikiEntryRow(
            "fts-1", "Pineapple inventory", "wiki/fts-1.md", "[\"kitchen\"]",
            "2026-12-22T09:00:00Z", "2026-12-22T09:00:00Z",
            "The pineapple fridge holds three piñatas.", false, "manual", null));
        Assert.Single(await repo.SearchAsync("pineapple"));
        Assert.Single(await repo.SearchAsync("kitchen"));   // tags leg
        Assert.Single(await repo.SearchAsync("piñatas"));   // body leg

        // UPDATE → the delete+reinsert trigger keeps it in sync (old terms gone —
        // title AND body — new term in).
        await repo.UpsertAsync(new WikiEntryRow(
            "fts-1", "Papaya inventory", "wiki/fts-1.md", "[\"kitchen\"]",
            "2026-12-22T09:00:00Z", "2026-12-22T10:00:00Z",
            "The fridge now holds only papaya.", false, "manual", null));
        Assert.Empty(await repo.SearchAsync("pineapple"));
        Assert.Single(await repo.SearchAsync("papaya"));

        // DELETE → the index leg drops too.
        await repo.DeleteAsync("fts-1");
        Assert.Empty(await repo.SearchAsync("papaya"));
        Assert.Empty(await repo.SearchAsync("kitchen"));
    }

    // -- rebuild convergence (vault files re-import COMPLETELY) ----------------------------------------

    [Fact]
    public async Task RebuildFromVault_ImportsWikiCompletely_ContextFlag_Provenance_EmbeddingsDefault()
    {
        using var root = new WikiTestRig();

        // An accepted entry with a body + the context toggle ON …
        var entry = await root.SeedEntryAsync(
            "Rebuild convergence entry", "Bodies survive rebuilds verbatim.",
            ["convergence"], context: true);

        // … plus a PENDING inbox proposal with provenance + confidence.
        var inboxId = await root.SeedInboxFileAsync(
            "Rebuild pending proposal", "inbox bodies are rebuilt too",
            source: "screenshot", tags: ["pending"],
            id: "rebuild-inbox", sourceContext: "conversation conv-rebuild", confidence: 0.75);

        // Wipe the wiki cache rows outright (the cruelest cache loss) — the vault files
        // are the source of truth and the rebuild must restore EVERYTHING.
        await using (var conn = root.Cache.CreateConnection())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM wiki_entries; DELETE FROM wiki_inbox;";
            await cmd.ExecuteNonQueryAsync();
        }
        Assert.Null(await root.Repository.GetAsync(entry.Id));
        Assert.Null(await root.Repository.GetInboxAsync(inboxId));

        var builder = new VaultCacheBuilder(root.Cache, root.Vault);
        var result = await builder.RebuildFromVaultAsync();

        Assert.Equal(1, result.WikiEntries);
        Assert.Equal(1, result.WikiInbox);

        // Accepted entry: body, tags, context flag and source all restored …
        var row = await root.Repository.GetAsync(entry.Id);
        Assert.NotNull(row);
        Assert.Equal("Rebuild convergence entry", row!.Title);
        Assert.Equal("Bodies survive rebuilds verbatim.", row.Body);
        Assert.True(row.Context); // the frontmatter `context:` flag round-trips
        Assert.Equal("manual", row.Source);
        Assert.Equal(entry.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture), row.CreatedAt);

        // … and the FTS leg works on the rebuilt body (search never reads the vault).
        Assert.Single(await root.Repository.SearchAsync("verbatim"));
        Assert.Single(await root.Repository.GetContextEntriesAsync());

        // Embedding columns stay at their Unit-2 defaults — the rebuild never invents them.
        await using (var conn = root.Cache.CreateConnection())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT embedding, embedding_model, embedding_dimensions, embedding_hash
                FROM wiki_entries WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", entry.Id);
            await using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.True(reader.IsDBNull(0)); // embedding stays NULL until the embed lifecycle fills it
            Assert.Equal("none", reader.GetString(1));
            Assert.Equal(0L, reader.GetInt64(2));
            Assert.True(reader.IsDBNull(3)); // hash stays NULL too
        }

        // Inbox proposal: provenance + confidence restored …
        var inbox = await root.Repository.GetInboxAsync(inboxId);
        Assert.NotNull(inbox);
        Assert.Equal("Rebuild pending proposal", inbox!.Title);
        Assert.Equal("screenshot", inbox.Source);
        Assert.Equal("conversation conv-rebuild", inbox.SourceContext);
        Assert.Equal(0.75, inbox.Confidence);

        // … and STILL not searchable (no inbox FTS leg exists — pending stays excluded).
        var search = await root.Service.SearchAsync("inbox", 50);
        Assert.Empty(search.Hits);
    }
}
