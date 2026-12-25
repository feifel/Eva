using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Requests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Jira;

/// <summary>
/// The JIRA authentication mode (Wave-7a lead decision, §16 line 1020 — "Cloud-vs-DC
/// auth mode open until Windows"): <see cref="Cloud"/> sends HTTP Basic
/// (<c>base64(email:pat)</c>, the Atlassian Cloud PAT flow); <see cref="Server"/> sends
/// <c>Bearer &lt;pat&gt;</c> (Jira Data Center personal access tokens). Config-bound via
/// <c>jira:authMode</c> (default <c>cloud</c>) — or per task type via the collector
/// config's <c>settings.authMode</c> (multi-site setups). The Windows verification step
/// settles which mode the real tenant uses (§16).
/// </summary>
public enum JiraAuthMode
{
    Cloud,
    Server,
}

/// <summary>
/// The app-level JIRA options (<c>jira:*</c> config section): the base URL (default
/// <see cref="DefaultBaseUrl"/> — the §16 deployment, overridable), the auth mode and
/// the default project for <c>jira.create_issue</c> payloads without a project override
/// (§6.8 "project/title/body configurable" — the default project is config-bound).
/// SECRETS NEVER RIDE THESE OPTIONS (§6.10/§9): the PAT + e-mail are resolved per call
/// from <see cref="ISecretStore"/> by <see cref="SecretNames"/>.
/// </summary>
public sealed record JiraOptions
{
    /// <summary>The §16 deployment's JIRA instance (config-overridable).</summary>
    public const string DefaultBaseUrl = "https://jira.bottomline.tech";

    /// <summary>The default project for issue creation (§16: "JIRA project MP").</summary>
    public const string DefaultProjectName = "MP";

    public string BaseUrl { get; init; } = DefaultBaseUrl;
    public JiraAuthMode AuthMode { get; init; } = JiraAuthMode.Cloud;
    public string? DefaultProject { get; init; } = DefaultProjectName;

    public static JiraOptions Bind(Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        string? Value(string key) =>
            configuration["jira:" + key] is { } v && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

        var mode = (Value("authMode") ?? string.Empty).Trim().ToLowerInvariant();
        return new JiraOptions
        {
            BaseUrl = Value("baseUrl") ?? DefaultBaseUrl,
            AuthMode = mode == "server" ? JiraAuthMode.Server : JiraAuthMode.Cloud,
            DefaultProject = Value("defaultProject") ?? DefaultProjectName,
        };
    }
}

/// <summary>
/// A JIRA REST call failed for a REASON OTHER THAN credentials (5xx, malformed answer,
/// rate limit). The collector service logs it at the regular per-poll cadence and
/// retries on the next cycle; the action handlers turn it into a failed outcome.
/// The message carries the status only — response bodies are never logged/shown
/// verbatim (the GraphClient discipline; a JIRA error body can echo user content).
/// </summary>
public sealed class JiraApiException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// The JIRA/GitLab collector cannot collect right now — credentials missing from the
/// secret store, or the service refused them (401/403). A STATE, not a broken adapter:
/// the collector service throttles its logging (via the shared
/// <see cref="CollectorUnavailableException"/> catch); the action handlers turn it into
/// an honest failed outcome naming what is missing (§6.8 discipline — never a fake
/// success). Wave-7a lock: "not configured / auth failed → collector-service throttle,
/// never crash/spam".
/// </summary>
public sealed class JiraCollectorUnavailableException(string message, Exception? inner = null)
    : CollectorUnavailableException(message, inner);

