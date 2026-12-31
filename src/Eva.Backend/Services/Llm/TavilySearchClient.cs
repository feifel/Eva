using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Eva.Backend.Services.Llm;

/// <summary>Only search queries travel here; no URL fetching, raw page content, or redirects.</summary>
internal sealed class TavilySearchClient : IDisposable
{
    internal const string KeyEnvironmentVariable = "TAVILY_API_KEY";
    private const int MaxResults = 3;
    private const int MaxResponseBytes = 128 * 1024;
    private static readonly Uri Endpoint = new("https://api.tavily.com/search");

    private readonly string _key;
    private readonly HttpClient _http;

    internal TavilySearchClient(string key, HttpMessageHandler? handler = null)
    {
        _key = key;
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
    }

    internal sealed record Hit(string Title, string Url, string Snippet);

    internal static bool TryValidateQuery(string? query, out string cleaned)
    {
        cleaned = query?.Trim() ?? "";
        return cleaned.Length is > 0 and <= 400 && !cleaned.Any(char.IsControl);
    }

    internal async Task<IReadOnlyList<Hit>> SearchAsync(string? query, CancellationToken ct)
    {
        if (!TryValidateQuery(query, out var cleaned))
            throw new ArgumentException("Expected a single search query of 1–400 characters.", nameof(query));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
        request.Content = JsonContent.Create(new
        {
            query = cleaned,
            search_depth = "basic",
            max_results = MaxResults,
            include_answer = false,
            include_raw_content = false,
            include_images = false,
            include_favicon = false,
        });

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxResponseBytes)
            throw new InvalidDataException("Search response exceeded the size limit.");
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        var buffer = new byte[MaxResponseBytes + 1];
        var bytes = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, timeout.Token)
            .ConfigureAwait(false);
        if (bytes > MaxResponseBytes)
            throw new InvalidDataException("Search response exceeded the size limit.");

        using var json = JsonDocument.Parse(buffer.AsMemory(0, bytes));
        if (!json.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Invalid search response.");

        var hits = new List<Hit>(MaxResults);
        foreach (var hit in results.EnumerateArray())
        {
            if (hit.ValueKind != JsonValueKind.Object || ReadString(hit, "url") is not { Length: > 0 and <= 1000 } url ||
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") ||
                uri.UserInfo.Length != 0)
                continue;
            hits.Add(new Hit(Cap(ReadString(hit, "title"), 160), uri.AbsoluteUri, Cap(ReadString(hit, "content"), 600)));
            if (hits.Count == MaxResults)
                break;
        }
        return hits;
    }

    private static string ReadString(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static string Cap(string text, int length) => text.Length <= length ? text : text[..length];

    public void Dispose() => _http.Dispose();
}
