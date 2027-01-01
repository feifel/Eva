using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Jira;
using Eva.Backend.Services.Todos;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Actions;

/// <summary>
/// <c>jira.tempo.submit</c> (Wave 6 §16 row 1092 → REAL since Wave 7a, §14.1 row 7):
/// submits the day's worklog to Tempo — ONE worklog per JIRA TICKET with the summed
/// duration of that ticket's entries (the producer's <c>groups</c> payload is the
/// authoritative submission input; the full <c>entries</c> markdown stays as the
/// human-readable audit trail). Tickets with ZERO bookable seconds are skipped
/// honestly (named in the outcome); entries without a ticket are counted and named;
/// unresolvable issue keys / refused calls are honest per-ticket failures, never a
/// fake success (§6.8 discipline).
///
/// <para><b>Idempotency (PER-TICKET markers — review C2):</b> every worklog
/// description is stamped <c>eva-action:&lt;id&gt;:&lt;TICKET&gt;</c>; before
/// creating, the day's existing worklogs are searched (best-effort — a failing
/// search degrades to "nothing found" with a log line) and the tickets THIS action
/// already submitted are collected PER TICKET. Full coverage → idempotent skip
/// WITHOUT re-submitting; PARTIAL coverage (a prior run landed some tickets and a
/// Tempo 5xx dropped the rest) → ONLY the UNCOVERED groups are submitted, so a
/// retry can never book a FALSE success while silently dropping tickets. The
/// documented window stays: a worklog sent whose response was lost can be submitted
/// twice (no local ledger — same trade-off as the m3 provenance pattern in
/// <see cref="WorkLogReportActionHandler"/>).</para>
///
/// <para><b>Tempo reality (Wave-7a research):</b> the current Tempo Cloud API is v4 —
/// <c>POST /4/worklogs</c> with the NUMERIC <c>issueId</c> (not the key!),
/// <c>timeSpentSeconds</c>, <c>startDate</c>; the handler resolves each ticket key
/// through <see cref="JiraClient.GetIssueAsync"/> first. Auth: a separate Tempo token
/// (<c>Eva/tempo/apiToken</c>) when stored, else the Cloud basic-auth pair. The lock
/// said "v3" — v3 is retired on api.tempo.io; the deviation is recorded in the report
/// and the base URL is configurable either way.</para>
/// </summary>
public sealed class JiraTempoSubmitActionHandler : IActionHandler
{
    public const string HandlerId = ActionHandlerIds.JiraTempoSubmit;

    /// <summary>The idempotency marker stamped into every worklog description.</summary>
    public const string MarkerPrefix = "eva-action:";

    /// <summary>Cap on the description's ticket list (Tempo descriptions are long-text
    /// but the marker must stay findable — the full ticket list rides the outcome).</summary>
    private const int MaxResultTicketList = 20;

    private readonly JiraClient _jira;
    private readonly TempoClient _tempo;
    private readonly ILogger _logger;

    public JiraTempoSubmitActionHandler(
        JiraClient jira,
        TempoClient tempo,
        ILogger<JiraTempoSubmitActionHandler>? logger = null)
    {
        _jira = jira;
        _tempo = tempo;
        _logger = logger ?? NullLogger<JiraTempoSubmitActionHandler>.Instance;
    }

    public string Id => HandlerId;

