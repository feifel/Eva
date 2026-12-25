using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eva.Backend.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Requests;

/// <summary>A GitLab REST call failed for a reason OTHER THAN credentials.</summary>
public sealed class GitLabApiException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// The GitLab collector cannot collect right now — no PAT in the secret store, or
/// GitLab refused it (401/403). A STATE, not a broken adapter: the collector service
/// throttles its logging via the shared <see cref="CollectorUnavailableException"/>
/// catch; the honest "not configured" state matches the Blazor subtab's placeholder.
/// </summary>
public sealed class GitLabCollectorUnavailableException(string message, Exception? inner = null)
    : CollectorUnavailableException(message, inner);

/// <summary>
/// The <c>gitlab</c> adapter's config contract (Wave-7a, §6.10 adapter settings):
/// <c>settings.projects</c> is the REQUIRED comma-separated list of project paths
/// (<c>group/proj</c> — TaskTypeConfig keeps only STRINGS, so a list is a list);
/// <c>settings.ageDays</c> is the staleness threshold (default 30); <c>settings.baseUrl</c>
/// overrides the app default (<c>https://gitlab.com</c>). The PAT resolves from the
/// secret store (<see cref="SecretNames.GitLabPat"/>, <c>PRIVATE-TOKEN</c> header) —
/// NEVER from the config (§6.10/§9).
/// </summary>
public static class GitLabCollectorSettings
{
    public const string ProjectsKey = "projects";
    public const string AgeDaysKey = "ageDays";
    public const string BaseUrlKey = "baseUrl";

    /// <summary>The staleness threshold default (lead lock: ageDays 30).</summary>
    public const int DefaultAgeDays = 30;

    /// <summary>One page of MRs/branches per request (GitLab's per_page ceiling).</summary>
    public const int PageSize = 100;

    /// <summary>Bounded MR pagination: 2 pages × <see cref="PageSize"/> per project
    /// per poll (documented bound, like the graph adapter's single page — a project
    /// with MORE open MRs older than the threshold files its newest ones; the next
    /// poll re-checks the same bounded window).</summary>
    public const int MaxMrPages = 2;

    /// <summary>Bounded branch check: at most this many non-default branches get a
    /// last-commit query per project per poll (the documented per-branch cap — each
    /// checked branch also costs one bounded source-MR query).</summary>
    public const int MaxBranchesPerProject = 50;

    /// <summary>Parses the comma-separated project list (empty entries dropped).</summary>
    public static IReadOnlyList<string> ParseProjects(IReadOnlyDictionary<string, string> settings)
    {
        if (!settings.TryGetValue(ProjectsKey, out var raw) || string.IsNullOrWhiteSpace(raw))
            return [];
        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>Resolves <c>settings.ageDays</c> (invalid/non-positive → the default).</summary>
    public static int ResolveAgeDays(IReadOnlyDictionary<string, string> settings)
    {
        if (settings.TryGetValue(AgeDaysKey, out var raw) &&
            int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var days) &&
            days > 0)
            return days;
        return DefaultAgeDays;
    }

    /// <summary>Resolves the base URL (settings override over the app default);
    /// false + reason when neither is an absolute http(s) URL.</summary>
    public static bool TryResolveBaseUrl(
        IReadOnlyDictionary<string, string> settings, string appDefault,
        out string baseUrl, out string? error)
    {
        baseUrl = appDefault;
        error = null;
        if (settings.TryGetValue(BaseUrlKey, out var raw) && !string.IsNullOrWhiteSpace(raw))
            baseUrl = raw.Trim();
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            error = $"'{baseUrl}' is not an absolute http(s) URL";
            return false;
        }
        return true;
    }
}

/// <summary>
/// A thin GitLab REST v4 client over the endpoints the collector needs (project
/// resolution, MR list, branch list, single-commit lookup). Auth: the
/// <c>PRIVATE-TOKEN</c> header from <see cref="SecretNames.GitLabPat"/> — missing or
/// refused (401/403) throws <see cref="GitLabCollectorUnavailableException"/> (the
/// shared unavailable base → the collector service's throttle). Redirects are NOT
/// followed; nothing beyond status codes is logged (§9).
/// </summary>
public sealed class GitLabClient : IDisposable
{
    private readonly ISecretStore _secrets;
    private readonly HttpClient _http;