/// <summary>
/// The JIRA REST v3 client (§6.4 "JIRA: REST v3, PAT token"; Wave-7a lead decision):
/// one small surface over the endpoints Eva needs — saved-view search (the
/// <c>jira</c> collector), issue create (<c>jira.create_issue</c>) and the two lookups
/// the Tempo submission needs (issue key → numeric id, and the authenticated account
/// id). Auth per <see cref="JiraOptions.AuthMode"/>: Cloud = HTTP Basic
/// <c>base64(email:pat)</c>, Server = <c>Bearer &lt;pat&gt;</c> — both resolved per
/// call from the secret store (§9: secrets never in config, never logged, never in
/// argv). Redirects are NOT followed (the credential header stays on the configured
/// host) and nothing beyond status codes is logged.
///
/// <para><b>Search endpoint:</b> GET <c>/rest/api/3/search</c> is tried first (the
/// endpoint Jira Data Center has and Cloud still serves — deprecated but functional);
/// a 404/405/410 answer falls back to the current Cloud POST <c>/rest/api/3/search/jql</c>
/// shape. The fallback order is documented for the Windows verification step (§16).</para>
/// </summary>
public sealed class JiraClient : IDisposable
{
    /// <summary>The fields the collector requests per issue (the request body's source).</summary>
    public static readonly IReadOnlyList<string> CollectorFields =
        ["summary", "status", "assignee", "issuetype", "project", "updated", "created", "description"];

    private readonly JiraOptions _options;
    private readonly ISecretStore _secrets;
    private readonly HttpClient _http;
    private readonly ILogger _logger;

