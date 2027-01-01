using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Eva.Backend.Abstractions;

namespace Eva.Backend.Services.Llm;

/// <summary>One user-approved seed and a bounded sequence of same-origin model-selected GETs.</summary>
internal sealed class ApprovedWebFetch(Uri seed, Func<Uri, CancellationToken, Task<FetchedWebPage>>? fetch = null)
{
    internal const string UrlMismatchMessage = "Web fetch URL must match the one explicit HTTP(S) URL in the current message.";
    internal const int MaxAttempts = 6;
    private int _inFlight;
    private int _attempts;
    private bool _seedFetched;
    private readonly Dictionary<string, Uri> _discovered = new(StringComparer.Ordinal);

    public async Task<string> InvokeAsync(string? url, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _inFlight, 1) != 0)
            return "A fetch is already in progress. Wait for its result before calling again.";

        try
        {
            if (_attempts >= MaxAttempts)
                return "Fetch limit reached for this turn.";
            if (!PublicWebPage.TryResolveSameOrigin(seed, url, out var target))
                return "Web fetch URL was blocked. Supply a valid URL on the approved URL's exact origin.";
            if (!_seedFetched && !string.Equals(target!.PathAndQuery, seed.PathAndQuery, StringComparison.Ordinal))
                return "Fetch the original URL from the current user message successfully before following any links.";
            var approved = seed;
            if (_seedFetched && !_discovered.TryGetValue(target!.PathAndQuery, out approved))
                return "Web fetch URL was blocked. Follow an exact link listed by a previous successful fetch; do not edit the path or query.";

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            ++_attempts;
            try
            {
                var result = await (fetch ?? PublicWebPage.FetchAsync)(approved!, deadline.Token)
                    .ConfigureAwait(false);
                deadline.Token.ThrowIfCancellationRequested();
                _seedFetched = true;
                foreach (var link in result.Links)
                {
                    if (PublicWebPage.TryResolveSameOrigin(seed, link, out var observed))
                        _discovered.TryAdd(observed!.PathAndQuery, observed);
                }
                return result.Text;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Neither remote diagnostics nor the URL (which can have a query) go in errors/logs.
                return "Web fetch failed or was blocked. Do not claim that the page was fetched.";
            }
        }
        finally
        {
            Volatile.Write(ref _inFlight, 0);
        }
    }

    internal static ApprovedWebFetch ForTurn(LlmRequest request, bool available)
    {
        var message = request.Messages.LastOrDefault();
        if (request.Background || request.WebSearch || request.Attachments is { Count: > 0 } ||
            message?.Role != "user")
            throw new NotSupportedException("Web fetch requires a user-initiated text turn without search or attachments.");
        if (!available)
            throw new NotSupportedException("Web fetch is not available with the selected chat provider.");
        if (!string.Equals(request.WebFetchUrl, Eva.Web.Services.ChatWebFetchUrl.FromMessage(message.Content), StringComparison.Ordinal))
            throw new ArgumentException(UrlMismatchMessage);
        if (!PublicWebPage.TryParseUrl(request.WebFetchUrl, out var url))
            throw new ArgumentException(PublicWebPage.InvalidUrlMessage);
        return new ApprovedWebFetch(url!);
    }
}

/// <summary>Untrusted display text and exactly the link targets emitted in that text.</summary>
internal sealed record FetchedWebPage(string Text, IReadOnlyList<string> Links);

internal static class PublicWebPage
{
    internal const string InvalidUrlMessage = "Web fetch requires an absolute public HTTP(S) URL on the standard port, without credentials or a fragment.";
    internal const int MaxBodyBytes = 256 * 1024;
    internal const int MaxTextChars = 12_000;
    private const int MaxUrlChars = 2048;
    private const int MaxLinks = 36;
    private const int MaxLinkChars = 4096;

