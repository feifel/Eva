using Eva.Backend.Abstractions;
using Eva.Backend.Services.Todos;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Actions;

/// <summary>
/// <c>url.open</c> (§6.8: "open a URL/path (browser/explorer)") — opens the URL from
/// the context (<c>url</c>) or the proposal body via the <see cref="IUrlOpener"/>
/// seam (xdg-open on Linux, argument-array launch — never a shell string).
///
/// SECURITY (§9, binding): ONLY <c>http:</c>/<c>https:</c> schemes are allowed.
/// Everything else — <c>javascript:</c>, <c>file:</c>, <c>data:</c>, unknown schemes,
/// unparseable URLs — is REJECTED with a failed outcome and a warning log, before
/// the opener is ever reached. The opener re-checks as defense in depth.
/// </summary>
public sealed class UrlOpenActionHandler : IActionHandler
{
    public const string HandlerId = ActionHandlerIds.UrlOpen;

    private const int MaxUrlLength = 2 * 1024;

    private readonly IUrlOpener _opener;
    private readonly ILogger<UrlOpenActionHandler> _logger;

    public UrlOpenActionHandler(
        IUrlOpener opener,
        ILogger<UrlOpenActionHandler>? logger = null)
    {
        _opener = opener;
        _logger = logger ?? NullLogger<UrlOpenActionHandler>.Instance;
    }

    public string Id => HandlerId;

    public async Task<ActionOutcome> ExecuteAsync(ActionProposal proposal, CancellationToken ct = default)
    {
        var context = proposal.Context ?? EmptyContext;

        var url = TodoActionContext.TryGet(context, "url", out var contextUrl)
            ? contextUrl
            : proposal.Body?.Trim() ?? string.Empty;

        if (string.IsNullOrEmpty(url))
            return new ActionOutcome(false, Error: "url.open has no URL (context 'url' or the proposal body)");
        if (url.Length > MaxUrlLength)
            return new ActionOutcome(false, Error: $"url.open URL exceeds {MaxUrlLength} characters");

        if (!TryParseSafeHttpUrl(url, out var scheme))
        {
            _logger.LogWarning(
                "url.open REJECTED a non-http(s) URL (scheme: {Scheme}) — §9 security",
                scheme ?? "unparseable");
            return new ActionOutcome(false,
                Error: scheme is null
                    ? "url.open could not parse the URL"
                    : $"url.open only allows http/https URLs (got '{scheme}:')");
        }

        return await _opener.OpenAsync(url, ct);
    }

    /// <summary>
    /// Absolute http/https URLs only. Returns false + the offending scheme (or null
    /// when unparseable) so the caller can log/report precisely. Case-insensitive
    /// scheme comparison; whitespace already trimmed by the caller.
    /// </summary>
    private static bool TryParseSafeHttpUrl(string url, out string? scheme)
    {
        scheme = null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed))
            return false;

        scheme = parsed.Scheme;
        return scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
               scheme.Equals("https", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyContext =
        new Dictionary<string, string>(StringComparer.Ordinal);
}
