using System.Reflection;
using System.Text.Json;

namespace Eva.Web.Services;

/// <summary>
/// Minimal i18n (§10) for the maximized view — mirrors Eva.Shell's Strings: en is the
/// default resource set, de optional; string sets live in Resources/Strings.&lt;lang&gt;.json
/// (embedded). Lookup order: requested language → en → key. The language is resolved once
/// from config ("language" env EVA_LANGUAGE / user config.json, default en) — dynamic
/// language switching is a Phase 11 concern.
/// </summary>
public static class Strings
{
    private static Dictionary<string, string> _current = [];
    private static Dictionary<string, string> _fallback = [];

    /// <summary>Loads the string sets for the resolved language (idempotent).</summary>
    public static void Load(string language)
    {
        _fallback = LoadSet("en");
        _current = string.Equals(language, "en", StringComparison.OrdinalIgnoreCase)
            ? _fallback
            : LoadSet(language);
    }

    public static string Get(string key)
    {
        if (_current.TryGetValue(key, out var value))
            return value;
        if (_fallback.TryGetValue(key, out var fallback))
            return fallback;
        return key; // missing key — surface it rather than render blank
    }

    /// <summary>
    /// Resolves the UI language the same way the shell does: EVA_LANGUAGE env wins,
    /// then the user config.json "language" (EVA_CONFIG_DIR override else
    /// ApplicationData/Eva), else "en". Never throws — corrupt config falls back to en.
    /// </summary>
    public static string ResolveLanguage()
    {
        var language = Environment.GetEnvironmentVariable("EVA_LANGUAGE");
        if (!string.IsNullOrWhiteSpace(language))
            return language.Trim();

        try
        {
            var configDir = Environment.GetEnvironmentVariable("EVA_CONFIG_DIR")
                            ?? Path.Combine(
                                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                                "Eva");
            var path = Path.Combine(configDir, "config.json");
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("language", out var langEl) &&
                    langEl.ValueKind == JsonValueKind.String)
                {
                    var configured = langEl.GetString();
                    if (!string.IsNullOrWhiteSpace(configured))
                        return configured.Trim();
                }
            }
        }
        catch (Exception)
        {
            // Corrupt/unreadable config must not brick the UI — default en.
        }

        return "en";
    }

    private static Dictionary<string, string> LoadSet(string language)
    {
        var assembly = typeof(Strings).Assembly;
        var name = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith($"Strings-{language}.json", StringComparison.OrdinalIgnoreCase));
        if (name is null)
            return [];

        using var stream = assembly.GetManifestResourceStream(name);
        if (stream is null)
            return [];

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(stream) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
