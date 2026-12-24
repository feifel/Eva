using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Eva.Backend.Services.Requests;

/// <summary>One <c>Data/.seen.json</c> entry: externalId → the request it became.</summary>
/// <param name="SeenAt">When the collector filed it — the retention anchor (§6.10:
/// entries beyond the retention window are pruned; the rebuild fallback anchors on
/// <c>metadata.json createdAt</c> instead).</param>
public sealed record SeenEntry(string RequestId, DateTimeOffset SeenAt);

/// <summary>
/// The per-task-type dedup index <c>requests/&lt;Type&gt;/Data/.seen.json</c>
/// (§6.10/SPECS2 §5.1.1: "every request carries a flat namespaced externalId
/// identifying the specific event … the collector keeps Data/.seen.json
/// (externalId → request id), prunes entries beyond a retention window (default
/// 90 days) and rebuilds the index from recent metadata.json files when
/// missing/corrupt").
///
/// Durable shape (flat map, camelCase, indented, UTF-8 no BOM, LF):
/// <code>
/// {
///   "graph:inbox:42": { "requestId": "2026-12-24-00001", "seenAt": "2026-12-24T10:00:00+01:00" }
/// }
/// </code>
/// The value is an OBJECT (not the bare request-id string of the §6.7 sketch) because
/// retention needs the timestamp — the spec's "externalId → request id" is the semantic
/// mapping, the timestamp rides along for the prune.
///
/// Tolerance (the vault is externally editable, §6.7): an unparseable file or a
/// non-object root is CORRUPT (the caller rebuilds from metadata.json); individual
/// broken entries are skipped, never sink the whole index.
/// </summary>
public static class RequestSeenIndex
{
    /// <summary>
    /// Retention window (§6.10 "default 90 days") — FIXED, not config-overridable:
    /// the index is a dedup aid, not user data; the requests themselves live on
    /// permanently and a rebuilt/merged index only re-reports events older than the
    /// window, so a shorter window would risk duplicate requests after a corrupt-
    /// index rebuild. Documented decision (10E-a).
    ///
    /// <para><b>Documented consequence (review 10E-NIT-3):</b> an event that stays
    /// "new" on its source beyond the window — an unread inbox mail older than 90
    /// days, a Teams message that never gets read — can be FILED AGAIN once its
    /// index entry is pruned (and the metadata merge window has passed). That is
    /// intentional: retention bounds the dedup index, it is NOT an audit guarantee
    /// of exactly-once filing forever; a duplicate request after the window is the
    /// accepted cost of the bounded index (the original request stays on
    /// permanently — §6.10).</para>
    /// </summary>
    public const int RetentionDays = 90;

    /// <summary>Vault-relative path of a task type's seen index.</summary>
    public static string FilePath(string taskType) =>
        $"requests/{taskType}/Data/.seen.json";

    private static readonly JsonSerializerOptions WriteOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    /// <summary>Renders the index (deterministic: keys ordered ordinal).</summary>
    public static string Serialize(IReadOnlyDictionary<string, SeenEntry> entries)
    {
        var document = new SortedDictionary<string, SeenEntryDto>(StringComparer.Ordinal);
        foreach (var (key, entry) in entries)
            document[key] = new SeenEntryDto(entry.RequestId, entry.SeenAt);
        return JsonSerializer.Serialize(document, WriteOptions) + "\n";
    }

    /// <summary>
    /// Parses a durable index. Null = CORRUPT (not valid JSON, or a non-object root —
    /// the caller rebuilds); an empty dictionary = a valid empty index. Broken
    /// individual entries are skipped.
    /// </summary>
    public static IReadOnlyDictionary<string, SeenEntry>? Parse(string json)
    {
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(json);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        var entries = new Dictionary<string, SeenEntry>(StringComparer.Ordinal);
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object ||
                !prop.Value.TryGetProperty("requestId", out var requestNode) ||
                requestNode.ValueKind != JsonValueKind.String ||
                !RequestIds.IsValid(requestNode.GetString()!) ||
                !prop.Value.TryGetProperty("seenAt", out var seenNode) ||
                seenNode.ValueKind != JsonValueKind.String ||
                !DateTimeOffset.TryParse(seenNode.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var seenAt))
                continue; // broken entry — skip, never sink the index

            entries[prop.Name] = new SeenEntry(requestNode.GetString()!, seenAt);
        }
        return entries;
    }

    /// <summary>Removes entries older than <paramref name="cutoff"/> (retention prune).</summary>
    public static Dictionary<string, SeenEntry> Prune(
        IReadOnlyDictionary<string, SeenEntry> entries, DateTimeOffset cutoff)
    {
        var pruned = new Dictionary<string, SeenEntry>(StringComparer.Ordinal);
        foreach (var (key, entry) in entries)
            if (entry.SeenAt >= cutoff)
                pruned[key] = entry;
        return pruned;
    }

    private sealed record SeenEntryDto(string RequestId, DateTimeOffset SeenAt);
}
