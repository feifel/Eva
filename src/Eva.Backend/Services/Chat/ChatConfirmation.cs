using System.Text;

namespace Eva.Backend.Services.Chat;

/// <summary>
/// The chat confirmation matcher (§5.5: the user confirms a pending action "by
/// saying/typing 'ok, please do this'"). Matching is case-insensitive, trimmed and
/// PUNCTUATION-TOLERANT: both the message and every configured phrase are normalized
/// to lowercase alphanumeric words (punctuation dropped, whitespace collapsed), then
/// compared exactly. The phrase list is config-bound (<c>todos:confirmationPhrases</c>,
/// EN + DE defaults ship together) so §10 i18n never forks the behavior — adding a
/// language is a config change, never a code change.
/// </summary>
public static class ChatConfirmation
{
    /// <summary>True when <paramref name="text"/> matches one of <paramref name="phrases"/>.</summary>
    public static bool IsConfirmation(string? text, IReadOnlyList<string> phrases)
    {
        if (string.IsNullOrWhiteSpace(text) || phrases.Count == 0)
            return false;

        var normalized = Normalize(text);
        if (normalized.Length == 0)
            return false;

        foreach (var phrase in phrases)
        {
            var normalizedPhrase = Normalize(phrase);
            if (normalizedPhrase.Length > 0 &&
                string.Equals(normalized, normalizedPhrase, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>Lowercase alphanumeric words, single spaces — punctuation is dropped.</summary>
    private static string Normalize(string value)
    {
        var sb = new StringBuilder(value.Length);
        var pendingSpace = false;
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                pendingSpace = false;
            }
            else if (!pendingSpace && sb.Length > 0)
            {
                sb.Append(' ');
                pendingSpace = true;
            }
        }
        return sb.ToString().Trim();
    }
}
