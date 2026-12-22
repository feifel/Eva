using Eva.Backend.Services.Storage.Vault;
using Microsoft.Extensions.Configuration;

namespace Eva.Backend.Services.Wiki;

/// <summary>§5.5 tab 4: where an accepted wiki entry came from.</summary>
public enum WikiSource
{
    Manual,
    Chat,
    Todo,
    Screenshot,
}

/// <summary>
/// Input caps for the wiki domain (§9: local API, input limits). The wiki body is a
/// knowledge document, not a todo note — it gets a larger cap than
/// <see cref="Services.Todos.TodoLimits.MaxBodyLength"/> (64 KB), still bounded so a
/// rewrite of the durable file per edit stays sane.
/// </summary>
public static class WikiLimits
{
    public const int MaxTitleLength = 2 * 1024;
    public const int MaxBodyLength = 64 * 1024;
    public const int MaxTagLength = 64;
    public const int MaxTags = 20;

    /// <summary>Cap for the provenance <c>source_context</c> note on approved entries
    /// (the inbox proposal's origin context, kept for the record — §6.7 "inbox
    /// proposals preserve their source context").</summary>
    public const int MaxSourceContextLength = 4 * 1024;
}

/// <summary>One accepted wiki entry (durable file under <c>wiki/</c>, cache-mirrored).</summary>
/// <param name="Hash">Current durable-file content hash — the optimistic-concurrency
/// token for PATCH (optional client-side <c>expectedHash</c>); null when only the cache
/// row is known and the vault file could not be re-read.</param>
public sealed record WikiEntry(
    string Id,
    string Title,
    string? Body,
    IReadOnlyList<string> Tags,
    WikiSource Source,
    bool Context,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? SourceContext = null,
    string? Hash = null);

/// <summary>One pending inbox proposal (durable file under <c>wiki/inbox/</c>).</summary>
public sealed record WikiInboxProposal(
    string Id,
    string Title,
    string? Body,
    IReadOnlyList<string> Tags,
    string Source,
    string? SourceContext,
    double? Confidence,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? VaultPath = null);

/// <summary>
/// Wire vocabulary for the wiki source field + lenient parsing. Parsers throw
/// <see cref="ArgumentException"/> with a human-readable message on invalid input —
/// endpoints map that to 400 (same discipline as <see cref="Services.Todos.TodoVocabulary"/>).
/// </summary>
public static class WikiVocabulary
{
    public static readonly IReadOnlyList<string> Sources = ["manual", "chat", "todo", "screenshot"];

    public static string ToWire(WikiSource source) => source switch
    {
        WikiSource.Chat => "chat",
        WikiSource.Todo => "todo",
        WikiSource.Screenshot => "screenshot",
        _ => "manual",
    };

    public static WikiSource ParseSource(string? value)
    {
        var normalized = (value ?? string.Empty).Trim().ToLowerInvariant();
        return normalized switch
        {
            "" or "manual" => WikiSource.Manual,
            "chat" => WikiSource.Chat,
            "todo" => WikiSource.Todo,
            "screenshot" => WikiSource.Screenshot,
            _ => throw new ArgumentException(
                $"unknown wiki source '{value}' (expected one of: {string.Join(", ", Sources)})"),
        };
    }

    /// <summary>
    /// Normalizes the <c>tags:</c> frontmatter value into a tag list. Tolerates BOTH
    /// shapes the vault can hold (the Phase-5 inbox handler and the approved-file
    /// writer emit a YAML flow sequence <c>["a", "b"]</c>; users may hand-edit to a
    /// plain comma-separated string): brackets/quotes are stripped, entries split on
    /// commas, trimmed, deduped (case-insensitive), capped at
    /// <see cref="WikiLimits.MaxTags"/> × <see cref="WikiLimits.MaxTagLength"/>.
    /// </summary>
    public static IReadOnlyList<string> ParseTags(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        var cleaned = raw.Trim();
        if (cleaned.StartsWith('[') && cleaned.EndsWith(']'))
            cleaned = cleaned[1..^1];

        var tags = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in SplitRespectingQuotes(cleaned))
        {
            var tag = Frontmatter.Unquote(part.Trim()).Trim();
            if (tag.Length == 0 || tag.Length > WikiLimits.MaxTagLength)
                continue;
            if (seen.Add(tag))
                tags.Add(tag);
            if (tags.Count >= WikiLimits.MaxTags)
                break;
        }
        return tags;
    }

    /// <summary>
    /// Splits on commas OUTSIDE double quotes (backslash escapes honoured inside
    /// quotes — the same scheme <see cref="Frontmatter.Quote"/> emits). The writer
    /// renders each tag quoted, so a tag that itself contains a comma ("a,b") survives
    /// the round trip as ONE tag (review M5 — a naive Split(',') fragmented it into
    /// "a" + "b" and made the rebuild re-embed a different document). Unquoted
    /// hand-edited lists keep the plain comma-split behaviour.
    /// </summary>
    private static IEnumerable<string> SplitRespectingQuotes(string s)
    {
        var current = new System.Text.StringBuilder();
        var inQuotes = false;
        var escaped = false;
        foreach (var ch in s)
        {
            if (escaped)
            {
                current.Append(ch);
                escaped = false;
            }
            else if (ch == '\\' && inQuotes)
            {
                current.Append(ch);
                escaped = true;
            }
            else if (ch == '"')
            {
                inQuotes = !inQuotes;
                current.Append(ch);
            }
            else if (ch == ',' && !inQuotes)
            {
                yield return current.ToString();
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }
        yield return current.ToString();
    }

    /// <summary>Renders tags in the durable frontmatter shape (YAML flow sequence —
    /// matches what the Phase-5 inbox handler writes and what <see cref="ParseTags"/>
    /// reads back).</summary>
    public static string ToFrontmatter(IReadOnlyList<string> tags)
    {
        if (tags.Count == 0)
            return "[]";
        return "[" + string.Join(", ", tags.Select(t => Frontmatter.Quote(t))) + "]";
    }
}

/// <summary>Wiki-domain configuration (§6.9 layering: appsettings defaults &lt; user
/// config.json &lt; env <c>wiki__*</c>).</summary>
public sealed record WikiOptions
{
    /// <summary>Default total budget for the {wiki_context} chat-context string (§5.5).</summary>
    public const int DefaultMaxContextChars = 4000;

    /// <summary>Upper bound of chat-context budget (protects the LLM prompt).</summary>
    public const int HardMaxContextChars = 64 * 1024;

    /// <summary>Total character cap of the assembled {wiki_context} string. Entries are
    /// walked newest-first (updated_at desc) until the budget is exhausted; each entry's
    /// body is truncated to the remaining budget (a "…" marker marks the cut).</summary>
    public int MaxContextChars { get; init; } = DefaultMaxContextChars;

    public static WikiOptions Bind(IConfiguration configuration)
    {
        var options = new WikiOptions();
        var section = configuration.GetSection("wiki");

        if (int.TryParse(section["maxContextChars"], out var chars) &&
            chars is > 0 and <= HardMaxContextChars)
        {
            options = options with { MaxContextChars = chars };
        }

        return options;
    }
}

/// <summary>
/// Raised when an optimistic-concurrency token mismatched (the client's expectedHash
/// vs the current durable-file hash) — endpoints map it to 409, the same shape the
/// vault conflict path uses.
/// </summary>
public sealed class WikiConflictException(string message) : Exception(message);
