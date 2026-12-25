using Eva.Backend.Abstractions;
using Eva.Backend.Services.Todos;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Actions;

/// <summary>
/// <c>jira.tempo.submit</c> (Wave 6, §16 row 1092: the WorkLogSubmission action-01 —
/// "Jira Tempo submission") — HONEST STUB until the JIRA wave (§14.1 row 7): every
/// execution books a FAILED outcome naming the missing adapter, NEVER a fake success
/// (the §6.8 discipline: an unimplemented handler degrades honestly). The payload
/// validation below is real (the handler contract stays authoritative even for a stub)
/// so a malformed payload surfaces as a validation error, not as the wave message.
///
/// <para>Wave 7 replaces the stub body with the real Tempo submission: the payload
/// carries <c>day</c>, the distinct <c>tickets</c> (comma-joined), the <c>unticketed</c>
/// count and the full <c>entries</c> markdown (the collector groups per ticket number —
/// §6.1 Jira ticket field).</para>
/// </summary>
public sealed class JiraTempoSubmitActionHandler : IActionHandler
{
    public const string HandlerId = ActionHandlerIds.JiraTempoSubmit;

    /// <summary>The honest failure text — names the missing adapter and the wave (§14.1 row 7).</summary>
    public const string NotAvailableError =
        "Jira/Tempo submission requires the JIRA adapter — lands with Wave 7 (§14.1)";

    private readonly ILogger<JiraTempoSubmitActionHandler> _logger;

    public JiraTempoSubmitActionHandler(ILogger<JiraTempoSubmitActionHandler>? logger = null)
    {
        _logger = logger ?? NullLogger<JiraTempoSubmitActionHandler>.Instance;
    }

    public string Id => HandlerId;

    public Task<ActionOutcome> ExecuteAsync(ActionProposal proposal, CancellationToken ct = default)
    {
        var context = proposal.Context ?? EmptyContext;

        // Real payload validation (the handler contract stays authoritative): the
        // collector always carries day + entries; a refined hand-written payload missing
        // them is a producer bug and must not masquerade as the wave message.
        if (!TodoActionContext.TryGet(context, "day", out var day) ||
            string.IsNullOrWhiteSpace(day))
            return Task.FromResult(new ActionOutcome(false,
                Error: "jira.tempo.submit needs a 'day' (the submission day) in its payload"));

        if (!TodoActionContext.TryGet(context, "entries", out var entries) ||
            string.IsNullOrWhiteSpace(entries))
            return Task.FromResult(new ActionOutcome(false,
                Error: "jira.tempo.submit needs 'entries' (the day's worklog) in its payload"));

        _logger.LogInformation(
            "jira.tempo.submit: worklog submission for {Day} — {Error}", day, NotAvailableError);

        return Task.FromResult(new ActionOutcome(false, Error: NotAvailableError));
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyContext =
        new Dictionary<string, string>(StringComparer.Ordinal);
}