    public JiraClient(
        JiraOptions options,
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

    /// <summary>The configured base URL (per-task-type collector overrides build their own client).</summary>
    public string BaseUrl => _options.BaseUrl;

    /// <summary>
    /// True when the secret store carries a JIRA PAT (+ e-mail for Cloud). Cheap
    /// (the store is in-process); the callers use it to fail BEFORE a network round
    /// trip when possible — the authoritative check stays per-call in
    /// <see cref="ResolveAuthHeader"/>.
    /// </summary>
    public bool IsConfigured() =>
        _secrets.TryRead(SecretNames.JiraPat) is { Length: > 0 } pat &&
        (_options.AuthMode == JiraAuthMode.Server ||
         _secrets.TryRead(SecretNames.JiraEmail) is { Length: > 0 });

    /// <summary>
    /// Searches issues by JQL (one page). GET <c>/rest/api/3/search</c> first; a
    /// 404/405/410 falls back to POST <c>/rest/api/3/search/jql</c> (the current Cloud
    /// shape — documented for the Windows verification). Returns the raw JSON answer
    /// (<c>{ "issues": [...], "total": n, ... }</c>); the adapter parses.
    /// </summary>
    public async Task<JsonNode> SearchAsync(
        string jql, int startAt, int maxResults, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(jql))
            throw new ArgumentException("jql is required", nameof(jql));

        var query = $"rest/api/3/search?jql={Uri.EscapeDataString(jql)}" +
                    $"&startAt={startAt.ToString(System.Globalization.CultureInfo.InvariantCulture)}" +
                    $"&maxResults={maxResults.ToString(System.Globalization.CultureInfo.InvariantCulture)}" +
                    "&fields=" + string.Join(',', CollectorFields);

        try
        {
            return await SendAsync(HttpMethod.Get, query, body: null, ct).ConfigureAwait(false);
        }
        catch (JiraApiException ex) when (ex.StatusCode is 404 or 405 or 410)
        {
            // Data Center has no /search/jql; Cloud may retire GET /search — the
            // fallback covers both directions (documented decision, Wave 7a).
            _logger.LogDebug(
                "jira: GET /search answered {Status} — falling back to POST /search/jql", ex.StatusCode);
            var body = new JsonObject
            {
                ["jql"] = jql,
                ["startAt"] = startAt,
                ["maxResults"] = maxResults,
                ["fields"] = new JsonArray(CollectorFields.Select(f => (JsonNode)f).ToArray()),
            };
            return await SendAsync(HttpMethod.Post, "rest/api/3/search/jql", body, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>One issue by key or id (Tempo's issue-id resolution + enrichment).</summary>
    public async Task<JsonNode> GetIssueAsync(string issueKeyOrId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(issueKeyOrId))
            throw new ArgumentException("issue key is required", nameof(issueKeyOrId));
        return await SendAsync(HttpMethod.Get, $"rest/api/3/issue/{Uri.EscapeDataString(issueKeyOrId)}",
            body: null, ct).ConfigureAwait(false);
    }

    /// <summary>Creates an issue (the <c>jira.create_issue</c> handler's single call).</summary>
    public async Task<JsonNode> CreateIssueAsync(JsonObject fields, CancellationToken ct = default)
    {
        // The create endpoint expects the JIRA envelope {"fields": …} (SPECS §6.8 /
        // JIRA Cloud platform API) — not the bare fields object.
        var body = new JsonObject { ["fields"] = fields };
        return await SendAsync(HttpMethod.Post, "rest/api/3/issue", body, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The authenticated user's account id (Tempo v4 worklogs carry <c>authorAccountId</c>)
    /// or null when the answer carries none.
    /// </summary>
    public async Task<string?> GetMyAccountIdAsync(CancellationToken ct = default)
    {
        var node = await SendAsync(HttpMethod.Get, "rest/api/3/myself", body: null, ct)
            .ConfigureAwait(false);
        return node["accountId"] is JsonValue v && v.TryGetValue<string>(out var id) ? id : null;
    }

    // -- plumbing --------------------------------------------------------------------------------------

    private async Task<JsonNode> SendAsync(
        HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = ResolveAuthHeader();
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
            return await ReadJsonAsync(response, ct).ConfigureAwait(false);

        // N1 (Wave-7a review): the response is already owned by `using var` — the
        // inner using block was a redundant double dispose on the error path.
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new JiraCollectorUnavailableException(
                $"JIRA refused the credentials (HTTP {(int)response.StatusCode}) — " +
                "check the PAT in the credential store (Eva/jira/pat" +
                (_options.AuthMode == JiraAuthMode.Cloud ? " + Eva/jira/email)" : ")"));

        throw new JiraApiException((int)response.StatusCode,
            $"JIRA returned HTTP {(int)response.StatusCode}.");
    }

    /// <summary>
    /// Builds the auth header from the secret store — Cloud: Basic <c>email:pat</c>;
    /// Server: Bearer <c>pat</c>. Missing credentials throw
    /// <see cref="JiraCollectorUnavailableException"/> (the honest "not configured"
    /// state — §9: no plaintext fallback, ever). The values are NEVER logged.
    /// </summary>
    private AuthenticationHeaderValue ResolveAuthHeader()
    {
        var pat = _secrets.TryRead(SecretNames.JiraPat);
        if (string.IsNullOrWhiteSpace(pat))
            throw new JiraCollectorUnavailableException(
                "JIRA is not configured — store the personal access token in the " +
                "credential store under 'Eva/jira/pat'");

        if (_options.AuthMode == JiraAuthMode.Server)
            return new AuthenticationHeaderValue("Bearer", pat);

        var email = _secrets.TryRead(SecretNames.JiraEmail);
        if (string.IsNullOrWhiteSpace(email))
            throw new JiraCollectorUnavailableException(
                "JIRA Cloud auth needs the account e-mail — store it in the " +
                "credential store under 'Eva/jira/email'");

        var raw = Convert.ToBase64String(Encoding.UTF8.GetBytes(email + ":" + pat));
        return new AuthenticationHeaderValue("Basic", raw);
    }

    private static async Task<JsonNode> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            return JsonNode.Parse(
                await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false))
                ?? throw new JiraApiException((int)response.StatusCode, "JIRA returned an empty answer.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new JiraApiException(0, "JIRA sent its answer too slowly.");
        }
        catch (JsonException)
        {
            throw new JiraApiException((int)response.StatusCode, "JIRA returned an unreadable answer.");
        }
    }

    private static Uri ToBase(string baseUrl) =>
        Uri.TryCreate(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/", UriKind.Absolute, out var uri)
            ? uri
            : throw new ArgumentException($"'{baseUrl}' is not an absolute URL", nameof(baseUrl));

    public void Dispose() => _http.Dispose();
}
