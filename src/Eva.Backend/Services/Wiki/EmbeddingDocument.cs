using System.Security.Cryptography;
using System.Text;

namespace Eva.Backend.Services.Wiki;

/// <summary>
/// The §6.7 text-preparation rule: "Wiki title, tags and Markdown body are normalized
/// into a deterministic document string" — chunking/truncation are implementation
/// details to verify in Phase 6 (this IS the verified rule).
///
/// Shape (fixed emission order — the same input always yields the same string):
/// <code>
/// &lt;title&gt;
///
/// tags: &lt;comma-joined tags&gt;        ← only when the entry has tags
///
/// &lt;body&gt;
/// </code>
///
/// Normalization: CRLF/CR → LF, trailing whitespace trimmed, runs of blank lines
/// collapsed to one. Truncation: FIRST <c>maxDocumentChars</c> characters (the embedding
/// server runs <c>-c 2048</c>; 4000 chars ≈ ≤ ~1500 tokens for Latin-script text —
/// the documented truncation rule; a truncated tail is NOT marked, the cut is part of
/// the deterministic string).
///
/// The content hash (<see cref="Hash"/>, SHA-256 lower hex of the UTF-8 document) is
/// the idempotence key stored in <c>wiki_entries.embedding_hash</c>: unchanged document
/// + unchanged model identity ⇒ never re-embed.
/// </summary>
public static class EmbeddingDocument
{
    /// <summary>Builds the deterministic document string from an entry's parts.</summary>
    public static string Build(string title, IReadOnlyList<string> tags, string? body, int maxDocumentChars)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(tags);
        if (maxDocumentChars <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxDocumentChars));

        var sb = new StringBuilder();
        sb.Append(Normalize(title.Trim())).Append("\n\n");

        var tagList = tags
            .Select(t => t.Trim())
            .Where(t => t.Length > 0)
            .ToList();
        if (tagList.Count > 0)
            sb.Append("tags: ").Append(string.Join(", ", tagList)).Append("\n\n");

        if (!string.IsNullOrWhiteSpace(body))
            sb.Append(Normalize(body.Trim()));

        var document = sb.ToString().TrimEnd('\n');
        return document.Length <= maxDocumentChars
            ? document
            : document[..maxDocumentChars];
    }

    /// <summary>SHA-256 (lower hex) of the document string — the embedding_hash value.</summary>
    public static string Hash(string document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(document))).ToLowerInvariant();
    }

    /// <summary>Line-ending normalization + blank-line collapsing (the §6.7
    /// "normalized into a deterministic document string" part).</summary>
    private static string Normalize(string text)
    {
        var lf = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var sb = new StringBuilder(lf.Length);
        var pendingBlank = false;
        foreach (var line in lf.Split('\n'))
        {
            var trimmed = line.TrimEnd();
            if (trimmed.Length == 0)
            {
                pendingBlank = sb.Length > 0; // only BETWEEN content — leading blanks drop
                continue;
            }
            if (pendingBlank)
                sb.Append('\n');
            pendingBlank = false;
            sb.Append(trimmed).Append('\n');
        }
        return sb.ToString().TrimEnd('\n');
    }
}
