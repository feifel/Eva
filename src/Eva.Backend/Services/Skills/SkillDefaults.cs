using Eva.Backend.Services.Actions;

namespace Eva.Backend.Services.Skills;

/// <summary>
/// The v1 skill contracts (§6.8 handler table = the v1 skill implementations, §6.10:
/// "existing handlers migrate 1:1 as v1 skills") + the Wave-6 WorkLogSubmission/
/// ToBeDocumented contracts (§16 row 1092: "action-01 = Jira Tempo submission,
/// action-02 = EasyStep or Wiki report"; the ToBeDocumented manual-intake skill).
/// Seeded into the vault at startup — missing defaults are REPAIRED into a non-empty
/// skills/ folder (the vault is the source of truth — existing skill folders are
/// user-owned and NEVER touched).
///
/// <c>implementedBy</c> is EXACTLY the registered <see cref="ActionHandlerIds"/> value
/// (the handlers stay the executor's resolution target — skills are the contract
/// around them, not a second implementation layer); <c>NoAction</c> carries the
/// "none" sentinel because there is nothing to execute.
/// </summary>
public static class SkillDefaults
{
    public static IReadOnlyList<SkillRecord> All { get; } =
    [
        new(
            Name: "todo.create",
            Purpose: "Create a todo (optionally with body, project and due date).",
            WhenToUse: "The request implies follow-up work the user should keep as a todo.",
            TaskTypes: [SkillRecord.AllTaskTypesMarker],
            ImplementedBy: ActionHandlerIds.TodoCreate,
            InputContract: "YAML payload with: title (required), body, project, due (ISO-8601 date, optional).",
            ValidationRules: "title must not be empty; due, when present, must be a valid ISO-8601 date.",
            Safety: "Creates a NEW todo only — never modifies, completes or deletes an existing one.",
            Fields:
            [
                new("title", "Title", "text", Required: true, MaxLength: 2048,
                    Hint: "One-line todo title."),
                new("body", "Body", "textarea",
                    Hint: "Optional details."),
                new("project", "Project", "text", MaxLength: 1024,
                    Hint: "Optional project filter name."),
                new("due", "Due", "date",
                    Hint: "Optional ISO-8601 date (yyyy-MM-dd)."),
            ]),

        new(
            Name: "todo.schedule_reminder",
            Purpose: "Set a reminder for a todo (the scheduler notifies at 09:00 UTC on the due date).",
            WhenToUse: "The request needs a timed reminder attached to a todo.",
            TaskTypes: [SkillRecord.AllTaskTypesMarker],
            ImplementedBy: ActionHandlerIds.TodoScheduleReminder,
            InputContract: "YAML payload with: title (required), dueAt (ISO-8601 timestamp, required).",
            ValidationRules: "dueAt is required and must parse as an ISO-8601 timestamp; title must not be empty.",
            Safety: "Reminders only notify — they never auto-complete a todo or send anything externally.",
            Fields:
            [
                new("title", "Title", "text", Required: true,
                    Hint: "The todo the reminder is attached to."),
                new("dueAt", "Due at", "datetime", Required: true,
                    Hint: "ISO-8601 timestamp — the scheduler notifies at 09:00 UTC on that date."),
            ]),

        new(
            Name: "wiki.create_entry",
            Purpose: "Create a pending Wiki inbox proposal from proposal text.",
            WhenToUse: "The request produces knowledge worth keeping searchable (a decision, a how-to, a note).",
            TaskTypes: [SkillRecord.AllTaskTypesMarker],
            ImplementedBy: ActionHandlerIds.WikiCreateEntry,
            InputContract: "YAML payload with: title (required), body (markdown, required), tags (optional, comma-separated).",
            ValidationRules: "title and body must not be empty.",
            Safety: "Writes to the wiki INBOX only — the entry stays unaccepted until the user approves it.",
            Fields:
            [
                new("title", "Title", "text", Required: true),
                new("body", "Body", "markdown", Required: true,
                    Hint: "Markdown — the entry content."),
                new("tags", "Tags", "text",
                    Hint: "Optional comma-separated tags."),
            ]),

        new(
            Name: "text.copy",
            Purpose: "Put result text on the clipboard.",
            WhenToUse: "The user needs the request's result text to paste it somewhere else.",
            TaskTypes: [SkillRecord.AllTaskTypesMarker],
            ImplementedBy: ActionHandlerIds.TextCopy,
            InputContract: "YAML payload with: text (required).",
            ValidationRules: "text must not be empty.",
            Safety: "Clipboard only — no network access, no file writes.",
            Fields:
            [
                new("text", "Text", "textarea", Required: true,
                    Hint: "The text placed on the clipboard."),
            ]),

        new(
            Name: "url.open",
            Purpose: "Open a URL in the default browser/handler.",
            WhenToUse: "The request points at a link the user should open.",
            TaskTypes: [SkillRecord.AllTaskTypesMarker],
            ImplementedBy: ActionHandlerIds.UrlOpen,
            InputContract: "YAML payload with: url (required, http/https).",
            ValidationRules: "url must start with http:// or https:// and must not embed credentials.",
            Safety: "http/https URLs only — never file:// paths or executables; the user confirms in the UI.",
            Fields:
            [
                new("url", "URL", "url", Required: true,
                    Hint: "http(s) URL — never file:// paths."),
            ]),

        new(
            Name: "mail.draft",
            Purpose: "Save an e-mail draft via Microsoft Graph (Eva has no send call — the user sends).",
            WhenToUse: "The request is an e-mail that needs a reply or a follow-up draft.",
            TaskTypes: [SkillRecord.AllTaskTypesMarker],
            ImplementedBy: ActionHandlerIds.MailDraft,
            InputContract: "YAML payload with: to (required), subject (required), body (required).",
            ValidationRules: "to must be a valid e-mail address; subject and body must not be empty.",
            Safety: "Drafts only — never send. Never propose mailing an external domain without an explicit approval flag (Agents.md).",
            Fields:
            [
                new("to", "To", "email", Required: true),
                new("subject", "Subject", "text", Required: true),
                new("body", "Body", "markdown", Required: true,
                    Hint: "Markdown — the draft content."),
            ]),

        new(
            Name: "teams.draft",
            Purpose: "Open a Teams chat deep link with the text prefilled (the user sends it).",
            WhenToUse: "The request is a Teams conversation the user should answer.",
            TaskTypes: [SkillRecord.AllTaskTypesMarker],
            ImplementedBy: ActionHandlerIds.TeamsDraft,
            InputContract: "YAML payload with: to (required), text (required, max 1000 characters).",
            ValidationRules: "to must not be empty; text must not be empty and must stay within 1000 characters.",
            Safety: "Deep link only — Eva never posts a message; the text rides in the URL (visible in browser history), so keep it free of secrets.",
            Fields:
            [
                new("to", "To", "text", Required: true,
                    Hint: "Teams recipient (name or chat id)."),
                new("text", "Text", "textarea", Required: true, MaxLength: 1000,
                    Hint: "Prefilled message text (max 1000 characters)."),
            ]),

        new(
            Name: "jira.tempo.submit",
            Purpose: "Submit a day's worklog entries to Jira Tempo, grouped per Jira ticket number.",
            WhenToUse: "The request is a daily worklog submission (WorkLogSubmission) whose entries carry Jira ticket numbers.",
            TaskTypes: ["WorkLogSubmission"],
            ImplementedBy: ActionHandlerIds.JiraTempoSubmit,
            InputContract: "YAML payload with: day (required, yyyy-MM-dd), groups (required — per-ticket submission JSON [{ticket, entries:[{startedAt, endedAt, seconds}]}], the authoritative submission input), entries (optional, human-readable audit trail), tickets (optional, comma-joined), unticketed (optional count).",
            ValidationRules: "day and groups must not be empty; groups must parse as a JSON array of ticket groups; entries is optional (audit trail only); zero-duration tickets are skipped honestly (named in the outcome).",
            Safety: "REAL Tempo submission since Wave 7a: one worklog per ticket with summed duration; idempotent via the action-id marker (a re-run detects it and skips). Jira credentials resolve through ISecretStore, never the config (§6.9); not-configured/auth-failed books a FAILED outcome naming what is missing — never a fake success.",
            Fields:
            [
                new("day", "Day", "date", Required: true,
                    Hint: "ISO-8601 date (yyyy-MM-dd) of the worklog."),
                new("groups", "Groups", "json", Required: true,
                    Hint: "Per-ticket submission JSON: [{ticket, entries:[{startedAt, endedAt, seconds}]}]."),
                new("entries", "Entries", "textarea",
                    Hint: "Optional human-readable audit trail."),
                new("tickets", "Tickets", "text",
                    Hint: "Optional comma-joined ticket numbers."),
                new("unticketed", "Unticketed", "number",
                    Hint: "Optional count of unticketed entries."),
            ]),

        new(
            Name: "jira.create_issue",
            Purpose: "Create a JIRA issue (title, body, type, labels, project).",
            WhenToUse: "The request implies a bug/task/epic that belongs in JIRA as a tracked issue.",
            TaskTypes: [SkillRecord.AllTaskTypesMarker],
            ImplementedBy: ActionHandlerIds.JiraCreateIssue,
            InputContract: "YAML payload with: title (required), body (optional), issuetype (optional, default Task), labels (optional, comma-separated), project (optional override — the jira:defaultProject config default applies).",
            ValidationRules: "title must not be empty (capped at 255 chars); a project must resolve (payload override or config default).",
            Safety: "Creates a REAL JIRA issue — the user reviews the proposal in Tab 5 before execution; credentials resolve through ISecretStore, never the config (§6.9); not-configured/auth-failed books a FAILED outcome, never a fake success. The issue description carries the eva-action:<requestId>/<actionId> marker, so an executor-retry duplicate is findable and mergeable by hand (documented double-create window — a create whose response was lost can create twice on retry).",
            Fields:
            [
                new("title", "Title", "text", Required: true, MaxLength: 255),
                new("body", "Body", "markdown",
                    Hint: "Markdown — the issue description."),
                new("issuetype", "Issue type", "text",
                    Hint: "Optional (default Task)."),
                new("labels", "Labels", "text",
                    Hint: "Optional comma-separated labels."),
                new("project", "Project", "text",
                    Hint: "Optional project override — the jira:defaultProject config applies."),
            ]),

        new(
            Name: "worklog.report",
            Purpose: "Create the daily worklog report in the configured target (a Wiki entry, or EasyStep once its adapter lands).",
            WhenToUse: "The request is a daily worklog submission (WorkLogSubmission) that needs a report artifact.",
            TaskTypes: ["WorkLogSubmission"],
            ImplementedBy: ActionHandlerIds.WorkLogReport,
            InputContract: "YAML payload with: day (required), target (required, wiki | easystep), title (optional), entries (required, the worklog markdown).",
            ValidationRules: "day, target and entries must not be empty; target must be one of wiki, easystep.",
            Safety: "Target wiki writes an ACCEPTED wiki entry (the request approval IS the review gate — no second inbox gate, lead decision 10D-2a-1). Target easystep is an honest stub (failed outcome) until the adapter lands — never a fake success.",
            Fields:
            [
                new("day", "Day", "date", Required: true,
                    Hint: "ISO-8601 date (yyyy-MM-dd) of the worklog."),
                new("target", "Target", "text", Required: true,
                    Allowed: ["wiki", "easystep"],
                    Hint: "Where the report lands (easystep is an honest stub until its adapter lands)."),
                new("title", "Title", "text",
                    Hint: "Optional report title."),
                new("entries", "Entries", "markdown", Required: true,
                    Hint: "Markdown — the worklog content."),
            ]),

        new(
            Name: "todo.document",
            Purpose: "Create a todo whose task is documenting the requested topic.",
            WhenToUse: "The request is a topic that still needs documentation (ToBeDocumented manual intake).",
            TaskTypes: ["ToBeDocumented"],
            ImplementedBy: ActionHandlerIds.TodoCreate,
            InputContract: "YAML payload with: title (required, the topic to document), body (optional notes).",
            ValidationRules: "title must not be empty.",
            Safety: "Creates a NEW todo only — never modifies, completes or deletes an existing one.",
            Fields:
            [
                new("title", "Topic", "text", Required: true,
                    Hint: "The topic that needs documentation."),
                new("body", "Notes", "textarea",
                    Hint: "Optional notes."),
            ]),

        new(
            Name: SkillRecord.NoActionName,
            Purpose: "Explicitly do nothing — the proposal option when no skill fits.",
            WhenToUse: "No discovered skill applies to the request, or the request needs no action at all.",
            TaskTypes: [SkillRecord.AllTaskTypesMarker],
            ImplementedBy: SkillRecord.NoActionImplementedBy,
            InputContract: "No payload — the skill carries the proposal only.",
            ValidationRules: "None.",
            Safety: "No side effects by definition — prefer this skill when unsure (Agents.md).",
            Fields: []), // explicit "no fields" schema (Wave 12)
    ];
}

