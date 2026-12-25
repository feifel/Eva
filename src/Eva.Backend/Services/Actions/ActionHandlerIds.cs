namespace Eva.Backend.Services.Actions;

/// <summary>
/// The v1 action-handler ids (§6.8). The registry is extensible;
/// <c>jira.create_issue</c> landed with Wave 7a (§14.1 row 7) and is registered here.
/// Proposals referencing unknown ids get a failed outcome, never an exception
/// (§6.8: "the registry is extensible").
///
/// The id set is STATIC on purpose: <see cref="TodoProposalService"/> validates LLM
/// proposals against it without a dependency on the registry instance (which would
/// form a DI cycle — the registry hosts <c>todo.create</c>, which proposes for new
/// todos). The registry's own resolution remains the authoritative check at attach
/// and execution time.
///
/// Wave 6 adds the two WorkLogSubmission handler ids (§16 row 1092):
/// <c>jira.tempo.submit</c> (REAL Tempo submission since Wave 7a) and
/// <c>worklog.report</c> (wiki target = real entry creation; easystep target = honest
/// stub). They join the known set so the skill contracts resolve
/// (<see cref="Services.Skills.SkillRecord.HasResolvableImplementation"/>) and the
/// executor can resolve them at run time.
/// </summary>
public static class ActionHandlerIds
{
    public const string TodoCreate = "todo.create";
    public const string TodoScheduleReminder = "todo.schedule_reminder";
    public const string WikiCreateEntry = "wiki.create_entry";
    public const string TextCopy = "text.copy";
    public const string UrlOpen = "url.open";
    public const string MailDraft = "mail.draft";
    public const string TeamsDraft = "teams.draft";

    /// <summary>Wave 6 (§16 WorkLogSubmission): Jira Tempo worklog submission — REAL
    /// Tempo submission since Wave 7a (§14.1 row 7): per-ticket worklogs, honest
    /// outcomes (not-configured / auth-failed / partial), idempotent via the action-id
    /// marker.</summary>
    public const string JiraTempoSubmit = "jira.tempo.submit";

    /// <summary>Wave 7a (§14.1 row 7, §6.8): create a JIRA issue (title/body/issuetype/
    /// labels, project override or config default). The program's first real
    /// extensibility proof pair — a new Jira task type runs with only config.json +
    /// skill files.</summary>
    public const string JiraCreateIssue = "jira.create_issue";

    /// <summary>Wave 6 (§16 WorkLogSubmission): the daily worklog report — target
    /// <c>wiki</c> creates a real wiki entry; target <c>easystep</c> is an honest stub
    /// until the EasyStep adapter lands.</summary>
    public const string WorkLogReport = "worklog.report";

    /// <summary>The registered set (validation for proposals + tests) — v1 plus the
    /// Wave-6 WorkLogSubmission pair plus the Wave-7a <c>jira.create_issue</c>.</summary>
    public static readonly IReadOnlyList<string> V1 =
        [TodoCreate, TodoScheduleReminder, WikiCreateEntry, TextCopy, UrlOpen, MailDraft, TeamsDraft,
         JiraTempoSubmit, WorkLogReport, JiraCreateIssue];

    public static bool IsKnown(string handlerId) =>
        V1.Contains(handlerId, StringComparer.OrdinalIgnoreCase);
}
