using Eva.Backend.Services.Storage;

namespace Eva.Tests;

/// <summary>Template CRUD + §5.3 default seeding.</summary>
public sealed class TemplateRepositoryTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"eva-templates-test-{Guid.NewGuid():N}.db");
    private readonly EvaCache _cache;

    public TemplateRepositoryTests()
    {
        _cache = new EvaCache(_dbPath);
        _cache.InitializeAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => EvaCache.GcTryDelete(_dbPath);

    private TemplateRepository Repo() => new(_cache);

    [Fact]
    public async Task SeedDefaults_InsertsEightSpecTemplates()
    {
        var repo = Repo();
        var seeded = await repo.SeedDefaultsIfEmptyAsync();

        Assert.Equal(8, seeded);
        var all = await repo.GetAllAsync();
        Assert.Equal(8, all.Count);
        Assert.Equal(TemplateDefaults.All.Select(t => t.Name), all.Select(t => t.Name));
        Assert.Equal(Enumerable.Range(1, 8), all.Select(t => t.SortOrder));
    }

    [Fact]
    public async Task SeedDefaults_IsIdempotent()
    {
        var repo = Repo();
        await repo.SeedDefaultsIfEmptyAsync();
        var second = await repo.SeedDefaultsIfEmptyAsync();
        Assert.Equal(0, second);
        Assert.Equal(8, (await repo.GetAllAsync()).Count);
    }

    [Fact]
    public async Task Create_Read_Update_Delete_RoundTrips()
    {
        var repo = Repo();
        var template = new Template("t-1", "My template", "Do {text}", "text", "chat", 9, true);

        await repo.UpsertAsync(template);
        var loaded = await repo.GetAsync("t-1");
        Assert.NotNull(loaded);
        Assert.Equal("My template", loaded!.Name);

        await repo.UpsertAsync(template with { Name = "Renamed", Enabled = false });
        loaded = await repo.GetAsync("t-1");
        Assert.Equal("Renamed", loaded!.Name);
        Assert.False(loaded.Enabled);
        Assert.Empty(await repo.GetAllAsync(onlyEnabled: true));
        Assert.Single(await repo.GetAllAsync(onlyEnabled: false));

        await repo.DeleteAsync("t-1");
        Assert.Null(await repo.GetAsync("t-1"));
    }
}
