using System.Text.Json;
using System.Text.Json.Serialization;
using Eva.Backend.Services.Storage;

namespace Eva.Backend.Services.Worklog;

/// <summary>
/// One durable worklog entry — the JSONL line written to <c>worklog/YYYY-MM-DD.jsonl</c>
/// (§6.7: append-oriented JSONL, one file per day). Snake_case property names match the
/// <see cref="Storage.Vault.VaultCacheBuilder"/> import keys (started_at, window_title,
/// …); null fields are omitted so lines stay compact. Persisted per §6.1: timestamp,
/// window title, process name, classification result, confidence — NEVER snapshot bytes.
///
/// Field ownership (§6.7 user-owned vs Eva-owned):
/// <list type="bullet">
///   <item>User-owned (PATCH may change): <see cref="Project"/>, <see cref="Task"/>,
///     <see cref="Activity"/>, <see cref="Notes"/>).</item>
///   <item>Eva-owned (never edited by users): id, started_at, ended_at, source,
///     window_title, process_name, confidence.</item>
/// </list>
/// </summary>
public sealed record WorklogEntryRecord
{
    public const string SourceStage0 = "stage0";
    public const string SourceStage1 = "stage1";

    // -- §6.1 entry kinds (Wave 3a, CR 2026-12-25 — interaction-based time tracking) ----
    /// <summary>Every user interaction with Eva (§6.1: prompt sent, action approved,
    /// todo/wiki/worklog edit, capture, settings change …).</summary>
    public const string KindInteraction = "interaction";
    /// <summary>A system-idle period (started_at → ended_at, §6.1).</summary>
    public const string KindInactivity = "inactivity";
    /// <summary>Active-at-OS but idle-in-app capture entry (§6.1, 10-minute rule).</summary>
    public const string KindIdleCapture = "idle-capture";
    /// <summary>User-written entry ("Add to worklog", §5.2).</summary>
    public const string KindManual = "manual";
    /// <summary>The always-on stage-0/stage-1 tick entries — the context backbone.
    /// LEGACY entries (vault lines without a <c>kind</c>) read as this kind: the
    /// tolerant parser defaults to it and no vault rewrite migrates old lines.</summary>
    public const string KindActivity = "activity";

    /// <summary>The complete §6.1 kind vocabulary (API validation + tolerant reads).</summary>
    public static readonly IReadOnlyList<string> AllKinds =
        [KindInteraction, KindInactivity, KindIdleCapture, KindManual, KindActivity];

    /// <summary>Tolerant kind resolution: null/unknown → <see cref="KindActivity"/>
    /// (legacy lines carry no kind — §6.1/§16: read-time default, no migration).</summary>
    public static string NormalizeKind(string? kind) =>
        kind is not null && AllKinds.Contains(kind, StringComparer.Ordinal)
            ? kind
            : KindActivity;

    public required string Id { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; set; }
    public string? Project { get; set; }
    public string? Task { get; set; }
    public string? Activity { get; set; }
    public required string Source { get; init; }
    public string? WindowTitle { get; set; }
    public string? ProcessName { get; set; }
    public double? Confidence { get; set; }
    public string? Notes { get; set; }

    /// <summary>The §6.1 entry kind. Defaults to <see cref="KindActivity"/> so legacy
    /// JSONL lines (no <c>kind</c> key) deserialize without a vault rewrite.</summary>
    public string Kind { get; set; } = KindActivity;

    /// <summary>Optional Jira ticket number (§6.1 — the Tempo worklog-submission anchor).
    /// User-owned: trimmed, ≤ 32 characters (WorklogEntryPatchDto.MaxJiraTicketLength),
    /// Jira-key shaped — the API rejects garbage with 400.</summary>
    public string? JiraTicket { get; set; }

    /// <summary>Relative path (under the Eva DATA directory, OUTSIDE the vault — never
    /// committed to Git) of an idle-capture screenshot, §6.1 5-day retention. Null for
    /// every entry except <see cref="KindIdleCapture"/> (and only when a capture
    /// succeeded; degraded boxes file metadata-only entries).</summary>
    public string? CapturePath { get; set; }

    /// <summary>The vault-relative path of this entry's daily JSONL file (UTC date).
    /// Computed — never serialized into the JSONL line.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string VaultRelativePath => WorklogVaultService.EntryFilePath(StartedAt);

    /// <summary>Cache-row projection (worklog_entries table, §6.7).</summary>
    public WorklogEntryRow ToRow() => new(
        Id,
        StartedAt.ToString("O"),
        EndedAt?.ToString("O"),
        Project,
        Task,
        Activity,
        Source,
        WindowTitle,
        ProcessName,
        Confidence,
        Notes,
        ExportedJiraId: null,
        ExportedWikiPath: null,
        Kind,
        JiraTicket,
        CapturePath);
}

/// <summary>
/// One durable segment/break — the JSONL line written to
/// <c>worklog/segments-YYYY-MM-DD.jsonl</c>. Segments are Eva-generated durable records
/// (§6.7: the cache "must not contain the only copy of a record"), opened/closed by the
/// recording toggle (§5.4): kind work = recording ON span, kind break = OFF span.
/// </summary>
public sealed record WorklogSegmentRecord
{
    public const string KindWork = "work";
    public const string KindBreak = "break";
    public const string TriggerToggle = "toggle";
    public const string TriggerIdleSuggestion = "idle-suggestion";

    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; set; }
    public required string Trigger { get; init; }

    /// <summary>The vault-relative path of this segment's daily JSONL file (UTC date).
    /// Computed — never serialized into the JSONL line.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string VaultRelativePath => WorklogVaultService.SegmentFilePath(StartedAt);
}

/// <summary>JSONL serialization shared by entries and segments (snake_case, nulls omitted).</summary>
public static class WorklogJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Parses one JSONL line into an entry (null when the line is unusable).</summary>
    public static WorklogEntryRecord? ParseEntry(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;
        try
        {
            return JsonSerializer.Deserialize<WorklogEntryRecord>(line, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Parses one JSONL line into a segment (null when the line is unusable).</summary>
    public static WorklogSegmentRecord? ParseSegment(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;
        try
        {
            return JsonSerializer.Deserialize<WorklogSegmentRecord>(line, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