    public GitLabClient(
        string baseUrl,
        ISecretStore secrets,
        HttpMessageHandler? handler = null,
        ILogger? logger = null)
    {
        _secrets = secrets;
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            BaseAddress = ToBase(baseUrl),
            Timeout = TimeSpan.FromSeconds(60),
        };
    }

    public bool IsConfigured() => _secrets.TryRead(SecretNames.GitLabPat) is { Length: > 0 };

    /// <summary>GET one JSON document (path relative to the base URL, e.g.
    /// <c>api/v4/projects/group%2Fproj</c>). Throws on failure — the adapter decides
    /// per call whether a failure is a skipped project or a fatal pass.</summary>
    public async Task<JsonNode> GetAsync(string path, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        var pat = _secrets.TryRead(SecretNames.GitLabPat);
        if (string.IsNullOrWhiteSpace(pat))
            throw new GitLabCollectorUnavailableException(
                "GitLab is not configured — store the personal access token in the " +
                "credential store under 'Eva/gitlab/pat'");
        // Review N2 (Wave-7a fixes): TryAddWithoutValidation DROPS an invalid header
        // value silently — the request would go out UNAUTHENTICATED and a misleading
        // 401 would blame the token instead of the value. Check and fail honestly.
        if (!request.Headers.TryAddWithoutValidation("PRIVATE-TOKEN", pat))
            throw new GitLabCollectorUnavailableException(
                "GitLab PAT is not a valid header value — store a clean token under " +
                "'Eva/gitlab/pat' (no control characters/newlines)");

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (response.IsSuccessStatusCode)
            return await ReadJsonAsync(response, ct).ConfigureAwait(false);

        // Review N1 (Wave-7a fixes): the response is already owned by `using var` —
        // no inner using block (the double dispose on the error path).
        if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized
            or System.Net.HttpStatusCode.Forbidden)
            throw new GitLabCollectorUnavailableException(
                $"GitLab refused the credentials (HTTP {(int)response.StatusCode}) — " +
                "check the PAT in the credential store (Eva/gitlab/pat)");

        throw new GitLabApiException((int)response.StatusCode,
            $"GitLab returned HTTP {(int)response.StatusCode}.");
    }

    private static async Task<JsonNode> ReadJsonAsync(
        System.Net.Http.HttpResponseMessage response, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            return JsonNode.Parse(
                await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false))
                ?? throw new GitLabApiException((int)response.StatusCode, "GitLab returned an empty answer.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new GitLabApiException(0, "GitLab sent its answer too slowly.");
        }
        catch (JsonException)
        {
            throw new GitLabApiException((int)response.StatusCode, "GitLab returned an unreadable answer.");
        }
    }

    private static Uri ToBase(string baseUrl) =>
        Uri.TryCreate(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/", UriKind.Absolute, out var uri)
            ? uri
            : throw new ArgumentException($"'{baseUrl}' is not an absolute URL", nameof(baseUrl));

    public void Dispose() => _http.Dispose();
}

