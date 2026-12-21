using System.Collections;
using System.Text.Json;

namespace Eva.Shell.Services;

/// <summary>
/// Shell-side config resolution (§6.9) — mirrors the backend's <c>EvaPaths</c> convention:
/// <c>EVA_CONFIG_DIR</c> env override (qa harness/tests) else
/// <c>Environment.SpecialFolder.ApplicationData/Eva</c>; port precedence
/// <c>EVA_PORT</c> env → config.json <c>"port"</c> → 5080 (same order as Eva.Backend Program.cs).
/// The shell never writes config — the backend owns it.
/// </summary>
public sealed class ShellConfig
{
    public const int DefaultPort = 5080;

    public required string ConfigDir { get; init; }
    public required int Port { get; init; }
    public string Language { get; init; } = "en";

    public string UserConfigPath => Path.Combine(ConfigDir, "config.json");
    public Uri BaseUrl => new($"http://127.0.0.1:{Port}");
    public string MaximizedViewUrl => $"http://127.0.0.1:{Port}/";

    public static ShellConfig Resolve(IDictionary<string, string?>? overrides = null)
    {
        overrides ??= Environment.GetEnvironmentVariables()
            .Cast<DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => e.Value as string);

        string? env(string key) => overrides.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

        var configDir = env("EVA_CONFIG_DIR")
                        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Eva");
        Directory.CreateDirectory(configDir);

        var port = int.TryParse(env("EVA_PORT"), out var p) && p is > 0 and <= 65535 ? p : DefaultPort;
        var language = env("EVA_LANGUAGE") ?? "en";

        // User config.json — optional; backend may not have created it yet.
        try
        {
            var path = Path.Combine(configDir, "config.json");
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    // The backend mirrors config values as JSON strings when writing
                    // config.json (SettingsService.WriteConfigFile) and its own readers
                    // use int.TryParse — so accept both strings and numbers here,
                    // with the same TryParse semantics (invalid → keep default).
                    if (doc.RootElement.TryGetProperty("port", out var portEl))
                    {
                        var portText = portEl.ValueKind switch
                        {
                            JsonValueKind.Number => portEl.GetRawText(),
                            JsonValueKind.String => portEl.GetString(),
                            _ => null,
                        };
                        if (portText is not null &&
                            int.TryParse(portText, out var cfgPort) && cfgPort is > 0 and <= 65535)
                        {
                            // Env wins over the file (qa harness), file wins over the default.
                            if (env("EVA_PORT") is null)
                                port = cfgPort;
                        }
                    }

                    if (doc.RootElement.TryGetProperty("language", out var langEl) &&
                        langEl.ValueKind == JsonValueKind.String)
                    {
                        var cfgLang = langEl.GetString();
                        if (!string.IsNullOrWhiteSpace(cfgLang))
                            language = cfgLang!;
                    }
                }
            }
        }
        catch (Exception)
        {
            // Corrupt user config must not brick the shell — fall back to defaults.
        }

        if (string.IsNullOrWhiteSpace(language))
            language = "en";

        return new ShellConfig { ConfigDir = configDir, Port = port, Language = language };
    }
}
