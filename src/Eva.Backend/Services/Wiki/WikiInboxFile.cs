using System.Globalization;
using System.Text;
using Eva.Backend.Services.Storage.Vault;

namespace Eva.Backend.Services.Wiki;

/// <summary>
/// Shared durable shape of a PENDING wiki inbox proposal (§6.7: "AI-generated
/// proposals are durable Markdown files under <c>wiki/inbox/</c> with frontmatter for
/// status, source, source context, confidence and timestamps"). Two producers write
/// this shape:
/// <list type="bullet">
///   <item>the Phase-5 <c>wiki.create_entry</c> action handler (no source_context/
///     confidence — its output stays byte-identical to the pre-Phase-6 layout),</item>
///   <item>the Phase-6 template-3 wiki-draft flow (writes both provenance fields and
///     the proposal <c>id</c>).</item>
/// </list>
/// One helper keeps the two producers (and the lenient parser used by the review
/// service) from drifting apart.
/// </summary>
public static class WikiInboxFile
{
    /// <summary>The inbox directory — the ONLY location inbox proposals may be written to
    /// (shared constant: <see cref="WikiVaultService.InboxDirectory"/>).</summary>
    public const string InboxDirectory = WikiVaultService.InboxDirectory;

    private const int MaxSlugLength = 48;

    /// <summary>
    /// <c>wiki/inbox/&lt;yyyy-MM-dd&gt;-&lt;slug&gt;-&lt;shortid&gt;.md</c> — the Phase-5
    /// human-readable discipline. The suffix walks distinct id slices of the proposal id
    /// until the path is free (GUIDs make collisions near-impossible; the loop is cheap
    /// insurance). <paramref name="vaultRoot"/> anchors the free-path check — the same
    /// discipline as the callers' vault-resolved existence checks.
    /// </summary>
    public static string BuildPath(string id, string title, DateTimeOffset now, string? vaultRoot = null)
    {
        var date = now.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var slug = WikiVaultService.Slugify(title);

        var candidates = new[]
        {
            id.Length >= 8 ? id[..8] : id,
            id.Length >= 16 ? id[8..16] : id,
            id,
        };

        foreach (var suffix in candidates)
        {
            var candidate = $"{InboxDirectory}/{date}-{slug}-{suffix}.md";
            var fullPath = vaultRoot is null ? candidate : Path.Combine(vaultRoot, candidate);
            if (!File.Exists(fullPath))
                return candidate;
        }

        throw new InvalidOperationException(
            $"no free wiki inbox path for proposal '{id}' — all id-suffix candidates are taken");
    }

    /// <summary>
    /// Renders the proposal file. Emission order is fixed so rewrites produce minimal
    /// diffs; <paramref name="sourceContext"/>/<paramref name="confidence"/> are
    /// optional provenance (the Phase-5 handler emits neither — byte-identical output
    /// to the pre-Phase-6 layout); <paramref name="id"/> is written when given (the
    /// template-3 flow; the Phase-5 handler lets the cache fall back to the filename
    /// stem, exactly as before).
    /// </summary>
    public static string Serialize(
        string? id,
        string title,
        IReadOnlyList<string> tags,
        string source,
        string body,
        DateTimeOffset created,
        DateTimeOffset? updated = null,
        string? sourceContext = null,
        double? confidence = null)
    {
        var sb = new StringBuilder();
        sb.Append("---\n");
        if (!string.IsNullOrWhiteSpace(id))
            sb.Append("id: ").Append(id).Append('\n');
        sb.Append("title: ").Append(Frontmatter.Quote(title)).Append('\n');
        sb.Append("tags: ").Append(WikiVocabulary.ToFrontmatter(tags)).Append('\n');
        sb.Append("created: ").Append(created.ToString("O", CultureInfo.InvariantCulture)).Append('\n');
        if (updated is not null)
            sb.Append("updated: ").Append(updated.Value.ToString("O", CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("source: ").Append(Frontmatter.Quote(source)).Append('\n');
        if (!string.IsNullOrWhiteSpace(sourceContext))
            sb.Append("source_context: ").Append(Frontmatter.Quote(sourceContext)).Append('\n');
        if (confidence.HasValue)
            sb.Append("confidence: ").Append(confidence.Value.ToString("0.###", CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("status: pending\n");
        sb.Append("---\n");
        if (!string.IsNullOrWhiteSpace(body))
            sb.Append('\n').Append(body.Trim()).Append('\n');
        return sb.ToString();
    }

    /// <summary>
    /// Lenient parse of a proposal file (the vault may be edited externally): missing
    /// values fall back to safe defaults; <paramref name="fallbackId"/> (the filename
    /// stem) covers a missing frontmatter id — the Phase-5 handler's layout.
    /// </summary>
    public static WikiInboxProposal Parse(string content, string fallbackId)
    {
        var (fields, body) = Frontmatter.Parse(content);

        var id = Frontmatter.Get(fields, "id") ?? fallbackId;
        var title = Frontmatter.Get(fields, "title") ?? fallbackId;

        var createdAt = ParseTimestamp(Frontmatter.Get(fields, "created_at", "created"))
                        ?? DateTimeOffset.MinValue;
        var updatedAt = ParseTimestamp(Frontmatter.Get(fields, "updated_at", "updated")) ?? createdAt;

        double? confidence = null;
        if (Frontmatter.Get(fields, "confidence") is { } rawConf &&
            double.TryParse(rawConf, CultureInfo.InvariantCulture, out var parsedConf) &&
            parsedConf is >= 0.0 and <= 1.0)
        {
            confidence = parsedConf;
        }

        return new WikiInboxProposal(
            id,
            title,
            string.IsNullOrWhiteSpace(body) ? null : body,
            WikiVocabulary.ParseTags(Frontmatter.Get(fields, "tags")),
            Frontmatter.Get(fields, "source") ?? "chat",
            Frontmatter.Get(fields, "source_context"),
            confidence,
            createdAt,
            updatedAt);
    }

    private static DateTimeOffset? ParseTimestamp(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : null;
}
