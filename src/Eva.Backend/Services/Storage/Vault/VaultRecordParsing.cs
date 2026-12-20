using System.Text.Json;

namespace Eva.Backend.Services.Storage.Vault;

/// <summary>Minimal YAML-frontmatter reader for vault records (Wiki/Todo Markdown files).</summary>
public static class Frontmatter
{
    /// <summary>Parses `--- key: value ---` blocks. Values may be double-quoted.</summary>
    public static (IReadOnlyDictionary<string, string> Fields, string Body) Parse(string markdown)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var i = 0;
        if (i < lines.Length && lines[i].Trim() == "---")
        {
            i++;
            while (i < lines.Length && lines[i].Trim() != "---")
            {
                var line = lines[i];
                var colon = line.IndexOf(':');
                if (colon > 0)
                {
                    var key = line[..colon].Trim();
                    var value = line[(colon + 1)..].Trim();
                    if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
                        value = value[1..^1];
                    if (key.Length > 0)
                        fields[key] = value;
                }
                i++;
            }
            if (i < lines.Length)
                i++; // skip closing ---
        }
        var body = string.Join("\n", lines[i..]).Trim();
        return (fields, body);
    }

    public static string? Get(IReadOnlyDictionary<string, string> fields, params string[] keys)
    {
        foreach (var key in keys)
            if (fields.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
                return value;
        return null;
    }
}

/// <summary>Result of a full cache rebuild from the vault.</summary>
public sealed record RebuildResult(
    int WorklogEntries,
    int Todos,
    int Conversations,
    int Messages,
    int WikiEntries,
    int WikiInbox,
    int Settings,
    int RecordsHashed);
