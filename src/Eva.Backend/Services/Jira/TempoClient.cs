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
/// <see cref="DefaultBaseUrl"/> — the Tempo Cloud API root). Changing the base URL
/// does not change the API dialect. No secrets ride the options (§9) — the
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
/// submission ... per ticket"). Tempo Cloud uses a dedicated Bearer token from
/// <see cref="SecretNames.TempoApiToken"/>. Jira credentials never go to Tempo.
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
        _http = JiraEndpoint.CreateClient(options.BaseUrl, handler);
    }

    public string BaseUrl => _options.BaseUrl;

    /// <summary>
    /// Creates ONE worklog (v4 input: <c>issueId</c>, <c>timeSpentSeconds</c>,
    /// <c>startDate</c>, <c>authorAccountId</c>, optional <c>startTime</c>/<c>description</c>).
    /// Returns the created worklog JSON.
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
            $"4/worklogs?from={Uri.EscapeDataString(startDate)}&to={Uri.EscapeDataString(endDate)}");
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
    /// Bearer <c>Eva/tempo/apiToken</c>. Missing credentials throw
    /// <see cref="JiraCollectorUnavailableException"/> (the honest "not configured"
    /// state — §9: no plaintext fallback, ever). Values are NEVER logged.
    /// </summary>
    private AuthenticationHeaderValue ResolveAuthHeader()
    {
        if (_http.BaseAddress is null)
            throw new JiraCollectorUnavailableException("Tempo is not configured — " + JiraEndpoint.BaseUrlError);

        var token = _secrets.TryRead(SecretNames.TempoApiToken);
        if (string.IsNullOrWhiteSpace(token))
            throw new JiraCollectorUnavailableException(
                "Tempo Cloud is not configured — store a dedicated token under 'Eva/tempo/apiToken'");
        return new AuthenticationHeaderValue("Bearer", token);
    }

    public void Dispose() => _http.Dispose();
}