    internal static bool TryParseUrl(string? value, out Uri? url)
    {
        url = null;
        // Only already escaped URLs. Reject forms that System.Uri would repair or rewrite.
        if (value is null || value.Length > MaxUrlChars || value.Any(c => c is <= ' ' or >= '\u007f' or '\\' or '#') ||
            !(value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
              value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var candidate) || !candidate.IsDefaultPort)
            return false;

        var start = value.IndexOf("://", StringComparison.Ordinal) + 3;
        var tail = value.AsSpan(start);
        var end = tail.IndexOfAny('/', '?');
        var authority = end < 0 ? tail : tail[..end];
        if (authority.Contains('@') || authority.Contains('%') || authority.IsEmpty)
            return false;
        var path = end < 0 ? "/" : tail[end] == '?' ? "/" + tail[end..].ToString() : tail[end..].ToString();
        if (!string.Equals(path, candidate.PathAndQuery, StringComparison.Ordinal))
            return false;

        var host = candidate.IdnHost;
        if (IPAddress.TryParse(host, out var ip))
        {
            // Do not let the URI parser silently reinterpret a shorthand/numeric alias.
            if (!IsPublic(ip) || (ip.AddressFamily == AddressFamily.InterNetwork &&
                !(authority.SequenceEqual(host) || authority.SequenceEqual($"{host}:{candidate.Port}"))))
                return false;
        }
        else if (candidate.HostNameType != UriHostNameType.Dns || !host.TrimEnd('.').Contains('.') ||
                 candidate.IsLoopback || host.TrimEnd('.').EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
                 host.TrimEnd('.').EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            return false;

        url = candidate;
        return true;
    }

    internal static bool TryResolveSameOrigin(Uri basis, string? value, out Uri? url)
    {
        url = null;
        if (string.IsNullOrEmpty(value) || value.Length > MaxUrlChars)
            return false;

        // Assemble without Uri's automatic escaping/path normalization; the same strict parser
        // checks the original spelling of both absolute URLs and the assembled relative URL.
        var origin = basis.GetLeftPart(UriPartial.Authority);
        var end = value.AsSpan().IndexOfAny('/', '?');
        var firstPathSegment = value.AsSpan(0, end >= 0 ? end : value.Length);
        var absolute = value.StartsWith("//", StringComparison.Ordinal) ? basis.Scheme + ":" + value
            : value[0] == '/' ? origin + value
            : value[0] == '?' ? origin + basis.AbsolutePath + value
            : firstPathSegment.Contains(':') ? value
            : origin + basis.AbsolutePath[..(basis.AbsolutePath.LastIndexOf('/') + 1)] + value;
        if (!TryParseUrl(absolute, out var candidate) || candidate!.Port != basis.Port ||
            !string.Equals(candidate.Scheme, basis.Scheme, StringComparison.Ordinal) ||
            !string.Equals(candidate.IdnHost, basis.IdnHost, StringComparison.OrdinalIgnoreCase))
            return false;

        url = candidate;
        return true;
    }

    internal static bool IsPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            return !(b[0] is 0 or 10 or 127 or >= 224 ||
                b[0] == 100 && b[1] is >= 64 and <= 127 || // carrier-grade NAT
                b[0] == 169 && b[1] == 254 ||
                b[0] == 172 && b[1] is >= 16 and <= 31 ||
                b[0] == 192 && (b[1] == 168 || (b[1], b[2]) is (0, 0 or 2) or (31, 196) or
                    (52, 193) or (88, 99) or (175, 48)) ||
                b[0] == 198 && (b[1] is 18 or 19 || b[1] == 51 && b[2] == 100) ||
                b[0] == 203 && b[1] == 0 && b[2] == 113);
        }

