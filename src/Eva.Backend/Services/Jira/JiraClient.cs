using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Requests;

namespace Eva.Backend.Services.Jira;

/// <summary>
/// <see cref="Cloud"/> sends HTTP Basic (<c>base64(email:apiToken)</c>);
/// <see cref="Server"/> sends
/// <c>Bearer &lt;pat&gt;</c> (Jira Data Center personal access tokens). Config-bound via
/// <c>jira:authMode</c> (default <c>cloud</c>). The Windows verification step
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
/// The Jira REST client (§6.8):
/// one small surface over the endpoints Eva needs — saved-view search (the
/// <c>jira</c> collector), issue create (<c>jira.create_issue</c>) and the two lookups
/// the Tempo submission needs (issue key → numeric id, and the authenticated account
/// id). Cloud uses REST v3 and HTTP Basic <c>base64(email:apiToken)</c>; Server/Data
/// Center uses REST v2 and <c>Bearer &lt;pat&gt;</c>. Credentials are resolved per
/// call from the secret store (§9: secrets never in config, never logged, never in
/// argv). Redirects are NOT followed (the credential header stays on the configured
/// host) and nothing beyond status codes is logged.
///
/// <para>Data Center search uses an offset; Cloud enhanced search uses a cursor.</para>
/// </summary>
public sealed class JiraClient : IDisposable
{
    /// <summary>The fields the collector requests per issue (the request body's source).</summary>
    public static readonly IReadOnlyList<string> CollectorFields =
        ["summary", "status", "assignee", "issuetype", "project", "updated", "created", "description"];

    private readonly JiraOptions _options;
    private readonly ISecretStore _secrets;
    private readonly HttpClient _http;

    public JiraClient(
        JiraOptions options,
        ISecretStore secrets,
        HttpMessageHandler? handler = null)
    {
        _options = options;
        _secrets = secrets;
        _http = JiraEndpoint.CreateClient(options.BaseUrl, handler);
    }

    /// <summary>The site URL configured by the local app.</summary>
    public string BaseUrl => _options.BaseUrl;

    internal JiraAuthMode AuthMode => _options.AuthMode;

    private string ApiPath => _options.AuthMode == JiraAuthMode.Server ? "rest/api/2" : "rest/api/3";

    /// <summary>
    /// True when the secret store carries a JIRA PAT (+ e-mail for Cloud). Cheap
    /// (the store is in-process); the callers use it to fail BEFORE a network round
    /// trip when possible — the authoritative check stays per-call in
    /// <see cref="ResolveAuthHeader"/>.
    /// </summary>
    public bool IsConfigured() =>
        _http.BaseAddress is not null && !string.IsNullOrWhiteSpace(_secrets.TryRead(SecretNames.JiraPat)) &&
        (_options.AuthMode == JiraAuthMode.Server ||
         !string.IsNullOrWhiteSpace(_secrets.TryRead(SecretNames.JiraEmail)));

    /// <summary>
    /// Searches issues by JQL (one page). Server uses <paramref name="startAt"/>;
    /// Cloud uses <paramref name="nextPageToken"/> and does not accept an offset.
    /// </summary>
    public async Task<JsonNode> SearchAsync(
        string jql, int startAt, int maxResults, CancellationToken ct = default,
        string? nextPageToken = null)
    {
        if (string.IsNullOrWhiteSpace(jql))
            throw new ArgumentException("jql is required", nameof(jql));

        if (AuthMode == JiraAuthMode.Server)
        {
            var query = $"{ApiPath}/search?jql={Uri.EscapeDataString(jql)}" +
                        $"&startAt={startAt.ToString(System.Globalization.CultureInfo.InvariantCulture)}" +
                        $"&maxResults={maxResults.ToString(System.Globalization.CultureInfo.InvariantCulture)}" +
                        "&fields=" + string.Join(',', CollectorFields);
            return await SendAsync(HttpMethod.Get, query, body: null, ct).ConfigureAwait(false);
        }

        var body = new JsonObject
        {
            ["jql"] = jql,
            ["maxResults"] = maxResults,
            ["fields"] = new JsonArray(CollectorFields.Select(f => (JsonNode)f).ToArray()),
        };
        if (nextPageToken is not null)
            body["nextPageToken"] = nextPageToken;
        return await SendAsync(HttpMethod.Post, $"{ApiPath}/search/jql", body, ct).ConfigureAwait(false);
    }

    /// <summary>One issue by key or id (Tempo's issue-id resolution + enrichment).</summary>
    public async Task<JsonNode> GetIssueAsync(string issueKeyOrId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(issueKeyOrId))
            throw new ArgumentException("issue key is required", nameof(issueKeyOrId));
        return await SendAsync(HttpMethod.Get, $"{ApiPath}/issue/{Uri.EscapeDataString(issueKeyOrId)}",
            body: null, ct).ConfigureAwait(false);
    }

    /// <summary>Creates an issue (the <c>jira.create_issue</c> handler's single call).</summary>
    public async Task<JsonNode> CreateIssueAsync(JsonObject fields, string description, CancellationToken ct = default)
    {
        // Cloud v3 requires Atlassian Document Format for description; v2 takes a string.
        fields["description"] = _options.AuthMode == JiraAuthMode.Cloud
            ? ToAdf(description)
            : JsonValue.Create(description);
        var body = new JsonObject { ["fields"] = fields };
        return await SendAsync(HttpMethod.Post, $"{ApiPath}/issue", body, ct).ConfigureAwait(false);
    }

    private static JsonObject ToAdf(string text) => new()
    {
        ["type"] = "doc",
        ["version"] = 1,
        ["content"] = new JsonArray(text.ReplaceLineEndings("\n").Split('\n').Select(line =>
        {
            var paragraph = new JsonObject { ["type"] = "paragraph" };
            if (line.Length > 0)
                paragraph["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = line });
            return (JsonNode)paragraph;
        }).ToArray()),
    };

    /// <summary>
    /// The authenticated user's account id (Tempo v4 worklogs carry <c>authorAccountId</c>)
    /// or null when the answer carries none.
    /// </summary>
    public async Task<string?> GetMyAccountIdAsync(CancellationToken ct = default)
    {
        var node = await SendAsync(HttpMethod.Get, $"{ApiPath}/myself", body: null, ct)
            .ConfigureAwait(false);
        return node["accountId"] is JsonValue v && v.TryGetValue<string>(out var id) ? id : null;
    }

    // -- plumbing --------------------------------------------------------------------------------------

    private async Task<JsonNode> SendAsync(
        HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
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
        if (_http.BaseAddress is null)
            throw new JiraCollectorUnavailableException("JIRA is not configured — " + JiraEndpoint.BaseUrlError);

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

    public void Dispose() => _http.Dispose();
}
