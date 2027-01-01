using System.Diagnostics.CodeAnalysis;
using System.Net;

namespace Eva.Backend.Services.Jira;

/// <summary>Transport policy shared by Jira and Tempo, both of which send credentials.</summary>
internal static class JiraEndpoint
{
    public const string BaseUrlError = "The base URL must be an absolute HTTPS site URL without credentials, " +
                                       "a query or a fragment (HTTP is allowed only on loopback).";

    public static bool TryParse(string baseUrl, [NotNullWhen(true)] out Uri? address)
    {
        address = null;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Host.Length == 0 ||
            uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 ||
            (uri.Scheme != Uri.UriSchemeHttps && (uri.Scheme != Uri.UriSchemeHttp || !IsLoopbackHost(uri))))
        {
            return false;
        }

        // Relative REST paths are resolved under the deployment's context path.
        address = uri.AbsoluteUri.EndsWith('/') ? uri : new Uri(uri.AbsoluteUri + '/', UriKind.Absolute);
        return true;
    }

    public static HttpClient CreateClient(string baseUrl, HttpMessageHandler? handler)
    {
        TryParse(baseUrl, out var address);

        return new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = address?.Scheme != Uri.UriSchemeHttp, // even a proxy must not see plaintext loopback credentials
        })
        {
            BaseAddress = address,
            Timeout = TimeSpan.FromSeconds(60),
        };
    }

    private static bool IsLoopbackHost(Uri uri) =>
        uri.IdnHost.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        (IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var ip) &&
         IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip));
}