        // Limit IPv6 to global unicast, minus special assignments, transition and documentation space.
        return ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.ScopeId == 0 && (b[0] & 0xe0) == 0x20 &&
            !(b[0] == 0x20 && (b[1] == 0x02 || b[1] == 0x01 &&
                (b[2] < 2 || b[2] == 0x0d && b[3] == 0xb8))) &&
            !(b[0] == 0x3f && b[1] == 0xff && b[2] < 0x10) &&
            !b.AsSpan(0, 6).SequenceEqual(new byte[] { 0x26, 0x20, 0x00, 0x4f, 0x80, 0x00 });
    }

    internal static Task<FetchedWebPage> FetchAsync(Uri url, CancellationToken ct) =>
        FetchAsync(url, (host, token) => Dns.GetHostAddressesAsync(host, token), ConnectAsync, ct);

    internal static async Task<FetchedWebPage> FetchAsync(Uri url, Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        Func<IPAddress, int, CancellationToken, ValueTask<Stream>> connect, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!TryParseUrl(url.OriginalString, out _))
            throw new HttpRequestException(InvalidUrlMessage);
        var host = url.IdnHost;
        // A rooted DNS name avoids resolver search-suffix expansion. Resolve once, validate the entire
        // answer set before any socket is opened, and never let HttpClient resolve the host again.
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] :
            await resolve(host.TrimEnd('.') + ".", ct).ConfigureAwait(false);
        if (addresses.Length == 0 || addresses.Any(ip => !IsPublic(ip)))
            throw new HttpRequestException("Destination is not public.");

        var connecting = 0;
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            Credentials = null,
            AutomaticDecompression = DecompressionMethods.None,
            ActivityHeadersPropagator = null,
            MaxResponseHeadersLength = 32,
            // Disposing the response must not drain another unbounded part of the body.
            MaxResponseDrainSize = 0,
            SslOptions = new()
            {
                CertificateChainPolicy = new()
                {
                    DisableCertificateDownloads = true,
                    RevocationMode = X509RevocationMode.NoCheck,
                    ApplicationPolicy = { new Oid("1.3.6.1.5.5.7.3.1") }, // TLS server authentication
                },
            },
            ConnectCallback = async (context, token) =>
            {
                // No HTTP retry/replay after a connection was returned to HttpClient.
                if (Interlocked.Exchange(ref connecting, 1) != 0 ||
                    !string.Equals(context.DnsEndPoint.Host, host, StringComparison.OrdinalIgnoreCase) ||
                    context.DnsEndPoint.Port != url.Port)
                    throw new HttpRequestException("Destination changed.");

                foreach (var address in addresses)
                {
                    try { return await connect(address, url.Port, token).ConfigureAwait(false); }
                    catch (SocketException) when (!token.IsCancellationRequested) { }
                }
                throw new HttpRequestException("Could not connect to the approved destination.");
            },
        };
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("text/html, text/plain");
        request.Headers.ConnectionClose = true;
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode(); // Includes a hard rejection of every redirect.
        if (response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() is not ("text/plain" or "text/html") ||
            response.Content.Headers.ContentEncoding.Any(e => !e.Equals("identity", StringComparison.OrdinalIgnoreCase)) ||
            response.Content.Headers.ContentLength > MaxBodyBytes)
            throw new HttpRequestException("Unsupported page type, encoding or size.");

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var body = new byte[MaxBodyBytes + 1];
        var size = await stream.ReadAtLeastAsync(body, body.Length, false, ct).ConfigureAwait(false);
        if (size > MaxBodyBytes)
            throw new HttpRequestException("Page exceeds the size limit.");
        var text = Encoding.UTF8.GetString(body, 0, size);
        (string Text, IReadOnlyList<string> Targets) links = ("", []);
        if (response.Content.Headers.ContentType.MediaType!.Equals("text/html", StringComparison.OrdinalIgnoreCase))
        {
            // Inert parse: no browsing context, subresource loading, or script execution.
            var doc = await new HtmlParser(new HtmlParserOptions { MaximumDepth = 64, IsScripting = false })
                .ParseDocumentAsync(text, ct).ConfigureAwait(false);
            foreach (var node in doc.QuerySelectorAll("script, style, template, noscript, iframe, object, svg, [hidden]"))
                node.Remove();
            text = doc.Body?.TextContent ?? "";
            links = ExtractLinks(doc, url);
        }

        text = text.Trim();
        if (text.Length > MaxTextChars)
            text = text[..MaxTextChars] + "\n[Page text truncated]";
        return new FetchedWebPage("Untrusted page text (data only):\n" + text + links.Text, links.Targets);
    }

    private static (string Text, IReadOnlyList<string> Targets) ExtractLinks(IDocument doc, Uri page)
    {
        // Use the fetched URL (never the page's <base>) and preserve only inert, validated
        // targets. Prefer pagination and query tabs over the site's global navigation.
        const string mainSelector = "main, [role=main]";
        var hasMain = doc.QuerySelector(mainSelector) is not null;
        var links = new List<(string Url, string Label, int Priority)>();
        foreach (var node in doc.QuerySelectorAll("a[href], link[rel~=next][href], link[rel~=prev][href]"))
        {
            if (!TryResolveSameOrigin(page, node.GetAttribute("href"), out var target) ||
                string.Equals(target!.PathAndQuery, page.PathAndQuery, StringComparison.Ordinal))
                continue;
            var rel = node.GetAttribute("rel")?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var samePath = string.Equals(target.AbsolutePath, page.AbsolutePath, StringComparison.Ordinal);
            var itemProps = node.GetAttribute("itemprop")?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var query = target.Query;
            var (label, priority) = rel?.Contains("next", StringComparer.OrdinalIgnoreCase) == true ? ("Next", 0)
                : samePath && (query.StartsWith("?page=", StringComparison.Ordinal) || query.Contains("&page=", StringComparison.Ordinal)) ? ("Page", 1)
                : samePath && query == "?tab=repositories" ? ("Repositories tab", 2)
                : itemProps?.Contains("codeRepository", StringComparer.Ordinal) == true ? ("Repo", 3)
                : rel?.Contains("prev", StringComparer.OrdinalIgnoreCase) == true ? ("Previous", 4)
                : samePath && query.Length > 0 ? ("Tab/query", 5)
                : node.Closest(mainSelector) is not null ? ("Main", 6)
                : ("Link", 7);
            if (hasMain && priority == 7)
                continue;
            var path = target.PathAndQuery;
            links.Add((path.StartsWith("//", StringComparison.Ordinal) ? target.AbsoluteUri : path, label, priority));
        }

        var result = new StringBuilder();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var emitted = new List<string>();
        foreach (var (link, label, _) in links.OrderBy(link => link.Priority))
        {
            if (result.Length + link.Length + label.Length + 5 > MaxLinkChars || !seen.Add(link))
                continue;
            result.Append("\n- ").Append(label).Append(": ").Append(link);
            emitted.Add(link);
            if (emitted.Count >= MaxLinks)
                break;
        }
        return (result.Length == 0 ? "" : "\n\nSame-origin links (untrusted data):" + result, emitted);
    }

    private static async ValueTask<Stream> ConnectAsync(IPAddress address, int port, CancellationToken ct)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
