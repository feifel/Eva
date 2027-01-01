using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Jira;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// The <c>jira</c> adapter's config contract (Wave-7a, §6.10 adapter settings):
/// <c>views</c> is the REQUIRED map viewKey → JQL (the §5.5 saved views). TaskTypeConfig
/// keeps only STRING values, so the seeder writes the map as a JSON-object STRING
/// (<c>"views": "{\"veracode-open\":\"project = MP ...\"}"</c>); the flat
/// <c>view.&lt;viewKey&gt;</c> keys are the user-editable alternative (one JQL per line
/// — friendlier to hand edits) and MERGE under the map (a conflict resolves to the
/// map — the lock's primary shape). Optional <c>settings.baseUrl</c>/<c>settings.authMode</c>
/// must match the local app's <see cref="JiraOptions"/>; vault config cannot retarget credentials.
/// <c>maxAttachmentMb</c> rides for uniformity (the adapter collects no attachments in
/// v1 — the documented deferral, like the graph adapter's Teams attachments).
/// </summary>
public static class JiraCollectorSettings
{
    public const string ViewsKey = "views";
    public const string ViewKeyPrefix = "view.";
    public const string BaseUrlKey = "baseUrl";
    public const string AuthModeKey = "authMode";

    /// <summary>Generous single-pass bound per view (documented, like the graph
    /// adapter's single page): 50 issues per page × up to 10 pages.</summary>
    public const int PageSize = 50;
    public const int MaxIssuesPerView = 500;
    internal const int MaxPagesPerView = MaxIssuesPerView / PageSize;

    /// <summary>Views per config cap (bounded fan-out — a config with more views is
    /// logged and truncated, never silently dropped per view).</summary>
    public const int MaxViews = 20;

