namespace Eva.Backend.Api;

/// <summary>
/// Cross-origin guard (§9): the backend serves the Blazor UI and the REST/SSE API on
/// localhost only. The Origin header must match the incoming request's own
/// scheme://host[:port] exactly (default ports normalized away) — a same-name-but-different-
/// port origin (e.g. http://localhost:3000 against our :5080) is a foreign origin and
/// gets 403. Header-less clients (curl, native/Avalonia clients, navigations) pass.
/// </summary>
public sealed class LocalOriginMiddleware
{
    private readonly RequestDelegate _next;

    public LocalOriginMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Headers.TryGetValue("Origin", out var originValues))
        {
            var origin = originValues.ToString();
            if (!IsAllowedOrigin(origin, context.Request))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsync("cross-origin requests are not allowed");
                return;
            }
        }

        await _next(context);
    }

    /// <summary>
    /// Allowed iff the Origin equals the request's own origin (scheme://host[:port],
    /// default ports normalized away). Host comparison is case-insensitive.
    /// </summary>
    public static bool IsAllowedOrigin(string origin, HttpRequest request)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri))
            return false;
        if (!IsHttpScheme(originUri.Scheme))
            return false;

        var requestScheme = request.Scheme;
        var requestHost = request.Host.Host;
        var requestPort = request.Host.Port ?? DefaultPort(requestScheme);

        return string.Equals(
            Normalize(originUri.Scheme, originUri.Host, originUri.Port),
            Normalize(requestScheme, requestHost, requestPort),
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHttpScheme(string scheme) =>
        scheme is "http" or "https";

    private static int DefaultPort(string scheme) => scheme == "https" ? 443 : 80;

    private static string Normalize(string scheme, string host, int? port)
    {
        var effectivePort = port ?? DefaultPort(scheme);
        var portPart = effectivePort == DefaultPort(scheme) ? string.Empty : $":{effectivePort}";
        return $"{scheme.ToLowerInvariant()}://{host.ToLowerInvariant()}{portPart}";
    }
}
