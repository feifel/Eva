namespace Eva.Backend.Services.Actions;

/// <summary>
/// The v1 action-handler ids (§6.8). The registry is extensible;
/// <c>jira.create_issue</c> lands with the JIRA phase and is NOT
/// registered here — proposals referencing them get a failed outcome, never an
/// exception (§6.8: "the registry is extensible").
///
/// The id set is STATIC on purpose: <see cref="TodoProposalService"/> validates LLM
/// proposals against it without a dependency on the registry instance (which would
/// form a DI cycle — the registry hosts <c>todo.create</c>, which proposes for new
/// todos). The registry's own resolution remains the authoritative check at attach
/// and execution time.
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

    /// <summary>The v1 registered set (validation for proposals + tests).</summary>
    public static readonly IReadOnlyList<string> V1 =
        [TodoCreate, TodoScheduleReminder, WikiCreateEntry, TextCopy, UrlOpen, MailDraft, TeamsDraft];

    public static bool IsKnown(string handlerId) =>
        V1.Contains(handlerId, StringComparer.OrdinalIgnoreCase);
}
