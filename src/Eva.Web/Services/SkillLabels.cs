namespace Eva.Web.Services;

/// <summary>
/// Localized labels for the v1 skill ids (§6.8 handler registry = the skill
/// <c>implementedBy</c> targets). Shared by the Requests tab (Tab 5) and the TODO
/// pipeline band so a skill reads the same everywhere. Unknown / future skills
/// (e.g. Phase-11 <c>jira.*</c>) and the <c>NoAction</c> sentinel fall back to a
/// neutral label or the raw id — never a blank.
/// </summary>
public static class SkillLabels
{
    /// <summary>§6.8 handler registry → localized label; unknown handlers show their id.</summary>
    public static string ForSkill(string skill) => skill switch
    {
        "text.copy" => Strings.Get("todo.actionTextCopy"),
        "todo.schedule_reminder" => Strings.Get("todo.actionScheduleReminder"),
        "todo.create" => Strings.Get("todo.actionTodoCreate"),
        "wiki.create_entry" => Strings.Get("todo.actionWikiCreateEntry"),
        "url.open" => Strings.Get("todo.actionUrlOpen"),
        "mail.draft" => Strings.Get("todo.actionMailDraft"),
        "teams.draft" => Strings.Get("todo.actionTeamsDraft"),
        "NoAction" => Strings.Get("request.skillNoAction"),
        _ => skill, // unknown wire value — show it verbatim rather than blank
    };
}
