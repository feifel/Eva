namespace Eva.Backend.Api;

/// <summary>
/// Cross-origin guard (§9): the backend serves the Blazor UI and the REST/SSE API on
/// localhost only. The Origin header must match the incoming request's own
/// scheme://host[:port] exactly (default ports normalized away) — a same-name-but-different-
/// port origin (e.g. http://localhost:3000 against our :5080) is a foreign origin and
/// gets 403. Header-less clients (curl, native/Avalonia clients, navigations) pass.
///
/// DNS-rebinding defense (M1): the request's own host must ALSO be a loopback address —
/// Origin-equality alone is not enough, because after a rebind an attacker-controlled
/// hostname resolves to 127.0.0.1 and the attacker's page becomes "same-origin" (and
/// header-less same-origin GETs carry no Origin at all). Non-loopback Host → 403.
/// </summary>
public sealed class LocalOriginMiddleware
{
    private readonly RequestDelegate _next;

    public LocalOriginMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context)
    {
        if (!IsLoopbackHost(context.Request.Host.Host))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsync("requests must target a loopback host");
            return;
        }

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

    /// <summary>True iff the host is a loopback name/IP (case-insensitive, brackets tolerated).</summary>
    private static bool IsLoopbackHost(string? host) =>
        host is not null &&
        (host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
         host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
         host.Equals("::1", StringComparison.OrdinalIgnoreCase) ||
         host.Equals("[::1]", StringComparison.OrdinalIgnoreCase));

    private static int DefaultPort(string scheme) => scheme == "https" ? 443 : 80;

    private static string Normalize(string scheme, string host, int? port)
    {
        var effectivePort = port ?? DefaultPort(scheme);
        var portPart = effectivePort == DefaultPort(scheme) ? string.Empty : $":{effectivePort}";
        return $"{scheme.ToLowerInvariant()}://{host.ToLowerInvariant()}{portPart}";
    }
}