    /// <summary>
    /// Parses the view map: the <c>views</c> JSON-object string (primary) merged
    /// OVER the flat <c>view.&lt;viewKey&gt;</c> keys. Invalid JSON in <c>views</c>
    /// degrades to the flat keys with a warning (the caller logs the empty result as
    /// an invalid config); null/empty entries are skipped.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ParseViews(
        IReadOnlyDictionary<string, string> settings, out string? error)
    {
        var views = new Dictionary<string, string>(StringComparer.Ordinal);
        error = null;

        foreach (var (key, value) in settings)
        {
            if (key.StartsWith(ViewKeyPrefix, StringComparison.Ordinal) &&
                key.Length > ViewKeyPrefix.Length &&
                !string.IsNullOrWhiteSpace(value))
            {
                views[key[ViewKeyPrefix.Length..].Trim()] = value.Trim();
            }
        }

        if (settings.TryGetValue(ViewsKey, out var raw) && !string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    error = "settings.views is not a JSON object";
                }
                else
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.String &&
                            !string.IsNullOrWhiteSpace(prop.Value.GetString()))
                        {
                            views[prop.Name.Trim()] = prop.Value.GetString()!.Trim();
                        }
                    }
                }
            }
            catch (JsonException)
            {
                error = "settings.views is not valid JSON";
            }
        }

        return views;
    }

    /// <summary>
    /// Only the local app config can select a destination. Optional matching legacy
    /// vault config is accepted, but an invalid or different URL is logged and skipped.
    /// </summary>
    public static bool TryResolveBaseUrl(
        IReadOnlyDictionary<string, string> settings, string appDefault,
        out string baseUrl, out string? error)
    {
        baseUrl = appDefault;
        error = null;
        if (!JiraEndpoint.TryParse(baseUrl, out var trusted))
        {
            error = JiraEndpoint.BaseUrlError;
            return false;
        }
        if (settings.TryGetValue(BaseUrlKey, out var raw) && !string.IsNullOrWhiteSpace(raw) &&
            (!JiraEndpoint.TryParse(raw.Trim(), out var proposed) ||
             trusted.Scheme != proposed.Scheme ||
             !string.Equals(trusted.IdnHost, proposed.IdnHost, StringComparison.OrdinalIgnoreCase) ||
             trusted.Port != proposed.Port ||
             !string.Equals(trusted.AbsolutePath, proposed.AbsolutePath, StringComparison.Ordinal)))
        {
            error = "settings.baseUrl must match the locally configured Jira site URL";
            return false;
        }
        return true;
    }

    /// <summary>Allows an omitted or matching vault auth mode; never switches credential schemes.</summary>
    public static bool MatchesAuthMode(IReadOnlyDictionary<string, string> settings, JiraAuthMode localMode) =>
        !settings.TryGetValue(AuthModeKey, out var raw) || string.IsNullOrWhiteSpace(raw) ||
        string.Equals(raw.Trim(), localMode == JiraAuthMode.Server ? "server" : "cloud", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// One issue of one view, pre-merge (internal to the adapter's pass).
/// </summary>
internal sealed record JiraCollectedIssue(
    string Key,
    string? Summary,
    string? Status,
    string? Assignee,
    string? IssueType,
    string? Project,
    string? Updated,
    string? Created,
    string? DescriptionText)
{
    /// <summary>The matched views (filled during the cross-view merge — an issue in
    /// two views of the same type files ONCE carrying both).</summary>
    public List<string> Views { get; } = [];
}

/// <summary>
/// The <c>jira</c> collection adapter (Wave-7a, §6.10/SPECS2 §5.1, §14.1 row 7 — the
/// program's first real extensibility proof: "a new Jira task type runs with only
/// config.json + skill files"). One engine parameterized by <c>config.json</c>: every
/// configured saved view's JQL is searched (bounded pagination —
/// <see cref="JiraCollectorSettings.PageSize"/> × <see cref="JiraCollectorSettings.MaxIssuesPerView"/>
/// per view, documented like the graph adapter's single page), the issues are merged
/// BY KEY across views (an issue in two views files once; its body carries every
/// matched view — the 7b saved-view chips consume that identity) and returned as RAW
/// <see cref="CollectedRequest"/>s: externalId <c>jira:&lt;issueKey&gt;</c> (global per
/// issue; the seen index is PER task type — JiraTickets/RoadmapReady stay separate
/// queues), the browser link <c>{baseUrl}/browse/&lt;key&gt;</c>, and
/// summary/status/assignee/issuetype/project/updated into the body. Dedup, filing and
/// the commit trail are the COLLECTOR's job, never the adapter's (§6.10).
///
/// <para><b>Availability discipline:</b> a missing PAT/e-mail in the secret store or a
/// 401/403 answer throws <see cref="JiraCollectorUnavailableException"/> (the shared
/// unavailable base) — the collector service throttles its logging, never crash/spam.
/// Transient errors (5xx, slow) keep the regular per-poll failure logging.</para>
///
/// <para><b>Secrets:</b> none in the config (§6.10/§9) — the PAT (+ e-mail for Cloud)
/// resolve per call from <see cref="ISecretStore"/>; without a store (Linux dev box)
/// the adapter reports the honest "not configured" state, exactly like the Blazor
/// subtab's placeholder. Attachments are NOT collected in v1 (documented deferral —
/// the issue is the priority; the attachment endpoints need a download leg the graph
/// mail adapter proved but this wave does not need for its DoD).</para>
/// </summary>
public sealed class JiraRequestCollector : IRequestCollector
{
    private readonly JiraOptions _options;
    private readonly ISecretStore _secrets;
    private readonly HttpMessageHandler? _transport;
    private readonly ILogger _logger;

    public JiraRequestCollector(
        JiraOptions options,
        ISecretStore secrets,
        HttpMessageHandler? transport = null,
        ILogger? logger = null)
    {
        _options = options;
        _secrets = secrets;
        _transport = transport;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>Must match the config.json <c>"adapter"</c> value.</summary>
    public string AdapterId => "jira";

    public async Task<CollectedRequests> CollectAsync(
        TaskTypeConfig config, CancellationToken ct = default)
    {
        // views REQUIRED — missing/invalid makes the config invalid: logged + skipped,
        // the system keeps running (§6.10, the settings.kind precedent). The warning
        // is throttle-gated (once per task type + hourly — a persistent config state
        // is noise at poll cadence; ConfigWarningGate).
        var views = JiraCollectorSettings.ParseViews(config.Settings, out var viewError);
        if (viewError is not null)
        {
            if (ConfigWarningGate.ShouldLog($"jira:{config.TaskType}:views", DateTimeOffset.UtcNow))
                _logger.LogWarning(
                    "jira collector: task type '{TaskType}' — {Error} — config skipped " +
                    "(fix settings.views: a JSON object of viewKey → JQL)", config.TaskType, viewError);
            return CollectedRequests.Empty;
        }
        if (views.Count == 0)
        {
            if (ConfigWarningGate.ShouldLog($"jira:{config.TaskType}:noviews", DateTimeOffset.UtcNow))
                _logger.LogWarning(
                    "jira collector: task type '{TaskType}' has no views " +
                    "(settings.views JSON map or view.<key> entries) — config skipped", config.TaskType);
            return CollectedRequests.Empty;
        }
        if (views.Count > JiraCollectorSettings.MaxViews)
        {
            // m4 (Wave-7a review): throttle-gated like every other config warning —
            // a capped config is a persistent state, not per-poll noise. The cap is
            // ENFORCED regardless (only the log line is throttled).
            if (ConfigWarningGate.ShouldLog($"jira:{config.TaskType}:viewcap", DateTimeOffset.UtcNow))
                _logger.LogWarning(
                    "jira collector: task type '{TaskType}' has {Count} views — capped at {Max} " +
                    "(bounded fan-out)", config.TaskType, views.Count, JiraCollectorSettings.MaxViews);
            views = views.OrderBy(p => p.Key, StringComparer.Ordinal)
                .Take(JiraCollectorSettings.MaxViews)
                .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        }

        if (!JiraCollectorSettings.TryResolveBaseUrl(
                config.Settings, _options.BaseUrl, out var baseUrl, out var urlError))
        {
            if (ConfigWarningGate.ShouldLog($"jira:{config.TaskType}:url", DateTimeOffset.UtcNow))
                _logger.LogWarning(
                    "jira collector: task type '{TaskType}' — {Error} — config skipped",
                    config.TaskType, urlError);
            return CollectedRequests.Empty;
        }

        if (!JiraCollectorSettings.MatchesAuthMode(config.Settings, _options.AuthMode))
        {
            if (ConfigWarningGate.ShouldLog($"jira:{config.TaskType}:authMode", DateTimeOffset.UtcNow))
                _logger.LogWarning("jira collector: task type '{TaskType}' — settings.authMode must match " +
                    "the locally configured Jira auth mode — config skipped", config.TaskType);
            return CollectedRequests.Empty;
        }

        using var client = new JiraClient(_options, _secrets, _transport);

        // Fail BEFORE any network round trip when the store carries no credentials —
        // the honest "not configured" state (the per-call check stays authoritative).
        if (!client.IsConfigured())
            throw new JiraCollectorUnavailableException(
                "JIRA is not configured — store the PAT (and for Cloud the e-mail) " +
                "in the credential store (Eva/jira/pat, Eva/jira/email)");

        // Cross-view merge: issue key → merged data (views accumulate).
        var byKey = new Dictionary<string, JiraCollectedIssue>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var (viewKey, jql) in views)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var issue in await CollectViewAsync(client, jql, ct))
            {
                if (byKey.TryGetValue(issue.Key, out var merged))
                {
                    if (!merged.Views.Contains(viewKey, StringComparer.Ordinal))
                        merged.Views.Add(viewKey);
                }
                else
                {
                    issue.Views.Add(viewKey);
                    byKey[issue.Key] = issue;
                    order.Add(issue.Key);
                }
            }
        }

        var items = new List<CollectedRequest>();
        foreach (var key in order)
        {
            ct.ThrowIfCancellationRequested();
            items.Add(BuildItem(byKey[key], baseUrl));
        }

        _logger.LogDebug(
            "jira collector: {Issues} issue(s) across {Views} view(s) for '{TaskType}'",
            items.Count, views.Count, config.TaskType);
        return new CollectedRequests { Items = items };
    }

    // -- per-view search (bounded pagination) ------------------------------------------------------

    private async Task<List<JiraCollectedIssue>> CollectViewAsync(
        JiraClient client, string jql, CancellationToken ct)
    {
        var issues = new List<JiraCollectedIssue>();
        var startAt = 0;
        string? nextPageToken = null;
        var seenTokens = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < JiraCollectorSettings.MaxPagesPerView &&
                        issues.Count < JiraCollectorSettings.MaxIssuesPerView; i++)
        {
            ct.ThrowIfCancellationRequested();
            var pageCount = Math.Min(
                JiraCollectorSettings.PageSize, JiraCollectorSettings.MaxIssuesPerView - issues.Count);

            JsonNode page;
            try
            {
                page = await client.SearchAsync(jql, startAt, pageCount, ct, nextPageToken);
            }
            catch (JiraCollectorUnavailableException)
            {
                throw; // credentials refused — the unavailable discipline owns it
            }
            catch (JiraApiException ex)
            {
                // One view's transient failure ends THIS view's pagination; the other
                // views still run (per-view isolation inside one poll).
                _logger.LogWarning(
                    "jira collector: view search failed — {Message} (the other views continue)",
                    ex.Message);
                break;
            }

            if (page is not JsonObject result || result["issues"] is not JsonArray array)
                break; // unexpected shape — stop honestly (never fabricate issues)

            foreach (var node in array.OfType<JsonObject>())
            {
                var parsed = ParseIssue(node);
                if (parsed is not null)
                    issues.Add(parsed);
                if (issues.Count >= JiraCollectorSettings.MaxIssuesPerView)
                    break;
            }

            if (client.AuthMode == JiraAuthMode.Cloud)
            {
                if (result["isLast"] is JsonValue last && last.TryGetValue<bool>(out var isLast) && isLast)
                    break;
                nextPageToken = NodeString(result["nextPageToken"]);
                if (string.IsNullOrWhiteSpace(nextPageToken) || !seenTokens.Add(nextPageToken))
                    break;
                continue; // short or empty Cloud pages can still have a continuation
            }

            if (array.Count == 0)
                break;
            startAt += array.Count;
            if (result["total"] is JsonValue totalValue && totalValue.TryGetValue<int>(out var total))
            {
                if (startAt >= total)
                    break;
            }
            else if (array.Count < pageCount)
                break;
        }
        return issues;
    }

    /// <summary>Parses one search-result issue; null when it carries no key (an
    /// unidentifiable issue can never become a request — skipped honestly).</summary>
    private static JiraCollectedIssue? ParseIssue(JsonObject node)
    {
        var key = NodeString(node["key"]);
        if (string.IsNullOrWhiteSpace(key))
            return null;

        var fields = node["fields"] as JsonObject;
        return new JiraCollectedIssue(
            Key: key.Trim(),
            Summary: NodeString(fields?["summary"]),
            Status: NodeString(fields?["status"]?["name"]),
            Assignee: NodeString(fields?["assignee"]?["displayName"]),
            IssueType: NodeString(fields?["issuetype"]?["name"]),
            Project: NodeString(fields?["project"]?["key"]),
            Updated: NodeString(fields?["updated"]),
            Created: NodeString(fields?["created"]),
            DescriptionText: ExtractDescription(fields?["description"]));
    }

    // -- item building --------------------------------------------------------------------------------

    private static CollectedRequest BuildItem(JiraCollectedIssue issue, string baseUrl)
    {
        var body = new StringBuilder();
        body.Append("Views: ").Append(string.Join(", ", issue.Views)).Append('\n');

        var facts = new List<string>();
        if (!string.IsNullOrWhiteSpace(issue.Status)) facts.Add("Status: " + issue.Status);
        if (!string.IsNullOrWhiteSpace(issue.Assignee)) facts.Add("Assignee: " + issue.Assignee);
        if (!string.IsNullOrWhiteSpace(issue.IssueType)) facts.Add("Type: " + issue.IssueType);
        if (!string.IsNullOrWhiteSpace(issue.Project)) facts.Add("Project: " + issue.Project);
        var updated = issue.Updated ?? issue.Created;
        if (!string.IsNullOrWhiteSpace(updated)) facts.Add("Updated: " + updated);
        if (facts.Count > 0)
        {
            body.Append(string.Join(" | ", facts)).Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(issue.DescriptionText))
        {
            body.Append('\n').Append(issue.DescriptionText.Trim()).Append('\n');
        }

        return new CollectedRequest(
            ExternalId: "jira:" + issue.Key,
            Subject: string.IsNullOrWhiteSpace(issue.Summary) ? issue.Key : issue.Summary.Trim(),
            Body: body.ToString(),
            SenderName: string.IsNullOrWhiteSpace(issue.Assignee) ? null : issue.Assignee.Trim(),
            SourceUrl: $"{baseUrl.TrimEnd('/')}/browse/{Uri.EscapeDataString(issue.Key)}",
            Timestamp: ParseTimestamp(updated ?? issue.Created),
            SourceKind: "jira");
    }

    // -- helpers ------------------------------------------------------------------------------------------------

    /// <summary>Reads a JSON node as a string when it IS one (the graph adapter's
    /// tolerant pattern — edited/corrupt answers never throw).</summary>
    private static string? NodeString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static DateTimeOffset? ParseTimestamp(string? raw) =>
        !string.IsNullOrWhiteSpace(raw) &&
        DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;

    /// <summary>
    /// Plain text on Data Center or minimal Atlassian Document Format extraction
    /// on Cloud: collects <c>text</c> nodes, paragraph breaks become blank lines, lists
    /// become bullet lines. Capped (the body is a request preview — the full issue
    /// lives in JIRA and the link rides the item). Never throws on a malformed doc.
    /// </summary>
    private const int MaxDescriptionChars = 4000;

    private static string? ExtractDescription(JsonNode? description)
    {
        if (description is null)
            return null;
        var sb = new StringBuilder();
        var plainText = NodeString(description);
        if (plainText is null)
            Walk(description, sb, 0);
        var text = (plainText ?? sb.ToString()).Trim();
        if (text.Length == 0)
            return null;
        return text.Length <= MaxDescriptionChars
            ? text
            : string.Concat(text.AsSpan(0, MaxDescriptionChars - 1), "…");
    }

    private static void Walk(JsonNode node, StringBuilder sb, int depth)
    {
        if (depth > 64 || sb.Length >= MaxDescriptionChars)
            return; // pathological nesting/length guard

        switch (node)
        {
            case JsonArray array:
                foreach (var child in array)
                    if (child is not null)
                        Walk(child, sb, depth + 1);
                break;
            case JsonObject obj:
                // m2 (Wave-7a review): GetValue<string> THROWS on a non-string JSON
                // type (numeric/bool/null) — contradicting this extractor's "never
                // throws on a malformed doc" contract and killing the whole type's
                // pass. Read the string tolerantly instead.
                var type = obj["type"] is JsonValue typeValue &&
                           typeValue.TryGetValue<string>(out var typeText)
                    ? typeText
                    : null;
                if (type == "text" && obj["text"] is JsonValue textValue &&
                    textValue.TryGetValue<string>(out var text))
                {
                    sb.Append(text);
                    break;
                }
                if (type is "paragraph" or "heading")
                {
                    if (sb.Length > 0 && sb[^1] != '\n')
                        sb.Append('\n');
                }
                else if (type is "bulletList" or "orderedList")
                {
                    if (sb.Length > 0 && sb[^1] != '\n')
                        sb.Append('\n');
                }
                if (obj["content"] is JsonNode content)
                    Walk(content, sb, depth + 1);
                if (type is "paragraph" or "heading" or "listItem")
                    sb.Append('\n');
                break;
        }
    }
}