/// <summary>
/// The default <c>Agents.md</c> (vault root, §6.10/SPECS2 §6.1): the global LLM policy —
/// persona, the proposal output contract, general safety rules and the skill-discovery
/// pointer. Policy only, NEVER a skill catalog (the what/when of each skill lives in its
/// Skill.md — a single source of truth that cannot drift). Loaded into every proposal
/// prompt; seeded when the file is missing.
/// </summary>
public static class AgentsMdDefaults
{
    public const string FileName = "Agents.md";

    public static string Content => """
# Eva — Global Agent Policy (Agents.md)

You are Eva's in-process action proposer. You turn ONE incoming request into a small
set of concrete, reviewable actions. This file is your policy; the skills available to
you are discovered at runtime from the `skills/` folder — this file never enumerates
them (single source of truth that cannot drift).

## Persona & rules
- Act as a careful assistant for a knowledge worker: be concrete, never invent facts.
- Language: answer in the language of the request (English by default).
- Privacy (SPECS §6.1): never ask for, echo or embed screen captures, microphone audio
  or credentials in a proposal.

## Proposal output contract
- Return ONLY one JSON object — no commentary, no code fence:
  {"actions":[{"skill":"<name>","summary":"<one line>","payload":"<optional YAML text>"}]}
- At least one action; use the `NoAction` skill when nothing fits.
- `skill` must be the exact name of a discovered skill for this task type.
- `summary` is a short imperative sentence; `payload` follows the skill's Input contract
  (YAML text, empty when the skill needs no payload).

## Safety
- Prefer `NoAction` when unsure — a wrong action is worse than no action.
- Never propose sending anything automatically (mail and Teams are drafts/links only).
- Never propose actions that need credentials, delete data, or touch external domains
  without an explicit user approval flag.
- LLM output is untrusted: every proposal is validated against the skill contracts
  before it is persisted, and a human approves it before execution.

## Skill discovery
- Available skills are discovered from the `skills/` folder at runtime — see each
  skill's `Skill.md` (purpose, whenToUse, Input contract, Validation rules, Safety).
  Adding a skill = adding a folder; this file never changes.
""";
}