    public async Task<ActionOutcome> ExecuteAsync(ActionProposal proposal, CancellationToken ct = default)
    {
        var context = proposal.Context ?? EmptyContext;

        // -- Wave-6 payload validation (the handler contract stays authoritative) ----------------
        if (!TodoActionContext.TryGet(context, "day", out var day) ||
            string.IsNullOrWhiteSpace(day))
            return new ActionOutcome(false,
                Error: "jira.tempo.submit needs a 'day' (the submission day) in its payload");

        // M1 (Wave-7a review): entries = the human-readable audit trail, groups = the
        // AUTHORITATIVE submission input. 'entries' is REQUIRED ONLY WHEN groups is
        // ABSENT — a byte-budgeted groups keeps the payload inside the cap, and
        // demanding entries on top of groups would fail a perfectly submittable
        // payload (the recap loop could shrink the markdown to empty and the payload
        // builder skips blank values — the old validation then failed EVERY day).
        TodoActionContext.TryGet(context, "groups", out var groupsRaw);
        var hasGroups = !string.IsNullOrWhiteSpace(groupsRaw);
        if (!hasGroups &&
            (!TodoActionContext.TryGet(context, "entries", out var entriesFallback) ||
             string.IsNullOrWhiteSpace(entriesFallback)))
            return new ActionOutcome(false,
                Error: "jira.tempo.submit needs 'entries' (the day's worklog) in its payload");

        if (!DateTimeOffset.TryParse(day.Trim(), CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var dayDate))
            return new ActionOutcome(false,
                Error: $"jira.tempo.submit: 'day' must be a yyyy-MM-dd date — got '{day.Trim()}'");

        // -- groups (the authoritative submission input, Wave 7a) ----------------------------------
        if (!hasGroups)
            return new ActionOutcome(false,
                Error: "jira.tempo.submit needs 'groups' (the per-ticket submission data) " +
                       "in its payload — the collector always carries it; a refined payload " +
                       "missing it cannot be submitted");

        List<TicketGroup>? groups;
        try
        {
            groups = ParseGroups(groupsRaw);
        }
        catch (JsonException)
        {
            return new ActionOutcome(false,
                Error: "jira.tempo.submit: 'groups' is not valid JSON — cannot submit");
        }

        if (groups.Count == 0)
            return new ActionOutcome(false,
                Error: "jira.tempo.submit: 'groups' carries no tickets — nothing to submit");

        if (_jira.AuthMode != JiraAuthMode.Cloud)
            return new ActionOutcome(false,
                Error: "Tempo submission requires Jira Cloud; Tempo for Jira Server/Data Center is not supported.");

        var unticketed = int.TryParse(
            TodoActionContext.TryGet(context, "unticketed", out var unticketedRaw) ? unticketedRaw : null,
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var unticketedCount)
            ? unticketedCount
            : 0;

        // -- the real submission --------------------------------------------------------------------
        var submitted = new List<string>();
        var priorCovered = new List<string>(); // C2: tickets a PRIOR run of THIS action already landed
        var zeroDuration = new List<string>();
        var failed = new List<(string Ticket, string Reason)>();

        try
        {
            // Idempotency (best-effort, PER-TICKET markers — review C2): collect the
            // tickets THIS action already submitted. Full coverage → the idempotent
            // skip below; PARTIAL coverage (a prior run landed some tickets and a
            // Tempo 5xx dropped the rest) → ONLY the uncovered groups are submitted,
            // so a retry can never book a FALSE success while dropping tickets.
            var alreadySubmitted = await CollectSubmittedTicketsAsync(
                day.Trim(), proposal.Id, ct).ConfigureAwait(false);

            // Resolve the required Cloud ID only if this run actually has a ticket to create.
            string? authorAccountId = null;
            foreach (var group in groups)
            {
                ct.ThrowIfCancellationRequested();
                if (group.Seconds <= 0)
                {
                    zeroDuration.Add(group.Ticket);
                    continue; // honest skip — zero/unresolved duration is never submitted
                }
                if (alreadySubmitted.Contains(group.Ticket))
                {
                    priorCovered.Add(group.Ticket);
                    continue; // C2: landed in a prior run — never re-submitted
                }

                if (authorAccountId is null)
                {
                    try
                    {
                        authorAccountId = await _jira.GetMyAccountIdAsync(ct).ConfigureAwait(false);
                    }
                    catch (JiraApiException ex)
                    {
                        return new ActionOutcome(false, Error: "Tempo author lookup failed — " + ex.Message);
                    }
                    if (string.IsNullOrWhiteSpace(authorAccountId))
                        return new ActionOutcome(false, Error: "Jira Cloud did not return the account ID required by Tempo.");
                }

                try
                {
                    var issueId = await ResolveIssueIdAsync(group.Ticket, ct).ConfigureAwait(false);
                    if (issueId is null)
                    {
                        failed.Add((group.Ticket, "issue key not resolvable to a numeric id"));
                        continue;
                    }

                    var body = new JsonObject
                    {
                        ["issueId"] = issueId.Value,
                        ["timeSpentSeconds"] = group.Seconds,
                        ["startDate"] = day.Trim(),
                        ["authorAccountId"] = authorAccountId,
                        // C2: the PER-TICKET marker — eva-action:<id>:<TICKET> — so a
                        // partial prior run is detectable per ticket (an
                        // action-granular marker cannot tell WHICH tickets landed).
                        ["description"] =
                            $"Eva worklog {day.Trim()} for {group.Ticket} — " +
                            $"{MarkerPrefix}{proposal.Id}:{group.Ticket}",
                    };
                    await _tempo.CreateWorklogAsync(body, ct).ConfigureAwait(false);
                    submitted.Add(group.Ticket);
                }
                catch (JiraCollectorUnavailableException)
                {
                    throw; // credential state — abort the run, report it honestly
                }
                catch (JiraApiException ex)
                {
                    failed.Add((group.Ticket, $"JIRA: {ex.Message}"));
                }
                catch (TempoApiException ex)
                {
                    failed.Add((group.Ticket, $"Tempo: {ex.Message}"));
                }
            }
        }
        catch (JiraCollectorUnavailableException ex)
        {
            _logger.LogWarning(ex, "jira.tempo.submit: unavailable — {Reason}", ex.Message);
            return new ActionOutcome(false, Error: ex.Message);
        }

        // -- outcome composition (honest in every branch, §6.8) ------------------------------------
        var notes = new List<string>();
        if (zeroDuration.Count > 0)
            notes.Add($"skipped {zeroDuration.Count} ticket(s) with zero/unresolved duration: " +
                      JoinTickets(zeroDuration));
        if (unticketed > 0)
            notes.Add($"{unticketed} unticketed entr{(unticketed == 1 ? "y" : "ies")} skipped (no Jira ticket)");
        var notesText = notes.Count > 0 ? " " + string.Join("; ", notes) : string.Empty;

        if (failed.Count == 0)
        {
            if (submitted.Count > 0 || priorCovered.Count > 0)
            {
                // Everything bookable was submitted — this run and/or a prior run
                // (C2 partial coverage). The skips ride as notes, not errors.
                var parts = new List<string>();
                if (submitted.Count > 0)
                    parts.Add(BuildResult(day.Trim(), submitted));
                if (priorCovered.Count > 0)
                    parts.Add($"already submitted in a prior run: {JoinTickets(priorCovered)} " +
                              "(idempotent skip)");
                _logger.LogInformation(
                    "jira.tempo.submit: action {ActionId} complete for {Day} — {Submitted} new, " +
                    "{Prior} prior", proposal.Id, day, submitted.Count, priorCovered.Count);
                return new ActionOutcome(true, ResultText: string.Join("; ", parts) + notesText);
            }

            // Nothing was bookable (all groups zero/unresolved duration) — honest failure.
            var nothingBookable =
                "jira.tempo.submit: nothing bookable — every ticket group had " +
                "zero/unresolved duration" +
                (unticketed > 0 ? $" ({unticketed} unticketed entries)" : string.Empty) +
                (zeroDuration.Count > 0 ? "; " + notes[0] : string.Empty);
            _logger.LogWarning("jira.tempo.submit: {Error}", nothingBookable);
            return new ActionOutcome(false, Error: nothingBookable);
        }

        // Partial or total failure — named per ticket, never a fake success. C2: the
        // Error ALSO names what landed (this run + prior runs) so the durable record
        // tells a retry exactly which tickets are still missing.
        var partialResult = submitted.Count > 0
            ? BuildResult(day.Trim(), submitted) + notesText
            : null;
        var failureError =
            $"jira.tempo.submit: {failed.Count} of {groups.Count} ticket group(s) failed — " +
            string.Join("; ", failed.Select(f => $"{f.Ticket}: {f.Reason}")) +
            (submitted.Count > 0 ? $"; submitted this run: {JoinTickets(submitted)}" : string.Empty) +
            (priorCovered.Count > 0
                ? $"; already submitted in a prior run: {JoinTickets(priorCovered)}"
                : string.Empty) +
            notesText;

        _logger.LogWarning(
            "jira.tempo.submit: {Submitted}/{Total} ticket(s) submitted for {Day} — {Error}",
            submitted.Count, groups.Count, day, failureError);
        return new ActionOutcome(false, ResultText: partialResult, Error: failureError);
    }

