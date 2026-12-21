using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;

namespace Eva.Tests;

/// <summary>TemplateStore: durable vault persistence (MAJOR 2) — layout
/// `templates/&lt;id&gt;.json`, save = commit, delete removes both sides.</summary>
public sealed class TemplateStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eva-template-store-{Guid.NewGuid():N}");
    private readonly EvaCache _cache;
    private readonly VaultStore _vault;

    public TemplateStoreTests()
    {
        Directory.CreateDirectory(_root);
        _cache = new EvaCache(Path.Combine(_root, "cache.db"));
        _cache.InitializeAsync().GetAwaiter().GetResult();
        _vault = new VaultStore(Path.Combine(_root, "vault"), hashes: new SqliteRecordHashStore(_cache));
        _vault.EnsureRepositoryAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        EvaCache.GcTryDelete(Path.Combine(_root, "cache.db"));
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private TemplateStore Store() => new(new TemplateRepository(_cache), _vault);

    [Fact]
    public async Task Create_WritesCacheAndDurableVaultFile()
    {
        var store = Store();
        var template = new Template("t-42", "Answer", "Do {text}", "text", "chat", 1, true);

        await store.CreateAsync(template);

        // Cache side
        var fromCache = await store.GetAsync("t-42");
        Assert.NotNull(fromCache);
        Assert.Equal("Answer", fromCache!.Name);

        // Vault side: file exists, is committed, round-trips
        var vaultFile = Path.Combine(_vault.RootPath, "templates", "t-42.json");
        Assert.True(File.Exists(vaultFile));
        var content = await _vault.ReadRecordAsync("templates/t-42.json");
        Assert.Contains("\"name\": \"Answer\"", content);
        Assert.NotEmpty(await _vault.Git.LogOnelineAsync());
    }

    [Fact]
    public async Task Update_ReplacesVaultFile()
    {
        var store = Store();
        await store.CreateAsync(new Template("t-1", "Old", "old body", null, "chat", 1, true));
        await store.UpdateAsync(new Template("t-1", "New", "new body", null, "chat", 1, true));

        var content = await _vault.ReadRecordAsync("templates/t-1.json");
        Assert.Contains("\"name\": \"New\"", content);
        Assert.DoesNotContain("Old", content);
    }

    [Fact]
    public async Task Delete_RemovesCacheRowAndVaultFile()
    {
        var store = Store();
        await store.CreateAsync(new Template("t-9", "Temp", "body", null, "chat", 1, true));

        await store.DeleteAsync("t-9");

        Assert.Null(await store.GetAsync("t-9"));
        Assert.False(File.Exists(Path.Combine(_vault.RootPath, "templates", "t-9.json")));
    }

    [Fact]
    public async Task SeedDefaults_WritesEightDefaultsToVaultAndCache_Once()
    {
        var store = Store();

        var seeded = await store.SeedDefaultsAsync();
        Assert.Equal(8, seeded);
        var all = await store.GetAllAsync();
        Assert.Equal(8, all.Count);
        // §5.3 defaults: names and sort order 1..8 (coverage kept from the
        // repository-level seeding tests removed with SeedDefaultsIfEmptyAsync).
        Assert.Equal(TemplateDefaults.All.Select(t => t.Name), all.Select(t => t.Name));
        Assert.Equal(Enumerable.Range(1, 8), all.Select(t => t.SortOrder));
        Assert.True(store.HasVaultTemplates());
        foreach (var t in TemplateDefaults.All)
            Assert.True(File.Exists(Path.Combine(_vault.RootPath, "templates", $"{t.Id}.json")));

        // Idempotent: second call seeds nothing.
        Assert.Equal(0, await store.SeedDefaultsAsync());
    }

    [Fact]
    public async Task ImportFromVault_RestoresTemplatesIntoEmptyCache()
    {
        var store = Store();
        await store.CreateAsync(new Template("t-user", "User template", "mine {text}", null, "todo", 3, true));

        // Simulate a wiped cache.
        await using (var conn = _cache.CreateConnection())
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM templates;";
            await cmd.ExecuteNonQueryAsync();
        }
        Assert.Empty(await store.GetAllAsync());

        var imported = await store.ImportFromVaultAsync();
        Assert.Equal(1, imported);
        var restored = await store.GetAsync("t-user");
        Assert.NotNull(restored);
        Assert.Equal("User template", restored!.Name);
    }
}
