using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Microsoft.Data.Sqlite;

namespace Eva.Tests;

/// <summary>Settings persistence over the §6.7 `settings` table.</summary>
public sealed class SettingsRepositoryTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"eva-settings-test-{Guid.NewGuid():N}.db");
    private readonly EvaCache _cache;

    public SettingsRepositoryTests()
    {
        _cache = new EvaCache(_dbPath);
        _cache.InitializeAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => EvaCache.GcTryDelete(_dbPath);

    private SettingsRepository Repo() => new(_cache);

    [Fact]
    public async Task UpsertAndGet_RoundTrips()
    {
        var repo = Repo();
        await repo.UpsertAsync("language", "de");
        Assert.Equal("de", await repo.GetAsync("language"));
        Assert.Null(await repo.GetAsync("missing"));
    }

    [Fact]
    public async Task Upsert_OverwritesExistingKey()
    {
        var repo = Repo();
        await repo.UpsertAsync("theme", "dark");
        await repo.UpsertAsync("theme", "light");
        Assert.Equal("light", await repo.GetAsync("theme"));
    }

    [Fact]
    public async Task UpsertMany_WritesAllKeysInOnePass()
    {
        var repo = Repo();
        await repo.UpsertManyAsync(new Dictionary<string, string>
        {
            ["language"] = "en",
            ["theme"] = "dark",
            ["llmProvider"] = "mock",
        });
        var all = await repo.GetAllAsync();
        Assert.Equal(3, all.Count);
        Assert.Equal("en", all["language"]);
        Assert.Equal("mock", all["llmProvider"]);
    }

    [Fact]
    public async Task Delete_RemovesKey()
    {
        var repo = Repo();
        await repo.UpsertAsync("temp", "1");
        await repo.DeleteAsync("temp");
        Assert.Null(await repo.GetAsync("temp"));
    }
}

/// <summary>SettingsService: table + user config.json mirroring + durable vault write (§6.9/§6.7).</summary>
public sealed class SettingsServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eva-settings-svc-{Guid.NewGuid():N}");
    private readonly EvaCache _cache;
    private readonly string _configPath;
    private readonly VaultStore _vault;

    public SettingsServiceTests()
    {
        Directory.CreateDirectory(_root);
        _configPath = Path.Combine(_root, "config.json");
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

    private SettingsService Service()
    {
        var paths = new EvaPaths
        {
            ConfigDir = _root,
            DataDir = _root,
            VaultDir = Path.Combine(_root, "vault"),
            Port = 5080,
        };
        return new SettingsService(new SettingsRepository(_cache), paths, _vault);
    }

    [Fact]
    public async Task Update_PersistsToTable_AndMirrorsConfigFileKeys()
    {
        var service = Service();
        var merged = await service.UpdateAsync(new Dictionary<string, string>
        {
            ["language"] = "de",          // config-file key → mirrored to config.json
            ["customRuntimeKey"] = "x",   // table-only key
        });

        Assert.Equal("de", merged["language"]);
        Assert.Equal("x", merged["customRuntimeKey"]);
        Assert.True(File.Exists(_configPath));

        var configJson = await File.ReadAllTextAsync(_configPath);
        Assert.Contains("\"language\"", configJson);
        Assert.DoesNotContain("customRuntimeKey", configJson);
    }

    [Fact]
    public async Task Update_WritesDurableSettingsJsonToVault()
    {
        var service = Service();
        await service.UpdateAsync(new Dictionary<string, string> { ["language"] = "de" });

        var vaultContent = await _vault.ReadRecordAsync("settings/settings.json");
        Assert.NotNull(vaultContent);
        using var doc = System.Text.Json.JsonDocument.Parse(vaultContent!);
        Assert.Equal("de", doc.RootElement.GetProperty("language").GetString());

        // The vault file is committed, not just written.
        Assert.NotEmpty(await _vault.Git.LogOnelineAsync());
    }

    [Fact]
    public async Task GetAll_LayersDefaultsUnderConfigFileUnderTable()
    {
        // config.json with language=en
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(_configPath, """{"language":"en","theme":"dark"}""");

        var service = Service();
        var defaults = new Dictionary<string, string>
        {
            ["language"] = "en-default",
            ["onlyDefault"] = "yes",
        };
        var merged = await service.GetAllAsync(defaults);

        Assert.Equal("en", merged["language"]);      // config.json beats defaults
        Assert.Equal("dark", merged["theme"]);       // config.json value kept
        Assert.Equal("yes", merged["onlyDefault"]);  // defaults survive
    }

    [Fact]
    public async Task TableValues_WinOverConfigFile()
    {
        await File.WriteAllTextAsync(_configPath, """{"language":"en"}""");
        var service = Service();
        await new SettingsRepository(_cache).UpsertAsync("language", "fr");

        var merged = await service.GetAllAsync();
        Assert.Equal("fr", merged["language"]);
    }
}
