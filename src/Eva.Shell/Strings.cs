using System.Reflection;
using System.Text.Json;

namespace Eva.Shell;

/// <summary>
/// Minimal i18n (§10): en is the default resource set, de optional. String sets live in
/// Resources/Strings.&lt;lang&gt;.json (embedded). Lookup order: requested language → en → key.
/// The language is chosen once at startup from config ("language", default en) — dynamic
/// language switching is a Phase 11 (polish) concern.
/// </summary>
public static class Strings
{
    private static Dictionary<string, string> _current = [];
    private static Dictionary<string, string> _fallback = [];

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

    private static Dictionary<string, string> LoadSet(string language)
    {
        var assembly = typeof(Strings).Assembly;
        // Neutral (dash-named) resource embedded in the main assembly:
        // Eva.Shell.Resources.Strings-<lang>.json
        var name = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith($"Strings-{language}.json", StringComparison.OrdinalIgnoreCase));
        if (name is null)
            return [];

        using var stream = assembly.GetManifestResourceStream(name);
        if (stream is null)
            return [];

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)
                   ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
