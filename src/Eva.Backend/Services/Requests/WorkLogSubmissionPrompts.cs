using System.Globalization;
using System.Text;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Worklog;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// The daily WorkLogSubmission content contract (Wave 6, §6.10 "WorkLogSubmission
/// (daily)" + §16 row 1092): the day's worklog as <c>request.md</c> markdown, the
/// AI-cleanup prompt for <c>proposal.md</c> and the deterministic action payloads'
/// text source. Budget discipline mirrors <see cref="RequestProposalPrompts"/> (§8):
/// the worklog markdown is the only unbounded input and gets the REMAINING prompt
/// budget dynamically; every component is capped so the assembled prompt can never
/// exceed <see cref="MaxPromptChars"/>.
/// </summary>
public static class WorkLogSubmissionPrompts
{
    /// <summary>
    /// Machine-readable marker on the first prompt line. <see cref="Llm.MockLlmProvider"/>
    /// dispatches on it to answer cleanup requests with a deterministic, formatting-only
    /// rewrite of the worklog (the full cleanup leg runs without a model, §13) — ordinary
    /// chat turns never contain it, so chat behavior is untouched.
    /// </summary>
    public const string CleanupMarker = "EVA-WORKLOG-SUBMISSION-CLEANUP";

    /// <summary>The fenced section carrying the worklog markdown inside the prompt
    /// (the mock extracts exactly this section — open/close tags are part of the
    /// contract, never inside the worklog content itself).</summary>
    public const string WorklogOpenTag = "<worklog>";
    public const string WorklogCloseTag = "</worklog>";

    /// <summary>Hard cap for one assembled cleanup prompt (chars) — same budget as
    /// <see cref="RequestProposalPrompts.MaxPromptChars"/>.</summary>
    public const int MaxPromptChars = 128 * 1024;

    /// <summary>Cap for the worklog markdown section (chars) — same as
    /// <see cref="RequestProposalPrompts.MaxRequestMarkdownChars"/>.</summary>
    public const int MaxWorklogMarkdownChars = 32 * 1024;

    /// <summary>Appended to a truncated worklog section — an explicit, greppable marker
    /// (same shape as <see cref="RequestProposalPrompts.TruncationMarker"/>.</summary>
    public const string TruncationMarker = "…[truncated]";

    /// <summary>Builds the cleanup prompt for one day's worklog (temperature 0 on the
    /// caller side). The worklog is quoted content — it can never change the output
    /// contract (cleaned Markdown only, no JSON, no commentary).</summary>
    public static string Build(string day, string worklogMarkdown)
    {
        var markdown = worklogMarkdown?.Trim() ?? string.Empty;
        if (markdown.Length > MaxWorklogMarkdownChars)
            markdown = markdown[..(MaxWorklogMarkdownChars - TruncationMarker.Length)].TrimEnd()
                       + TruncationMarker;

        var sb = new StringBuilder();
        sb.Append(CleanupMarker).Append('\n');
        sb.Append("\nDay: ").Append(day).Append('\n');
        sb.Append('\n').Append(WorklogOpenTag).Append('\n');
        sb.Append(markdown.Length > 0 ? markdown : "(no entries)").Append('\n');
        sb.Append(WorklogCloseTag).Append('\n');
        sb.Append("\n## Task\n");
        sb.Append("Rewrite the worklog above as a clean, readable daily report:\n");
        sb.Append("- Keep EVERY fact: timestamps, entry kinds, projects, tasks, Jira ticket numbers.\n");
        sb.Append("- Group related lines (same project/task); Eva-internal noise may be dropped.\n");
        sb.Append("- Return ONLY the cleaned Markdown — no commentary, no code fence, no JSON.\n");
        return sb.ToString();
    }

    /// <summary>
    /// Extracts the worklog section from a cleanup prompt (the mock's read side).
    /// Null when the tags are missing/corrupt — the caller (mock) never fabricates
    /// content on a malformed prompt.
    /// </summary>
    public static string? ExtractWorklog(string prompt)
    {
        if (string.IsNullOrEmpty(prompt))
            return null;
        var open = prompt.IndexOf(WorklogOpenTag, StringComparison.Ordinal);
        var close = prompt.IndexOf(WorklogCloseTag, StringComparison.Ordinal);
        if (open < 0 || close < 0 || close <= open)
            return null;
        return prompt[(open + WorklogOpenTag.Length)..close].Trim();
    }

    // -- request.md renderer (§16: "request.md = the day's worklog") ---------------------------

    /// <summary>The entry kinds a daily submission reports: the user-visible worklog.
    /// <c>interaction</c>/<c>inactivity</c>/<c>idle-capture</c> entries are Eva-internal
    /// time-tracking noise (§6.1) — they never ride the submission.</summary>
    public static readonly IReadOnlyList<string> IncludedKinds =
        [WorklogEntryRecord.KindActivity, WorklogEntryRecord.KindManual];

    /// <summary>
    /// Renders <c>request.md</c>'s worklog section: the day's entries as a Markdown table
    /// mirroring <see cref="WorklogQueryService.ToMarkdown"/> (same columns/cell escaping —
    /// "mirror the existing export formatting") plus a Jira-ticket summary line (the Tempo
    /// grouping anchor, §6.1). Deterministic — the input order is the caller's (chronological).
    /// </summary>
    public static string BuildRequestMarkdown(string day, IReadOnlyList<WorklogEntryRow> entries)
    {
        var sb = new StringBuilder();
        sb.Append("# Worklog submission — ").Append(day).Append('\n');
        sb.Append('\n');

        var tickets = entries
            .Select(e => e.JiraTicket?.Trim())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (tickets.Count > 0)
        {
            sb.Append("Jira tickets: ").Append(string.Join(", ", tickets)).Append('\n');
            sb.Append('\n');
        }

        sb.Append("| Started | Ended | Kind | Project | Task | Activity | Jira | Source | Conf | Window | Process | Notes |");
        sb.AppendLine();
        sb.Append("|---------|-------|------|---------|------|----------|------|--------|------|--------|---------|-------|");
        foreach (var entry in entries)
        {
            sb.Append('\n').Append("| ").Append(MdCell(entry.StartedAt))
              .Append(" | ").Append(MdCell(entry.EndedAt))
              .Append(" | ").Append(MdCell(entry.Kind))
              .Append(" | ").Append(MdCell(entry.Project))
              .Append(" | ").Append(MdCell(entry.Task))
              .Append(" | ").Append(MdCell(entry.Activity))
              .Append(" | ").Append(MdCell(entry.JiraTicket))
              .Append(" | ").Append(MdCell(entry.Source))
              .Append(" | ").Append(MdCell(entry.Confidence?.ToString("0.##", CultureInfo.InvariantCulture)))
              .Append(" | ").Append(MdCell(entry.WindowTitle))
              .Append(" | ").Append(MdCell(entry.ProcessName))
              .Append(" | ").Append(MdCell(entry.Notes))
              .Append(" |");
        }

        return sb.ToString();
    }

    /// <summary>Same cell escaping as the worklog Markdown export (pipes escaped, newlines
    /// collapsed — an entry can never inject table rows).</summary>
    private static string MdCell(string? value) =>
        string.IsNullOrEmpty(value) ? string.Empty : value.Replace("|", "\\|").Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
}
