using Eva.Backend.Abstractions;
using Eva.Backend.Services.Todos;
using Eva.Backend.Services.Wiki;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Actions;

/// <summary>
/// <c>worklog.report</c> (Wave 6, §16 row 1092: the WorkLogSubmission action-02 —
/// "EasyStep or Wiki report", config-selected target) — the genuinely working half of
/// the pair: target <c>wiki</c> creates a REAL, accepted wiki entry through
/// <see cref="WikiService.CreateAsync"/> (durable vault file + cache mirror +
/// <c>wiki-updated</c> SSE — the end-to-end proof that the daily submission flow works);
/// target <c>easystep</c> is an HONEST STUB (a failed outcome naming the missing
/// adapter, never a fake success) until the EasyStep adapter lands.
///
/// <para>Payload (flat YAML, the collector's shape): <c>day</c>, <c>target</c>
/// (wiki | easystep), <c>title</c>, <c>entries</c> (the day's worklog markdown). The
/// handler validation stays authoritative at apply time (lead decision — the executor
/// bridge is thin).</para>
/// </summary>
public sealed class WorkLogReportActionHandler : IActionHandler
{
    public const string HandlerId = ActionHandlerIds.WorkLogReport;

    /// <summary>The honest failure text for the easystep target — names the missing adapter.</summary>
    public const string EasyStepNotAvailableError =
        "EasyStep report submission requires the EasyStep adapter — not available yet";

    private readonly WikiService _wiki;
    private readonly ILogger<WorkLogReportActionHandler> _logger;

    public WorkLogReportActionHandler(
        WikiService wiki,
        ILogger<WorkLogReportActionHandler>? logger = null)
    {
        _wiki = wiki;
        _logger = logger ?? NullLogger<WorkLogReportActionHandler>.Instance;
    }

    public string Id => HandlerId;

    public async Task<ActionOutcome> ExecuteAsync(ActionProposal proposal, CancellationToken ct = default)
    {
        var context = proposal.Context ?? EmptyContext;

        if (!TodoActionContext.TryGet(context, "day", out var day) ||
            string.IsNullOrWhiteSpace(day))
            return new ActionOutcome(false, Error: "worklog.report needs a 'day' (the submission day) in its payload");

        if (!TodoActionContext.TryGet(context, "target", out var target) ||
            string.IsNullOrWhiteSpace(target))
            return new ActionOutcome(false,
                Error: "worklog.report needs a 'target' (wiki | easystep) in its payload");

        target = target.Trim().ToLowerInvariant();

        if (string.Equals(target, "easystep", StringComparison.Ordinal))
        {
            _logger.LogInformation("worklog.report: target 'easystep' for {Day} — {Error}", day, EasyStepNotAvailableError);
            return new ActionOutcome(false, Error: EasyStepNotAvailableError);
        }

        if (!string.Equals(target, "wiki", StringComparison.Ordinal))
            return new ActionOutcome(false,
                Error: $"worklog.report got an unknown target '{target}' (expected one of: wiki, easystep)");

        if (!TodoActionContext.TryGet(context, "entries", out var entries) ||
            string.IsNullOrWhiteSpace(entries))
            return new ActionOutcome(false,
                Error: "worklog.report needs 'entries' (the day's worklog) in its payload");

        var title = TodoActionContext.TryGet(context, "title", out var rawTitle) &&
                    !string.IsNullOrWhiteSpace(rawTitle)
            ? rawTitle.Trim()
            : $"Worklog {day}";
        if (title.Length > WikiLimits.MaxTitleLength)
            return new ActionOutcome(false, Error: "wiki title exceeds the size limit");
        if (entries.Length > WikiLimits.MaxBodyLength)
            return new ActionOutcome(false, Error: "wiki body exceeds the size limit");

        // m3 (Wave-6 review): idempotency — a host kill between CreateAsync and the
        // outcome apply must not double-create the report on retry. The action id IS
        // the §6.10 idempotency key ("<requestId>/<actionId>", ActionProposal.Id):
        // stamp it into the provenance and RETURN an existing entry carrying exactly
        // that source_context instead of filing a second one.
        var sourceContext = $"worklog submission {day} ({proposal.Id})";
        var existing = (await _wiki.ListAsync(null, null, null, ct))
            .FirstOrDefault(e => string.Equals(e.SourceContext, sourceContext, StringComparison.Ordinal));
        if (existing is not null)
        {
            _logger.LogInformation(
                "worklog.report: entry {Id} already carries provenance '{Ctx}' — returning it (no duplicate)",
                existing.Id, sourceContext);
            return new ActionOutcome(true,
                ResultText: $"Wiki report created: {existing.Title} ({existing.Id})");
        }

        WikiEntry entry;
        try
        {
            entry = await _wiki.CreateAsync(
                new WikiCreateInput(
                    title,
                    entries,
                    ["worklog"],
                    WikiSource.Manual,
                    // Provenance (§6.7: accepted entries keep their source context) —
                    // the daily submission's day + the action id (the idempotency key).
                    sourceContext),
                ct);
        }
        catch (ArgumentException ex)
        {
            return new ActionOutcome(false, Error: ex.Message);
        }

        _logger.LogInformation("worklog.report: wiki entry {Id} created for {Day}", entry.Id, day);
        return new ActionOutcome(true,
            ResultText: $"Wiki report created: {entry.Title} ({entry.Id})");
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyContext =
        new Dictionary<string, string>(StringComparer.Ordinal);
}
