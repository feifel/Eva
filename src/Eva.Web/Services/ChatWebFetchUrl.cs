using System.Text.RegularExpressions;

namespace Eva.Web.Services;

/// <summary>Finds the one distinct URL the user supplied in the current message.</summary>
public static partial class ChatWebFetchUrl
{
    public static string? FromMessage(string text)
    {
        string? result = null;
        foreach (var match in UrlPattern().EnumerateMatches(text))
        {
            var candidate = text.AsSpan(match.Index, match.Length);
            if (candidate.Length > 2048 ||
                candidate["http://".Length..].Contains("http://", StringComparison.OrdinalIgnoreCase) ||
                candidate["http://".Length..].Contains("https://", StringComparison.OrdinalIgnoreCase))
                return null;
            // Only strip a closing parenthesis when an inline link opened with `](`.
            if (match.Index >= 2 && text.AsSpan(match.Index - 2, 2).SequenceEqual("](") &&
                candidate.EndsWith(")", StringComparison.Ordinal) && candidate.Count(')') == candidate.Count('(') + 1)
                candidate = candidate[..^1];
            var url = candidate.ToString();
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || !uri.IsDefaultPort)
                return null;
            if (result is not null && !string.Equals(result, url, StringComparison.Ordinal))
                return null;
            result = url;
        }
        return result;
    }

    [GeneratedRegex("(?<![\\w+.-])https?://[^\\s<>\"`]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlPattern();
}