/// <summary>
/// The <c>gitlab</c> collection adapter (Wave-7a, §6.10/SPECS2 §5.1): config-driven
/// staleness watch over the configured projects — TWO views per project:
/// <c>old-mrs</c> (unmerged merge requests opened before now−ageDays) and
/// <c>old-branches</c> (non-default branches whose last commit is older than
/// now−ageDays — the last commit rides THE BRANCH-LIST ANSWER's embedded
/// <c>commit</c> object; review C1: there is NO per-branch commits query, that path
/// is not a real GitLab endpoint everywhere and halving the calls is the cheaper
/// shape too). Bounded pagination is documented on
/// <see cref="GitLabCollectorSettings.MaxMrPages"/> /
/// <see cref="GitLabCollectorSettings.MaxBranchesPerProject"/> (each checked branch
/// costs ONE bounded source-MR query — recorded in the item body, never a dedup
/// veto: an old branch is a cleanup candidate even when an MR exists).
///
/// <para>ExternalIds: <c>gitlab:mr:&lt;project&gt;:&lt;iid&gt;</c> and
/// <c>gitlab:branch:&lt;project&gt;:&lt;branch&gt;</c> (the seen index is PER task
/// type, so two GitLab task types watch independently). The body's first line carries
/// the matched view (<c>Views: old-mrs</c> / <c>Views: old-branches</c>) — the 7b
/// saved-view chips consume it through the list projection's <c>view</c> field.
/// Per-project failures (404, transient) are logged and skipped — one broken project
/// never sinks the poll (§6.10). Missing credentials throw
/// <see cref="GitLabCollectorUnavailableException"/> (the throttle owns it).</para>
/// </summary>
public sealed class GitLabRequestCollector : IRequestCollector
{
    public const string DefaultBaseUrl = "https://gitlab.com";

    private readonly ISecretStore _secrets;
    private readonly HttpMessageHandler? _transport;
    private readonly ILogger _logger;

    public GitLabRequestCollector(
        ISecretStore secrets,
        HttpMessageHandler? transport = null,
        ILogger? logger = null)
    {
        _secrets = secrets;
        _transport = transport;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>Must match the config.json <c>"adapter"</c> value.</summary>
    public string AdapterId => "gitlab";

    public async Task<CollectedRequests> CollectAsync(
        TaskTypeConfig config, CancellationToken ct = default)
    {
        var projects = GitLabCollectorSettings.ParseProjects(config.Settings);
        if (projects.Count == 0)
        {
            // Throttle-gated (once per task type + hourly): an unconfigured project
            // list is a persistent state until the user fills it in — noise at poll
            // cadence (the seeded GitLab config starts empty by design).
            if (ConfigWarningGate.ShouldLog($"gitlab:{config.TaskType}:noprojects", DateTimeOffset.UtcNow))
                _logger.LogWarning(
                    "gitlab collector: task type '{TaskType}' has no projects " +
                    "(settings.projects: comma-separated group/project paths) — config skipped",
                    config.TaskType);
            return CollectedRequests.Empty;
        }

        if (!GitLabCollectorSettings.TryResolveBaseUrl(
                config.Settings, DefaultBaseUrl, out var baseUrl, out var urlError))
        {
            if (ConfigWarningGate.ShouldLog($"gitlab:{config.TaskType}:url", DateTimeOffset.UtcNow))
                _logger.LogWarning(
                    "gitlab collector: task type '{TaskType}' — {Error} — config skipped",
                    config.TaskType, urlError);
            return CollectedRequests.Empty;
        }

        var ageDaysRaw = config.Settings.TryGetValue(GitLabCollectorSettings.AgeDaysKey, out var raw)
            ? raw
            : null;
        var ageDays = GitLabCollectorSettings.ResolveAgeDays(config.Settings);
        // Review N5 (Wave-7a fixes): an INVALID ageDays used to default SILENTLY —
        // one throttle-gated warning line names the bad value and the default it
        // falls back to (the config stays usable; the user can fix it at leisure).
        if (!string.IsNullOrWhiteSpace(ageDaysRaw) &&
            (!int.TryParse(ageDaysRaw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture,
                out var parsedAge) || parsedAge != ageDays))
        {
            if (ConfigWarningGate.ShouldLog($"gitlab:{config.TaskType}:agedays", DateTimeOffset.UtcNow))
                _logger.LogWarning(
                    "gitlab collector: task type '{TaskType}' — settings.ageDays '{Raw}' is invalid " +
                    "(positive integer expected) — using the default {Default} days",
                    config.TaskType, ageDaysRaw.Trim(), GitLabCollectorSettings.DefaultAgeDays);
        }

        using var client = new GitLabClient(baseUrl, _secrets, _transport, _logger);

        // Fail BEFORE any network round trip when the store carries no PAT — the
        // honest "not configured" state (the per-call check stays authoritative).
        if (!client.IsConfigured())
            throw new GitLabCollectorUnavailableException(
                "GitLab is not configured — store the personal access token in the " +
                "credential store under 'Eva/gitlab/pat'");

        var cutoff = DateTimeOffset.UtcNow.AddDays(-ageDays);
        var items = new List<CollectedRequest>();
        foreach (var projectPath in projects)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                items.AddRange(await CollectProjectAsync(client, projectPath, cutoff, ct));
            }
            catch (GitLabCollectorUnavailableException)
            {
                throw; // credentials refused — the unavailable discipline owns it
            }
            catch (GitLabApiException ex)
            {
                // Per-project isolation: one broken/missing project is logged and
                // skipped, the rest of the poll continues (§6.10).
                _logger.LogWarning(
                    "gitlab collector: project '{Project}' of '{TaskType}' failed — {Message} " +
                    "(skipped this poll)", projectPath, config.TaskType, ex.Message);
            }
        }

