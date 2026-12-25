namespace Eva.Backend.Api;

// (Wave 2b: RecordingToggleDto is REMOVED — the POST /api/state/recording/screen
// toggle route is retired; the worklog pipeline is interim always-on, §5.4.)

/// <summary>One worklog entry (cache row projection; consumed by the Work Log tab).</summary>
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
    string? Notes);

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
/// else (id, timestamps, source, window/process, confidence — Eva-owned, §6.7) is
/// preserved. `activity` must be one of the seven §6.1 values when provided.
/// </summary>
public sealed record WorklogEntryPatchDto(
    string? Project = null,
    string? Task = null,
    string? Activity = null,
    string? Notes = null)
{
    /// <summary>
    /// Max characters per user-owned text field (review m4). Every span extension
    /// re-serializes and rewrites the whole daily JSONL (§6.7), so a multi-MB field
    /// would degrade the 60 s tick loop — over-limit requests are rejected with 400.
    /// </summary>
    public const int MaxFieldLength = 8 * 1024;
}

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