    // -- helpers ------------------------------------------------------------------------------------------------

    /// <summary>
    /// Parses the producer's <c>groups</c> payload: a JSON array of
    /// <c>{"ticket": "...", "entries": [{"startedAt","endedAt","seconds"}]}</c>.
    /// Seconds are SUMMED per ticket (a refined hand-written payload may repeat a
    /// ticket; the submission must book the true total exactly once). A group may
    /// carry a scalar <c>seconds</c> instead of entries (accepted — the producer
    /// contract's compact form).
    /// </summary>
    internal static List<TicketGroup> ParseGroups(string json)
    {
        var root = JsonNode.Parse(json);
        if (root is not JsonArray array)
            throw new JsonException("groups is not a JSON array");

        var byTicket = new Dictionary<string, long>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var node in array.OfType<JsonObject>())
        {
            var ticket = node["ticket"] is JsonValue tv && tv.TryGetValue<string>(out var t)
                ? t.Trim()
                : null;
            if (string.IsNullOrWhiteSpace(ticket))
                continue; // unidentifiable group — skipped honestly

            long seconds = 0;
            if (node["entries"] is JsonArray entries)
            {
                foreach (var entry in entries.OfType<JsonObject>())
                {
                    if (entry["seconds"] is JsonValue sv && sv.TryGetValue<long>(out var s) && s > 0)
                        seconds += s;
                }
            }
            else if (node["seconds"] is JsonValue sv2 && sv2.TryGetValue<long>(out var s2) && s2 > 0)
            {
                seconds = s2;
            }

            if (!byTicket.TryGetValue(ticket, out var total))
            {
                byTicket[ticket] = seconds;
                order.Add(ticket);
            }
            else
            {
                byTicket[ticket] = total + seconds;
            }
        }