        _logger.LogDebug(
            "gitlab collector: {Items} stale item(s) across {Projects} project(s) for '{TaskType}'",
            items.Count, projects.Count, config.TaskType);
        return new CollectedRequests { Items = items };
    }

    // -- per-project collection -------------------------------------------------------------------

    private async Task<List<CollectedRequest>> CollectProjectAsync(
        GitLabClient client, string projectPath, DateTimeOffset cutoff, CancellationToken ct)
    {
        var project = await client.GetAsync($"api/v4/projects/{Uri.EscapeDataString(projectPath)}", ct);
        if (project["id"] is not JsonValue idValue || !idValue.TryGetValue<long>(out var projectId))
            throw new GitLabApiException(0, $"project '{projectPath}' has no numeric id");
        var defaultBranch = NodeString(project["default_branch"]);
        var webUrl = (NodeString(project["web_url"]) ?? DefaultBaseUrl.TrimEnd('/')).TrimEnd('/');

        var items = new List<CollectedRequest>();
        items.AddRange(await CollectOldMergeRequestsAsync(
            client, projectId, projectPath, webUrl, cutoff, ct));

        // Review C1 (Wave-7a fixes): the BRANCH phase runs in its OWN try/catch — a
        // branch failure (the branch list itself, or one bad branch) must NEVER drop
        // the MR items this project already collected. The MRs are filed; the branch
        // view degrades to "nothing this poll" (logged, retried next poll).
        try
        {
            items.AddRange(await CollectOldBranchesAsync(
                client, projectId, projectPath, webUrl, defaultBranch, cutoff, ct));
        }
        catch (GitLabCollectorUnavailableException)
        {
            throw; // credentials refused — the unavailable discipline owns it
        }
        catch (GitLabApiException ex)
        {
            _logger.LogWarning(ex,
                "gitlab collector: branch view of project '{Project}' failed — MRs still filed " +
                "(branch view retried next poll)", projectPath);
        }
        return items;
    }

    private async Task<List<CollectedRequest>> CollectOldMergeRequestsAsync(
        GitLabClient client, long projectId, string projectPath, string webUrl,
        DateTimeOffset cutoff, CancellationToken ct)
    {
        var items = new List<CollectedRequest>();
        var createdBefore = cutoff.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
        for (var page = 0; page < GitLabCollectorSettings.MaxMrPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            var path = $"api/v4/projects/{projectId.ToString(CultureInfo.InvariantCulture)}/merge_requests" +
                       $"?state=opened&created_before={Uri.EscapeDataString(createdBefore)}" +
                       $"&per_page={GitLabCollectorSettings.PageSize.ToString(CultureInfo.InvariantCulture)}";
            var answer = await client.GetAsync(path, ct);
            if (answer is not JsonArray array)
                break; // unexpected shape — stop honestly (never fabricate MRs)

            foreach (var node in array.OfType<JsonObject>())
            {
                ct.ThrowIfCancellationRequested();
                var item = BuildMrItem(node, projectPath, webUrl, cutoff);
                if (item is not null)
                    items.Add(item);
            }

            if (array.Count < GitLabCollectorSettings.PageSize)
                break; // short page — the end of the result set
        }
        return items;
    }

    private async Task<List<CollectedRequest>> CollectOldBranchesAsync(
        GitLabClient client, long projectId, string projectPath, string webUrl,
        string? defaultBranch, DateTimeOffset cutoff, CancellationToken ct)
    {
        var items = new List<CollectedRequest>();
        var answer = await client.GetAsync(
            $"api/v4/projects/{projectId.ToString(CultureInfo.InvariantCulture)}/branches" +
            $"?per_page={GitLabCollectorSettings.PageSize.ToString(CultureInfo.InvariantCulture)}", ct);
        if (answer is not JsonArray array)
            return items; // unexpected shape — stop honestly

        // Review C1 (Wave-7a fixes): the last commit rides THE BRANCH-LIST ANSWER
        // ITSELF — GitLab's branch list embeds each branch's `commit` object
        // (committed_date/created_at/committer_name). The per-branch
        // /repository/branches/{name}/commits query is NOT a real GitLab endpoint on
        // every deployment (it 404s on the first non-default branch on real GitLab,
        // which used to sink the whole project's MRs) — reading the embedded commit
        // also HALVES the API cost (one list call instead of one call per branch).
        var checkedBranches = 0;
        foreach (var node in array.OfType<JsonObject>())
        {
            ct.ThrowIfCancellationRequested();
            var name = NodeString(node["name"]);
            if (string.IsNullOrWhiteSpace(name))
                continue;
            name = name.Trim();
            if (defaultBranch is not null &&
                string.Equals(name, defaultBranch.Trim(), StringComparison.Ordinal))
                continue; // the default branch is never stale by definition
            if (checkedBranches >= GitLabCollectorSettings.MaxBranchesPerProject)
            {
                _logger.LogDebug(
                    "gitlab collector: branch check capped at {Max} per project '{Project}' " +
                    "(documented bound — the next poll continues)",
                    GitLabCollectorSettings.MaxBranchesPerProject, projectPath);
                break;
            }

            // Review C1 (3): per-branch failure isolation — one bad branch (a failing
            // source-MR lookup, an unreadable commit) is skipped and logged, the rest
            // of the branch view AND the project's MRs keep filing.
            try
            {
                checkedBranches++;
                var lastCommit = node["commit"] as JsonObject;
                if (lastCommit is null)
                    continue; // no embedded commit — skip honestly, never guess staleness

                var committed = ParseTimestamp(NodeString(lastCommit["committed_date"])
                    ?? NodeString(lastCommit["created_at"]));
                if (committed is null || committed >= cutoff)
                    continue; // fresh branch — not a staleness candidate

                // The documented per-branch source-MR query (bounded, ONE page): recorded
                // in the body as a fact, never a dedup veto.
                string? mrNote = null;
                try
                {
                    var mrs = await client.GetAsync(
                        $"api/v4/projects/{projectId.ToString(CultureInfo.InvariantCulture)}/merge_requests" +
                        $"?source_branch={Uri.EscapeDataString(name)}&state=opened&per_page=1", ct);
                    var first = (mrs as JsonArray)?.OfType<JsonObject>().FirstOrDefault();
                    if (first is not null)
                    {
                        var iid = NodeString(first["iid"]);
                        if (!string.IsNullOrWhiteSpace(iid))
                            mrNote = $"open MR !{iid.Trim()} targets this branch";
                    }
                }
                catch (GitLabApiException ex)
                {
                    _logger.LogDebug(ex,
                        "gitlab collector: source-MR lookup for branch '{Branch}' failed — " +
                        "filed without the MR note", name);
                }

                var committer = NodeString(lastCommit["committer_name"]) ?? NodeString(lastCommit["author_name"]);
                var body = new StringBuilder();
                body.Append("Views: old-branches\n");
                body.Append($"Last commit: {committed:yyyy-MM-dd}");
                if (!string.IsNullOrWhiteSpace(committer))
                    body.Append($" by {committer.Trim()}");
                body.Append('\n');
                if (mrNote is not null)
                    body.Append(mrNote).Append('\n');

                items.Add(new CollectedRequest(
                    ExternalId: $"gitlab:branch:{projectPath}:{name}",
                    Subject: $"Stale branch {name}",
                    Body: body.ToString(),
                    SenderName: string.IsNullOrWhiteSpace(committer) ? null : committer.Trim(),
                    SourceUrl: $"{webUrl}/-/tree/{Uri.EscapeDataString(name).Replace("%2F", "/", StringComparison.Ordinal)}",
                    Timestamp: committed,
                    SourceKind: "gitlab"));
            }
            catch (OperationCanceledException)
            {
                throw; // caller gone — never swallowed
            }
            catch (Exception ex) when (ex is not GitLabCollectorUnavailableException)
            {
                _logger.LogWarning(ex,
                    "gitlab collector: branch '{Branch}' of project '{Project}' failed — " +
                    "skipped this branch (the rest of the view continues)", name, projectPath);
            }
        }
        return items;
    }

    // -- item building --------------------------------------------------------------------------------

    private static CollectedRequest? BuildMrItem(
        JsonObject node, string projectPath, string webUrl, DateTimeOffset cutoff)
    {
        var iid = NodeString(node["iid"]);
        var title = NodeString(node["title"]);
        if (string.IsNullOrWhiteSpace(iid) || string.IsNullOrWhiteSpace(title))
            return null; // unidentifiable MR — skipped honestly

        // Client-side staleness filter (defense in depth: a server that ignores
        // created_before must not file fresh MRs — the fake seam proves it).
        var created = ParseTimestamp(NodeString(node["created_at"]));
        if (created is not null && created >= cutoff)
            return null;

        var author = NodeString(node["author"] is JsonObject authorObj
            ? authorObj["name"]
            : node["author"]);
        var body = new StringBuilder();
        body.Append("Views: old-mrs\n");
        body.Append($"State: opened");
        if (created is not null)
            body.Append($" | Opened: {created:yyyy-MM-dd}");
        body.Append('\n');

        var description = NodeString(node["description"]);
        if (!string.IsNullOrWhiteSpace(description))
        {
            var text = description.Trim();
            if (text.Length > 2000)
                text = string.Concat(text.AsSpan(0, 1999), "…");
            body.Append('\n').Append(text).Append('\n');
        }

        return new CollectedRequest(
            ExternalId: $"gitlab:mr:{projectPath}:{iid.Trim()}",
            Subject: title.Trim(),
            Body: body.ToString(),
            SenderName: string.IsNullOrWhiteSpace(author) ? null : author.Trim(),
            SourceUrl: $"{webUrl}/-/merge_requests/{iid.Trim()}",
            Timestamp: created ?? DateTimeOffset.UtcNow,
            SourceKind: "gitlab");
    }

    // -- helpers ------------------------------------------------------------------------------------------------

    /// <summary>Reads a node as text. GitLab's JSON carries numeric ids/iids
    /// (e.g. <c>"iid": 7</c>) — numeric JSON values are stringified too, so numeric
    /// identifiers are never silently dropped (Wave 7a: the fake seam caught exactly
    /// this — every MR was discarded because <c>iid</c> is a number).</summary>
    private static string? NodeString(JsonNode? node)
    {
        if (node is not JsonValue value)
            return null;
        if (value.TryGetValue<string>(out var text))
            return text;
        return value.TryGetValue<long>(out var number)
            ? number.ToString(CultureInfo.InvariantCulture)
            : null;
    }

    private static DateTimeOffset? ParseTimestamp(string? raw) =>
        !string.IsNullOrWhiteSpace(raw) &&
        DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
            out var parsed)
            ? parsed
            : null;
}