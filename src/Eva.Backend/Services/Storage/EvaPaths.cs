using System.Collections;

namespace Eva.Backend.Services.Storage;

/// <summary>
/// Cross-platform Eva path resolution (§6.9) — never hardcodes %APPDATA%/%LOCALAPPDATA%.
/// Environment overrides (EVA_CONFIG_DIR, EVA_DATA_DIR, EVA_VAULT_DIR, EVA_PORT) keep
/// tests and the qa harness hermetic. `vaultPath` in the user config.json overrides
/// EVA_VAULT_DIR's default; the value may use a `~` prefix.
/// </summary>
public sealed record EvaPaths
{
    public const int DefaultPort = 5080;

    public required string ConfigDir { get; init; }
    public required string DataDir { get; init; }
    public required string VaultDir { get; init; }
    public required int Port { get; init; }

    /// <summary>User config file (Linux: ~/.config/Eva/config.json).</summary>
    public string UserConfigPath => Path.Combine(ConfigDir, "config.json");

    /// <summary>Serilog rolling-file directory (LocalApplicationData/Eva/logs).</summary>
    public string LogDir => Path.Combine(DataDir, "logs");

    /// <summary>SQLite cache/index — rebuildable from the vault, never committed (§6.7).</summary>
    public string CacheDbPath => Path.Combine(DataDir, "eva-cache.db");

    /// <summary>Windows: <c>%APPDATA%\Eva</c> (roaming); Linux: <c>~/.config/Eva</c>.</summary>
    public static string DefaultConfigDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Eva");

    /// <summary>Windows: <c>%LOCALAPPDATA%\Eva</c> (logs, cache DB, models); Linux:
    /// <c>~/.local/share/Eva</c>.</summary>
    public static string DefaultDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Eva");

    /// <summary>Model download cache (§6.6).</summary>
    public string ModelsDir => Path.Combine(DataDir, "models");

    public static EvaPaths Resolve(IDictionary<string, string?>? overrides = null)
    {
        overrides ??= Environment.GetEnvironmentVariables()
            .Cast<DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => e.Value as string);

        string? env(string key) => overrides.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

        var configDir = env("EVA_CONFIG_DIR") ?? DefaultConfigDir;
        var dataDir = env("EVA_DATA_DIR") ?? DefaultDataDir;
        var vaultDir = env("EVA_VAULT_DIR")
                       ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Eva-Data");

        var port = int.TryParse(env("EVA_PORT"), out var p) && p is > 0 and <= 65535 ? p : DefaultPort;

        Directory.CreateDirectory(configDir);
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(Path.Combine(dataDir, "logs"));

        return new EvaPaths
        {
            ConfigDir = configDir,
            DataDir = dataDir,
            VaultDir = vaultDir,
            Port = port,
        };
    }

    /// <summary>Expands a leading `~` to the user profile; other values pass through.</summary>
    public static string ExpandUserPath(string path)
    {
        if (path.StartsWith("~", StringComparison.Ordinal))
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                // Both separators: "~/x" must not leave a rooted "/x" behind on Windows,
                // which Path.Combine would resolve to the drive root.
                path.TrimStart('~').TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return path;
    }
}