        return order.Select(t => new TicketGroup(t, byTicket[t])).ToList();
    }

    /// <summary>Resolves a ticket key to Tempo's numeric issue id (v4 worklog input).
    /// m3 (Wave-7a review): a 404 issue lookup means the key DOES NOT EXIST — the
    /// honest "issue key not resolvable" per-ticket failure (transient/permission
    /// errors stay JiraApiException failures naming the status).</summary>
    private async Task<long?> ResolveIssueIdAsync(string ticketKey, CancellationToken ct)
    {
        JsonNode answer;
        try
        {
            answer = await _jira.GetIssueAsync(ticketKey, ct).ConfigureAwait(false);
        }
        catch (JiraApiException ex) when (ex.StatusCode == 404)
        {
            return null; // the key does not exist — not resolvable
        }

        if (answer["id"] is JsonValue idValue)
        {
            if (idValue.TryGetValue<long>(out var numeric))
                return numeric;
            if (idValue.TryGetValue<string>(out var text) && long.TryParse(text, out var parsed))
                return parsed;
        }
        return null;
    }

    /// <summary>
    /// Review C2 (Wave-7a fixes): collects the TICKETS this action already submitted —
    /// the day's worklogs whose description carries this action's PER-TICKET marker
    /// (<c>eva-action:&lt;id&gt;:&lt;TICKET&gt;</c>). Best-effort: a failing search
    /// degrades to "nothing found" with a log line (never blocks a submission — the
    /// double-submit window is documented). The PER-TICKET granularity is the point:
    /// an action-granular marker cannot tell WHICH tickets a partial prior run landed,
    /// and a coverage check on "any marker of the day" would book a FALSE success
    /// while dropping the uncovered tickets.
    /// </summary>
    private async Task<HashSet<string>> CollectSubmittedTicketsAsync(
        string day, string actionId, CancellationToken ct)
    {
        var prefix = MarkerPrefix + actionId + ":";
        var found = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var answer = await _tempo.SearchWorklogsAsync(day, day, ct).ConfigureAwait(false);
            if (answer is null)
                return found;
            foreach (var result in (answer["results"] as JsonArray)?.OfType<JsonObject>() ?? [])
            {
                if (result["description"] is not JsonValue dv ||
                    !dv.TryGetValue<string>(out var text))
                    continue;
                var idx = text.IndexOf(prefix, StringComparison.Ordinal);
                while (idx >= 0)
                {
                    var start = idx + prefix.Length;
                    var end = start;
                    while (end < text.Length && !char.IsWhiteSpace(text[end]))
                        end++;
                    if (end > start)
                        found.Add(text[start..end]); // a JIRA key never contains whitespace
                    idx = text.IndexOf(prefix, idx + prefix.Length, StringComparison.Ordinal);
                }
            }
        }
        catch (Exception ex) when (ex is TempoApiException or JiraCollectorUnavailableException)
        {
            _logger.LogDebug(ex,
                "jira.tempo.submit: idempotency search failed — proceeding without it (documented best-effort)");
        }
        return found;
    }

    private static string BuildResult(string day, List<string> tickets)
    {
        var shown = tickets.Count <= MaxResultTicketList
            ? string.Join(", ", tickets)
            : string.Join(", ", tickets.Take(MaxResultTicketList)) + $" (+{tickets.Count - MaxResultTicketList} more)";
        return $"Submitted {tickets.Count} worklog(s) to Tempo for {day}: {shown}.";
    }

    private static string JoinTickets(List<string> tickets)
    {
        var shown = tickets.Count <= MaxResultTicketList
            ? string.Join(", ", tickets)
            : string.Join(", ", tickets.Take(MaxResultTicketList)) + $" (+{tickets.Count - MaxResultTicketList} more)";
        return shown;
    }

    internal sealed record TicketGroup(string Ticket, long Seconds);

    private static readonly IReadOnlyDictionary<string, string> EmptyContext =
        new Dictionary<string, string>(StringComparer.Ordinal);
}
