namespace Eva.Backend.Api;

// (Wave 2b: RecordingToggleDto is REMOVED — the POST /api/state/recording/screen
// toggle route is retired; the worklog pipeline is interim always-on, §5.4.)

/// <summary>One worklog entry (cache row projection; consumed by the Work Log tab).
/// Wave 3a (CR 2026-12-25): <c>kind</c> (§6.1 entry kind — legacy entries read as
/// "activity"), <c>jiraTicket</c> (the optional Tempo anchor, §6.1) and
/// <c>capturePath</c> (the OUTSIDE-the-vault idle-capture PNG reference, §6.1) joined
/// the surface.</summary>
public sealed record WorklogEntryDto(
    string Id,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    string? Project,
    string? Task,
    string? Activity,
    string Source,
    string? WindowTitle,
    string? ProcessName,
    double? Confidence,
    string? Notes,
    string Kind,
    string? JiraTicket,
    string? CapturePath);

/// <summary>A derived task span (§5.4: consecutive entries with the same project+task).</summary>
public sealed record WorklogSpanDto(
    string? Project,
    string? Task,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    int EntryCount,
    IReadOnlyList<string> EntryIds);

/// <summary>One day's entries (grouped by the UTC date of the entry start).</summary>
public sealed record WorklogDayGroupDto(string Date, IReadOnlyList<WorklogEntryDto> Entries);

/// <summary>
/// GET /api/worklog response — entries day-grouped (§5.5 tab 2) plus the spans derived
/// at read time over the WHOLE requested range (a task spanning midnight stays one span).
/// </summary>
public sealed record WorklogListDto(
    IReadOnlyList<WorklogDayGroupDto> Days,
    IReadOnlyList<WorklogSpanDto> Spans);

/// <summary>One segment/break on the timeline (§5.4).</summary>
public sealed record WorklogSegmentDto(
    string Id,
    string Kind,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    string Trigger);

/// <summary>GET /api/worklog/segments response.</summary>
public sealed record WorklogSegmentsDto(IReadOnlyList<WorklogSegmentDto> Segments);

/// <summary>
/// PATCH /api/worklog/{id} — user review/edit. Only non-null fields change; everything
/// else (id, timestamps, source, window/process, confidence, kind — Eva-owned, §6.7) is
/// preserved. `activity` must be one of the seven §6.1 values when provided;
/// `jiraTicket` (Wave 3a, §6.1) is validated by <see cref="WorklogTicketValidation"/>
/// (trimmed Jira-key shape, ≤ <see cref="MaxJiraTicketLength"/> chars — garbage → 400;
/// empty/whitespace clears the field).
/// </summary>
public sealed record WorklogEntryPatchDto(
    string? Project = null,
    string? Task = null,
    string? Activity = null,
    string? Notes = null,
    string? JiraTicket = null)
{
    /// <summary>
    /// Max characters per user-owned text field (review m4). Every span extension
    /// re-serializes and rewrites the whole daily JSONL (§6.7), so a multi-MB field
    /// would degrade the 60 s tick loop — over-limit requests are rejected with 400.
    /// </summary>
    public const int MaxFieldLength = 8 * 1024;

    /// <summary>Max characters of a Jira ticket number (§6.1 — "sane cap", CR Wave 3a).
    /// Jira keys are short (<c>PROJ-123</c>); 32 leaves room for nested keys while
    /// keeping the JSONL line compact.</summary>
    public const int MaxJiraTicketLength = 32;
}

/// <summary>
/// Jira-ticket validation shared by PATCH /api/worklog/{id} and POST /api/worklog
/// (§6.1 — the Tempo worklog-submission anchor). The shape is a Jira issue key:
/// a letter-leading alphanumeric token with optional dash-suffixed segments
/// (<c>PROJ-123</c>, <c>proj-42</c>, <c>TEAM-123-2</c>). Anything else (empty after
/// trimming counts as "clear", not garbage) is rejected with 400 — the field must
/// never carry arbitrary text into the export or the Wave-6 Tempo submission.
/// </summary>
public static class WorklogTicketValidation
{
    private static readonly System.Text.RegularExpressions.Regex Pattern = new(
        "^[A-Za-z][A-Za-z0-9]*(-[A-Za-z0-9]+)*$",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Normalizes + validates a raw ticket value: null → null (no change),
    /// empty/whitespace → null (the UI's "clear" request), otherwise trimmed and
    /// shape-validated. Throws <see cref="ArgumentException"/> (→ HTTP 400) on
    /// over-limit or malformed values.
    /// </summary>
    public static string? Normalize(string? value)
    {
        if (value is null)
            return null;

        var trimmed = value.Trim();
        if (trimmed.Length == 0)
            return null; // explicit clear

        if (trimmed.Length > WorklogEntryPatchDto.MaxJiraTicketLength)
            throw new ArgumentException(
                $"jiraTicket must be at most {WorklogEntryPatchDto.MaxJiraTicketLength} characters");
        if (!Pattern.IsMatch(trimmed))
            throw new ArgumentException(
                "jiraTicket must look like a Jira issue key (e.g. PROJ-123)");
        return trimmed;
    }
}

/// <summary>
/// POST /api/worklog — manual entry ("Add to worklog", §5.2/§6.1 Wave 3a): a
/// user-written entry of kind <c>manual</c>. Text is required (the entry's content);
/// jiraTicket optional (same validation as the PATCH surface). The project is NOT
/// inferred — the user writes the entry about whatever they were doing; the foreground
/// rule-engine match stays out of it (the widget's "Add to worklog" fires while the
/// user is in Eva itself).
/// </summary>
public sealed record WorklogEntryCreateDto(
    string Text,
    string? JiraTicket = null);

/// <summary>POST /api/worklog/sync response — the batched-commit outcome (§6.7).</summary>
public sealed record WorklogSyncDto(bool Committed, string? Commit);

/// <summary>
/// Worklog degraded-state visibility (§6.2) — part of GET /api/state so the UI can show
/// WHY automatic stage 1 is skipped (e.g. "X11 XGetImage unavailable" on this dev box).
/// </summary>
public sealed record WorklogEnvironmentDto(
    bool CaptureAvailable,
    string? Reason,
    string SessionType);
