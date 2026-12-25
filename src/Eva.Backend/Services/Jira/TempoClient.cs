using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eva.Backend.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Jira;

/// <summary>
/// A Tempo REST call failed. The message carries the status only (response bodies
/// are never logged/shown verbatim — the GraphClient/JiraClient discipline).
/// </summary>
public sealed class TempoApiException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// The Tempo options (<c>tempo:*</c> config section): the base URL (default
/// <see cref="DefaultBaseUrl"/> — the Tempo Cloud API root; a Tempo-for-Data-Center
/// deployment points <c>tempo:baseUrl</c> at its own root, config-overridable per the
/// Wave-7a lock "base URL configurable"). No secrets ride the options (§9) — the
/// credentials resolve from <see cref="ISecretStore"/> per call.
/// </summary>
public sealed record TempoOptions
{
    /// <summary>The Tempo Cloud API root (config-overridable).</summary>
    public const string DefaultBaseUrl = "https://api.tempo.io";

    public string BaseUrl { get; init; } = DefaultBaseUrl;

    public static TempoOptions Bind(Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        var value = configuration["tempo:baseUrl"];
        return new TempoOptions
        {
            BaseUrl = !string.IsNullOrWhiteSpace(value) ? value.Trim() : DefaultBaseUrl,
        };
    }
}

/// <summary>
/// The Tempo REST client (Wave-7a lead decision, §16 row 1092 action-01: "Jira Tempo
/// submission ... per ticket"). Auth (in lock order): a separate Tempo token stored
/// under <see cref="SecretNames.TempoApiToken"/> is used as Bearer when present;
/// otherwise the Cloud basic-auth pair (<c>Eva/jira/email</c> + <c>Eva/jira/pat</c>) —
/// the lock's "basic-auth like Cloud (Tempo supports it)". A tenant that needs its own
/// Tempo token stores it under the secret name — a Windows-time config concern
/// (documented in the Wave-7a report).
///
/// <para><b>API version:</b> the worklog endpoints are the CURRENT Tempo REST v4
/// shape (<c>POST /4/worklogs</c> with <c>issueId</c>/<c>timeSpentSeconds</c>/
/// <c>startDate</c>; the lock said "v3" — v3 is retired on api.tempo.io, the deviation
/// is recorded in the report; the base URL is configurable either way). The v4
/// worklog input needs the numeric ISSUE id (not the key) — the submission handler
/// resolves it through <see cref="JiraClient.GetIssueAsync"/> first.</para>
///
/// <para>Redirects are NOT followed (the credential header stays on the configured
/// host) and nothing beyond status codes is logged (§9).</para>
/// </summary>
public sealed class TempoClient : IDisposable
{
    private readonly TempoOptions _options;
    private readonly ISecretStore _secrets;
    private readonly HttpClient _http;
    private readonly ILogger _logger;

    public TempoClient(
        TempoOptions options,
        ISecretStore secrets,
        HttpMessageHandler? handler = null,
        ILogger? logger = null)
    {
        _options = options;
        _secrets = secrets;
        _logger = logger ?? NullLogger.Instance;
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            BaseAddress = ToBase(options.BaseUrl),
            Timeout = TimeSpan.FromSeconds(60),
        };
    }

    public string BaseUrl => _options.BaseUrl;

    /// <summary>
    /// Creates ONE worklog (v4 input: <c>issueId</c>, <c>timeSpentSeconds</c>,
    /// <c>startDate</c>, optional <c>startTime</c>/<c>description</c>/
    /// <c>authorAccountId</c>). Returns the created worklog JSON.
    /// </summary>
    public async Task<JsonNode> CreateWorklogAsync(JsonObject body, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "4/worklogs");
        request.Headers.Authorization = ResolveAuthHeader();
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return await SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Searches worklogs by date window (the BEST-EFFORT idempotency lookup — the
    /// handler checks whether the action id's marker was already submitted before
    /// creating; a failing search degrades to "no prior submission" with a log line,
    /// never blocks the submission). Null/invalid answers degrade the same way.
    /// </summary>
    public async Task<JsonNode?> SearchWorklogsAsync(
        string startDate, string endDate, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"4/worklogs?startDate={Uri.EscapeDataString(startDate)}&endDate={Uri.EscapeDataString(endDate)}");
        request.Headers.Authorization = ResolveAuthHeader();
        try
        {
            return await SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (TempoApiException ex)
        {
            _logger.LogWarning(
                "tempo: the worklog search failed (HTTP {Status}) — the idempotency check is skipped " +
                "for this run (documented best-effort)", ex.StatusCode);
            return null;
        }
    }

    // -- plumbing --------------------------------------------------------------------------------------

    private async Task<JsonNode> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                return JsonNode.Parse(
                    await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false))
                    ?? new JsonObject();
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TempoApiException(0, "Tempo sent its answer too slowly.");
            }
            catch (JsonException)
            {
                throw new TempoApiException((int)response.StatusCode, "Tempo returned an unreadable answer.");
            }
        }

        // N1 (Wave-7a review): the response is already owned by `using var` — the
        // inner using block was a redundant double dispose on the error path
        // (same defect class as JiraClient/GitLabClient; fixed together).
        throw new TempoApiException((int)response.StatusCode,
            $"Tempo returned HTTP {(int)response.StatusCode}.");
    }

    /// <summary>
    /// Bearer <c>Eva/tempo/apiToken</c> when present, else Cloud Basic
    /// <c>base64(email:pat)</c> from the JIRA secrets. Missing credentials throw
    /// <see cref="JiraCollectorUnavailableException"/> (the honest "not configured"
    /// state — §9: no plaintext fallback, ever). Values are NEVER logged.
    /// </summary>
    private AuthenticationHeaderValue ResolveAuthHeader()
    {
        var token = _secrets.TryRead(SecretNames.TempoApiToken);
        if (!string.IsNullOrWhiteSpace(token))
            return new AuthenticationHeaderValue("Bearer", token);

        var pat = _secrets.TryRead(SecretNames.JiraPat);
        if (string.IsNullOrWhiteSpace(pat))
            throw new JiraCollectorUnavailableException(
                "Jira/Tempo submission is not configured — store the personal access token " +
                "in the credential store under 'Eva/jira/pat' (or a separate Tempo token " +
                "under 'Eva/tempo/apiToken')");

        var email = _secrets.TryRead(SecretNames.JiraEmail);
        if (string.IsNullOrWhiteSpace(email))
            throw new JiraCollectorUnavailableException(
                "Jira/Tempo submission needs the account e-mail — store it in the " +
                "credential store under 'Eva/jira/email'");

        var raw = Convert.ToBase64String(Encoding.UTF8.GetBytes(email + ":" + pat));
        return new AuthenticationHeaderValue("Basic", raw);
    }

    private static Uri ToBase(string baseUrl) =>
        Uri.TryCreate(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/", UriKind.Absolute, out var uri)
            ? uri
            : throw new ArgumentException($"'{baseUrl}' is not an absolute URL", nameof(baseUrl));

    public void Dispose() => _http.Dispose();
}
