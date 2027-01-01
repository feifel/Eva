using System.Text.Json.Nodes;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Jira;
using Eva.Backend.Services.Todos;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Actions;

/// <summary>
/// <c>jira.create_issue</c> (Wave 7a, §6.8 + §14.1 row 7 — the program's first real
/// extensibility proof): creates a REAL JIRA issue from the proposal payload
/// (title/body/issuetype/labels, project override or the config default). The
/// credentials resolve through <see cref="ISecretStore"/> per call (§9 — never the
/// config, never logged); a missing PAT/e-mail or a refused credential books a FAILED
/// outcome naming what is missing (§6.8 discipline — never a fake success), and a
/// transient JIRA error is an honest failed outcome with the status.
///
/// <para>The fake seam (<c>requests:collectors:jiraFake:enabled</c>) swaps the client
/// transport for deterministic canned answers — the handler code path is IDENTICAL
/// (xUnit + the QA harness prove it end-to-end); real JIRA traffic verifies on
/// Windows.</para>
///
/// <para><b>Idempotency posture (review m1):</b> the issue description carries the
/// same marker pattern as the Tempo handler — <c>eva-action:&lt;requestId&gt;/
/// &lt;actionId&gt;</c> (the proposal id) — so a duplicate from an executor retry is
/// FINDABLE in JIRA and mergeable by hand. The documented window: a create whose
/// response was lost can create twice on retry (no local ledger — the mirror of the
/// Tempo handler's documented double-submit window; the Tab 5 proposal review is the
/// primary gate, and the marker is the recovery aid).</para>
/// </summary>
public sealed class JiraCreateIssueActionHandler : IActionHandler
{
    public const string HandlerId = ActionHandlerIds.JiraCreateIssue;

    /// <summary>The default issue type when the payload carries none.</summary>
    public const string DefaultIssueType = "Task";

    /// <summary>
    /// JIRA Cloud caps an issue DESCRIPTION at 32,767 chars — the body is capped at
    /// 32,000 (the eva-action marker + joiner + a margin fit inside the remote limit).
    /// The execution-time body fallback caps at the SAME number (via
    /// RequestActionBodyFallback.HandlerBodyCap), so neither a user-typed nor an
    /// injected body can ever 400 remotely — cap-and-file, the summary-cap shape
    /// above (review M1 of the body-fallback round).
    /// </summary>
    public const int MaxBodyLength = 32_000;

    private readonly JiraClient _client;
    private readonly JiraOptions _options;
    private readonly ILogger _logger;

    public JiraCreateIssueActionHandler(
        JiraClient client,
        JiraOptions options,
        ILogger<JiraCreateIssueActionHandler>? logger = null)
    {
        _client = client;
        _options = options;
        _logger = logger ?? NullLogger<JiraCreateIssueActionHandler>.Instance;
    }

    public string Id => HandlerId;

    public async Task<ActionOutcome> ExecuteAsync(ActionProposal proposal, CancellationToken ct = default)
    {
        var context = proposal.Context ?? EmptyContext;

        // -- payload validation (the handler contract stays authoritative) -----------------------
        if (!TodoActionContext.TryGet(context, "title", out var title) ||
            string.IsNullOrWhiteSpace(title))
            return new ActionOutcome(false,
                Error: "jira.create_issue needs a 'title' (the issue summary) in its payload");

        title = title.Trim();
        if (title.Length > 255)
            title = title[..254] + "…"; // JIRA summaries are capped — cap-and-file

        var project = TodoActionContext.TryGet(context, "project", out var projectRaw)
            ? projectRaw.Trim()
            : (_options.DefaultProject ?? string.Empty);
        if (string.IsNullOrWhiteSpace(project))
            return new ActionOutcome(false,
                Error: "jira.create_issue needs a project — set one in the payload or " +
                       "the default (jira:defaultProject config)");

        TodoActionContext.TryGet(context, "body", out var body);
        if (body is { Length: > MaxBodyLength })
            body = body[..(MaxBodyLength - 1)] + "…"; // remote description cap — cap-and-file
        var issueType = TodoActionContext.TryGet(context, "issuetype", out var typeRaw) &&
                        !string.IsNullOrWhiteSpace(typeRaw)
            ? typeRaw.Trim()
            : DefaultIssueType;
        var labels = ParseLabels(TodoActionContext.TryGet(context, "labels", out var labelsRaw)
            ? labelsRaw
            : null);

        // -- the real create (the secret store resolves credentials per call) ----------------------
        var fields = new JsonObject
        {
            ["project"] = new JsonObject { ["key"] = project },
            ["summary"] = title,
            ["issuetype"] = new JsonObject { ["name"] = issueType },
        };

        // m1 (Wave-7a review): the same idempotency marker pattern as the Tempo
        // handler — eva-action:<requestId>/<actionId> (the proposal id) rides the
        // issue description, so an executor-retry duplicate is FINDABLE in JIRA
        // (mergeable by hand). The documented window: a create whose response was
        // lost can create twice on retry (no local ledger).
        var descriptionParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(body))
            descriptionParts.Add(body.Trim());
        descriptionParts.Add($"{JiraTempoSubmitActionHandler.MarkerPrefix}{proposal.Id}");

        if (labels.Count > 0)
            fields["labels"] = new JsonArray(labels.Select(l => (JsonNode)l).ToArray());

        try
        {
            var answer = await _client.CreateIssueAsync(fields, string.Join("\n", descriptionParts), ct)
                .ConfigureAwait(false);
            string? key = answer["key"] is JsonValue keyNode && keyNode.TryGetValue<string>(out var keyText)
                ? keyText
                : null;
            if (string.IsNullOrWhiteSpace(key))
                return new ActionOutcome(false,
                    Error: "JIRA accepted the issue create but returned no issue key.");

            _logger.LogInformation("jira.create_issue: created issue {Key} (project {Project})", key, project);
            var result = $"Created JIRA issue {key} in project {project}.";
            if (!string.IsNullOrWhiteSpace(body))
                result += $" ({body.Trim().Length} chars of body)";
            return new ActionOutcome(true, ResultText: result);
        }
        catch (JiraCollectorUnavailableException ex)
        {
            // Not configured / credentials refused — the honest "not configured" state.
            _logger.LogWarning(ex, "jira.create_issue: unavailable — {Reason}", ex.Message);
            return new ActionOutcome(false, Error: ex.Message);
        }
        catch (JiraApiException ex)
        {
            _logger.LogWarning("jira.create_issue: JIRA refused the create — {Message}", ex.Message);
            return new ActionOutcome(false,
                Error: $"JIRA issue create failed — {ex.Message}");
        }
    }

    /// <summary>Comma-separated labels (trimmed, empties dropped, Ordinal-distinct).</summary>
    private static List<string> ParseLabels(string? raw)
    {
        var labels = new List<string>();
        if (string.IsNullOrWhiteSpace(raw))
            return labels;
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries |
                                                StringSplitOptions.TrimEntries))
        {
            if (!labels.Contains(part, StringComparer.Ordinal))
                labels.Add(part);
        }
        return labels;
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyContext =
        new Dictionary<string, string>(StringComparer.Ordinal);
}
