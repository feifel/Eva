using System.Text.Json;

namespace Eva.Backend.Services.Storage.Vault;

/// <summary>Minimal YAML-frontmatter reader for vault records (Wiki/Todo Markdown files).</summary>
public static class Frontmatter
{
    /// <summary>Parses `--- key: value ---` blocks. Values may be double-quoted;
    /// quoted values are unescaped (<see cref="Unquote"/>).</summary>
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
                    value = Unquote(value);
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

    /// <summary>
    /// Strips surrounding double quotes and resolves the escape pairs <see cref="Quote"/>
    /// writes (<c>\\</c>, <c>\"</c>, <c>\n</c>, <c>\r</c>). Unquoted values pass through
    /// untouched (backward compatible with plain `key: value` records).
    /// </summary>
    public static string Unquote(string value)
    {
        if (value.Length < 2 || value[0] != '"' || value[^1] != '"')
            return value;

        var sb = new System.Text.StringBuilder(value.Length);
        for (var i = 1; i < value.Length - 1; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length - 1)
            {
                switch (value[i + 1])
                {
                    case '\\': sb.Append('\\'); i++; break;
                    case '"': sb.Append('"'); i++; break;
                    case 'n': sb.Append('\n'); i++; break;
                    case 'r': sb.Append('\r'); i++; break;
                    default: sb.Append(value[i]); break; // unknown escape — keep the backslash
                }
            }
            else
            {
                sb.Append(value[i]);
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Serializes a value as a double-quoted frontmatter scalar, escaping the pairs
    /// <see cref="Unquote"/> resolves — so every emitted value stays on ONE physical
    /// line and survives a parse/serialize round-trip exactly (titles, project names
    /// and attachment names are arbitrary user text).
    /// </summary>
    public static string Quote(string value)
    {
        var sb = new System.Text.StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                default: sb.Append(ch); break;
            }
        }
        sb.Append('"');
        return sb.ToString();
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
    int TodoActions,
    int Conversations,
    int Messages,
    int WikiEntries,
    int WikiInbox,
    int Settings,
    int RecordsHashed,
    /// <summary>Transcripts imported from voice/transcripts/*.jsonl (Phase 5 Unit 2).</summary>
    int Transcripts = 0,
    /// <summary>Voice proposals imported from voice/proposals.json (Phase 5 Unit 2).</summary>
    int VoiceProposals = 0,
    /// <summary>Requests imported from requests/&lt;Type&gt;/Data/…/metadata.json (Phase 10B).</summary>
    int Requests = 0,
    /// <summary>Pipeline actions imported from action-NN.md files (Phase 10B).</summary>
    int RequestActions = 0,
    /// <summary>Skills imported from skills/&lt;Name&gt;/Skill.md (Phase 10B).</summary>
    int Skills = 0);
