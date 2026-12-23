using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Eva.Backend.Services.M365;

/// <summary>A failed Graph call: status and error code only, never the response text.</summary>
public sealed class M365GraphException(string message, TimeSpan? retryAfter = null) : Exception(message)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>
/// The few Graph calls Eva makes. Paths are relative to graph.microsoft.com and redirects
/// are not followed, so the token goes nowhere else. Nothing is logged here.
/// </summary>
public sealed class GraphClient : IDisposable
{
    private readonly IM365Auth _auth;
    private readonly HttpClient _http;

    private readonly TimeSpan _bodyTimeout;

    /// <summary>Sign-in/consent failures of any feature, per scope set, until that set works again.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, M365AuthException> _authErrors = new();

    public M365AuthException? LastAuthError =>
        _authErrors.Values.FirstOrDefault(e => e.ConsentRequired) ?? _authErrors.Values.FirstOrDefault();

    public void ClearAuthErrors() => _authErrors.Clear();

    public GraphClient(IM365Auth auth, HttpMessageHandler? handler = null, TimeSpan? bodyTimeout = null)
    {
        _bodyTimeout = bodyTimeout ?? TimeSpan.FromSeconds(60);
        _auth = auth;
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri("https://graph.microsoft.com/"),
            Timeout = TimeSpan.FromSeconds(60),
        };
    }

    public async Task<JsonNode> GetAsync(string path, IReadOnlyList<string> scopes, CancellationToken ct) =>
        await ReadAsync(await SendAsync(HttpMethod.Get, path, null, scopes, ct).ConfigureAwait(false), ct)
            .ConfigureAwait(false);

    public async Task<JsonNode> PostAsync(string path, object body, IReadOnlyList<string> scopes, CancellationToken ct) =>
        await ReadAsync(await SendAsync(HttpMethod.Post, path, body, scopes, ct).ConfigureAwait(false), ct)
            .ConfigureAwait(false);

    /// <summary>The caller disposes the response; only headers have been read.</summary>
    public async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, object? body, IReadOnlyList<string> scopes, CancellationToken ct)
    {
        var key = string.Join(' ', scopes);
        string token;
        try
        {
            token = await _auth.GetTokenAsync(scopes, ct).ConfigureAwait(false);
        }
        catch (M365AuthException ex)
        {
            _authErrors[key] = ex;
            throw;
        }
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
            request.Content = JsonContent.Create(body);

        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            _authErrors.TryRemove(key, out _);
            return response;
        }

        using (response)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw _authErrors[key] = new M365AuthException(
                    "Microsoft Graph refused the request: sign-in, admin consent or licence is missing.",
                    consentRequired: response.StatusCode == HttpStatusCode.Forbidden);
            var wait = response.Headers.RetryAfter is { } retry
                ? retry.Delta ?? retry.Date - DateTimeOffset.UtcNow
                : null;
            throw new M365GraphException($"Microsoft Graph returned {(int)response.StatusCode}.", wait);
        }
    }

    private async Task<JsonNode> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        using (response)
        {
            // HttpClient.Timeout ends with the headers; the body needs its own deadline.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(_bodyTimeout);
            try
            {
                return JsonNode.Parse(await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false))
                    ?? throw new M365GraphException("Microsoft Graph returned an empty answer.");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new M365GraphException("Microsoft Graph sent its answer too slowly.");
            }
            catch (JsonException)
            {
                throw new M365GraphException("Microsoft Graph returned an unreadable answer.");
            }
        }
    }

    public void Dispose() => _http.Dispose();
}
