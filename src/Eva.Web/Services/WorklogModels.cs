namespace Eva.Web.Services;

// Contract mirrors of the Phase-4 worklog REST API (Unit 1 backend) — Eva.Web consumes
// exactly the same surface as the Avalonia widget, so the Work Log tab and any future
// surface cannot drift. Kept as local records on purpose: Eva.Web must not reference
// Eva.Backend.

/// <summary>
/// One worklog entry (§5.5 tab 2). Eva-owned fields (source, confidence, timestamps,
/// window/process, kind) are read-only in the UI; project/task/activity/notes and the
/// optional Jira ticket are the user-owned partition (§6.7) editable via PATCH.
/// Wave 3a (CR 2026-12-25): <c>kind</c> (§6.1 entry kind — legacy entries read as
/// "activity"), <c>jiraTicket</c> (the optional Tempo anchor, §6.1) and
/// <c>capturePath</c> (the OUTSIDE-the-vault idle-capture PNG reference, §6.1) joined
/// the surface — mirrors of the Eva.Backend.Api records of the same names.
/// </summary>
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

/// <summary>GET /api/worklog — day-grouped entries plus read-time derived spans.</summary>
public sealed record WorklogListDto(
    IReadOnlyList<WorklogDayGroupDto> Days,
    IReadOnlyList<WorklogSpanDto> Spans);

/// <summary>One work/break segment on the timeline (§5.4).</summary>
public sealed record WorklogSegmentDto(
    string Id,
    string Kind,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    string Trigger);

/// <summary>GET /api/worklog/segments.</summary>
public sealed record WorklogSegmentsDto(IReadOnlyList<WorklogSegmentDto> Segments);

/// <summary>
/// PATCH /api/worklog/{id} — user review/edit. Only non-null fields change; everything
/// else is preserved server-side. <c>activity</c> must be one of the seven §6.1 values.
/// An empty string clears a field (null would keep the old value server-side).
/// Wave 3a: <c>jiraTicket</c> — trimmed Jira-key shape, ≤ 32 chars (garbage → 400;
/// empty/whitespace clears); <c>kind</c> is Eva-owned and NOT patchable.
/// </summary>
public sealed record WorklogEntryPatchDto(
    string? Project = null,
    string? Task = null,
    string? Activity = null,
    string? Notes = null,
    string? JiraTicket = null);

/// <summary>
/// POST /api/worklog — manual entry (§6.1 "Add to worklog", Wave 3a): a user-written
/// entry of kind <c>manual</c>. Text required (≤ 8 KB), jiraTicket optional with the
/// same validation as the PATCH surface.
/// </summary>
public sealed record WorklogEntryCreateDto(
    string Text,
    string? JiraTicket = null);

/// <summary>POST /api/worklog/sync — the batched vault-commit outcome (§6.7).</summary>
public sealed record WorklogSyncDto(bool Committed, string? Commit);

/// <summary>
/// Worklog degraded-state visibility (§6.2) — part of GET /api/state, so the Work Log
/// tab can show WHY automatic capture is skipped (e.g. "X11 XGetImage unavailable").
/// </summary>
public sealed record WorklogEnvironmentDto(
    bool CaptureAvailable,
    string? Reason,
    string SessionType);

/// <summary>Recording toggles (§5.4) — returned by POST /api/state/recording/screen.</summary>
public sealed record WebRecordingStatusDto(bool ScreenRecording, bool AudioRecording);

/// <summary>
/// Minimal GET /api/state projection for the Work Log / TODO tabs — the recording chip,
/// the §6.2 degraded-state block and the §5.4 Audio→TODO block are consumed here
/// (counters/templates are other surfaces' business; unknown JSON fields are ignored by
/// the deserializer). <see cref="AudioTodo"/> is nullable with a default so panels built
/// against an older backend snapshot keep deserializing (the chip simply stays hidden).
/// </summary>
public sealed record WebStateDto(
    string Version,
    WebRecordingStatusDto Recording,
    WorklogEnvironmentDto Worklog,
    AudioTodoDto? AudioTodo = null);
