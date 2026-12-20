using Eva.Backend.Services.Storage;

namespace Eva.Tests;

/// <summary>Config resolution helpers (MINOR 9/10): user config.json reader and
/// `~`-expansion for the vaultPath override.</summary>
public sealed class ConfigResolutionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eva-config-test-{Guid.NewGuid():N}");

    public ConfigResolutionTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public void TryReadUserConfig_ReadsKeys_AndIsTolerant()
    {
        var path = Path.Combine(_root, "config.json");
        File.WriteAllText(path, """{"port":"5099","vaultPath":"~/Eva-Data","language":"de"}""");

        var config = SettingsService.TryReadUserConfig(path);
        Assert.Equal("5099", config["port"]);
        Assert.Equal("~/Eva-Data", config["vaultPath"]);
        Assert.Equal("de", config["language"]);

        // Missing file → empty, invalid JSON → empty (never throws).
        Assert.Empty(SettingsService.TryReadUserConfig(Path.Combine(_root, "missing.json")));
        File.WriteAllText(path, "{ not json");
        Assert.Empty(SettingsService.TryReadUserConfig(path));
    }

    [Fact]
    public void ExpandUserPath_HandlesTildeAndAbsolute()
    {
        var expanded = EvaPaths.ExpandUserPath("~/Eva-Data");
        Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), expanded);
        Assert.EndsWith(Path.Combine("Eva-Data"), expanded);

        Assert.Equal("/opt/eva-vault", EvaPaths.ExpandUserPath("/opt/eva-vault"));
    }

    [Fact]
    public void AppsettingsCarriesNoPortOrVaultPath()
    {
        // MINOR 9/10: port comes from EVA_PORT/config.json only; vaultPath is wired
        // through config.json — appsettings.json must not carry dead keys.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Eva.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        var appsettingsPath = Path.Combine(dir!.FullName, "src", "Eva.Backend", "appsettings.json");
        Assert.True(File.Exists(appsettingsPath), $"expected appsettings.json at {appsettingsPath}");

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(appsettingsPath));
        Assert.False(doc.RootElement.TryGetProperty("port", out _), "appsettings must not define port");
        Assert.False(doc.RootElement.TryGetProperty("Eva", out _), "dead Eva section must be gone");
    }
}
