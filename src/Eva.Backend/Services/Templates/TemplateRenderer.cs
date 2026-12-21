using System.Text.RegularExpressions;

namespace Eva.Backend.Services.Templates;

/// <summary>
/// Context values for template placeholder rendering (§5.3): the body of a template may
/// contain <c>{text}</c>, <c>{screenshot}</c>, <c>{prompt}</c>, <c>{worklog}</c> and
/// <c>{wiki_context}</c>.
/// </summary>
public sealed record TemplateContext(
    string? Text = null,
    string? Screenshot = null,
    string? Prompt = null,
    string? Worklog = null,
    string? WikiContext = null);

/// <summary>
/// Template placeholder rendering (§5.3) — decision: rendering lives HERE, in
/// Eva.Backend, so every client shares one implementation (§3 "backend renders, shell
/// displays"). Consumers: the chat pipeline applies it automatically when a
/// <c>templateId</c> is sent, and <c>POST /api/templates/{id}/render</c> exposes it for
/// live preview in the widget/Blazor template editor. Clients never re-implement the
/// substitution rules.
///
/// Rules:
/// - Known placeholders are replaced with the context value; an absent (null) value
///   renders as the empty string.
/// - Unknown placeholders (e.g. <c>{xxx}</c>, <c>{error}</c> in the default templates)
///   are left verbatim — they are prompt authoring aids, not context slots.
/// </summary>
public static partial class TemplateRenderer
{
    /// <summary>The §5.3 placeholder names.</summary>
    public static readonly IReadOnlyList<string> KnownPlaceholders =
        ["text", "screenshot", "prompt", "worklog", "wiki_context"];

    [GeneratedRegex(@"\{(text|screenshot|prompt|worklog|wiki_context)\}", RegexOptions.IgnoreCase)]
    private static partial Regex PlaceholderRegex { get; }

    public static string Render(string body, TemplateContext? context)
    {
        ArgumentNullException.ThrowIfNull(body);
        context ??= new TemplateContext();

        return PlaceholderRegex.Replace(body, match =>
        {
            var value = match.Groups[1].Value.ToLowerInvariant() switch
            {
                "text" => context.Text,
                "screenshot" => context.Screenshot,
                "prompt" => context.Prompt,
                "worklog" => context.Worklog,
                "wiki_context" => context.WikiContext,
                _ => null,
            };
            return value ?? string.Empty;
        });
    }
}
