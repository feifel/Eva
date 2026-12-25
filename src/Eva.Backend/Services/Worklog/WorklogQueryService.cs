using System.Globalization;
using System.Text;
using Eva.Backend.Services.Storage;

namespace Eva.Backend.Services.Worklog;

/// <summary>One derived task span (§5.4): consecutive entries with the same project+task.</summary>
/// <param name="Project">Group key (nullable).</param>
/// <param name="Task">Group key (nullable).</param>
/// <param name="StartedAt">First entry's start.</param>
/// <param name="EndedAt">Last entry's end (null while the span is still open).</param>
/// <param name="EntryCount">Number of entries in the span.</param>
/// <param name="EntryIds">Entry ids, chronological.</param>
public sealed record WorklogSpan(
    string? Project,
    string? Task,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    int EntryCount,
    IReadOnlyList<string> EntryIds);

/// <summary>
/// Read/export surface of the Work Log APIs (§5.5 tab 2): range-filtered entries with
/// read-time derived task spans (§5.4: "consecutive entries with the same task group
/// into a task span — derive it at read time, no extra writes"), the segment/break
/// timeline and Markdown/CSV export. User review/edit (PATCH) lives in
/// <see cref="WorklogSessionService.EditEntryAsync"/> — it runs under the session gate
/// so a tick can never race a vault write against the edit (review M1).
/// </summary>
public sealed class WorklogQueryService
{
    private readonly WorklogRepository _repository;

    public WorklogQueryService(WorklogRepository repository)
    {
        _repository = repository;
    }

    public Task<IReadOnlyList<WorklogEntryRow>> GetEntriesAsync(
        DateTimeOffset? from, DateTimeOffset? to, string? activity, string? project,
        string? kind = null, CancellationToken ct = default) =>
        _repository.QueryAsync(from, to, activity, project, kind, ct);

    public Task<IReadOnlyList<SegmentRow>> GetSegmentsAsync(
        DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct = default) =>
        _repository.GetSegmentsAsync(from, to, ct);

    /// <summary>
    /// Derives task spans at READ time (§5.4: "consecutive entries with the same task
    /// group into a task span (start = first entry, end = last) — no extra writes").
    /// Entries must be ordered by started_at; grouping is ordinal on (project, task)
    /// with null == null. A span whose last entry is still open has a null end.
    /// </summary>
    public static IReadOnlyList<WorklogSpan> DeriveSpans(IReadOnlyList<WorklogEntryRow> entries)
    {
        var spans = new List<WorklogSpan>();
        string? project = null;
        string? task = null;
        DateTimeOffset start = default;
        DateTimeOffset? end = null;
        var count = 0;
        var ids = new List<string>();

        void Flush()
        {
            if (count > 0)
                spans.Add(new WorklogSpan(project, task, start, end, count, ids.ToArray()));
            ids.Clear();
            count = 0;
        }

        foreach (var entry in entries)
        {
            var started = ParseTimestamp(entry.StartedAt);
            var ended = entry.EndedAt is null ? null : (DateTimeOffset?)ParseTimestamp(entry.EndedAt);

            if (count > 0 &&
                string.Equals(project, entry.Project, StringComparison.Ordinal) &&
                string.Equals(task, entry.Task, StringComparison.Ordinal))
            {
                end = ended; // last entry's end wins (null while open)
            }
            else
            {
                Flush();
                project = entry.Project;
                task = entry.Task;
                start = started;
                end = ended;
            }

            count++;
            ids.Add(entry.Id);
        }
        Flush();

        return spans;
    }

    // -- export (§5.5 tab 2) -------------------------------------------------------------

    /// <summary>
    /// RFC-4180 CSV: CRLF line endings, fields containing comma/quote/CR/LF are quoted,
    /// embedded quotes are doubled. Confidence renders invariant-culture or empty.
    /// Preceded by a UTF-8 BOM so Excel on Windows (which ignores charset=utf-8)
    /// decodes umlauts/titles correctly (review m1).
    /// </summary>
    public static string ToCsv(IReadOnlyList<WorklogEntryRow> entries)
    {
        var sb = new StringBuilder();
        sb.Append('\uFEFF'); // UTF-8 BOM — Excel-on-Windows encoding hint (review m1)
        sb.Append("id,started_at,ended_at,kind,project,task,activity,jira_ticket,source,window_title,process_name,confidence,notes\r\n");
        foreach (var entry in entries)
        {
            sb.Append(CsvField(entry.Id)).Append(',')
              .Append(CsvField(entry.StartedAt)).Append(',')
              .Append(CsvField(entry.EndedAt)).Append(',')
              .Append(CsvField(entry.Kind)).Append(',')
              .Append(CsvField(entry.Project)).Append(',')
              .Append(CsvField(entry.Task)).Append(',')
              .Append(CsvField(entry.Activity)).Append(',')
              .Append(CsvField(entry.JiraTicket)).Append(',')
              .Append(CsvField(entry.Source)).Append(',')
              .Append(CsvField(entry.WindowTitle)).Append(',')
              .Append(CsvField(entry.ProcessName)).Append(',')
              .Append(CsvField(entry.Confidence?.ToString("R", CultureInfo.InvariantCulture)))
              .Append(',')
              .Append(CsvField(entry.Notes))
              .Append("\r\n");
        }
        return sb.ToString();
    }

    /// <summary>
    /// Markdown table export, day-grouped (## YYYY-MM-DD sections) for human reading —
    /// the vault JSONL stays the source of truth (§6.7: the Markdown view "is not the
    /// source of truth").
    /// </summary>
    public static string ToMarkdown(IReadOnlyList<WorklogEntryRow> entries)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Work Log Export");
        sb.AppendLine();

        string? currentDate = null;
        foreach (var entry in entries)
        {
            var day = entry.StartedAt.Length >= 10 ? entry.StartedAt[..10] : entry.StartedAt;
            if (!string.Equals(day, currentDate, StringComparison.Ordinal))
            {
                if (currentDate is not null)
                    sb.AppendLine();
                sb.AppendLine($"## {day}");
                sb.AppendLine();
                sb.AppendLine("| Started | Ended | Kind | Project | Task | Activity | Jira | Source | Conf | Window | Process | Notes |");
                sb.AppendLine("|---------|-------|------|---------|------|----------|------|--------|------|--------|---------|-------|");
                currentDate = day;
            }

            sb.Append("| ").Append(MdCell(entry.StartedAt))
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
              .AppendLine(" |");
        }

        return sb.ToString();
    }

    private static string CsvField(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return value ?? string.Empty;

        var field = value;

        // Formula injection (review m1, OWASP CSV mitigation): a leading =, +, - or @
        // turns the cell into a live formula in Excel/LibreOffice — window titles and
        // tasks are arbitrary foreign text, so neutralize with a leading apostrophe.
        if (field[0] is '=' or '+' or '-' or '@')
            field = "'" + field;

        // RFC 4180: quote when the field contains a comma, quote, CR or LF.
        if (field.IndexOfAny([',', '"', '\r', '\n']) < 0)
            return field;

        return '"' + field.Replace("\"", "\"\"") + '"';
    }

    private static string MdCell(string? value) =>
        string.IsNullOrEmpty(value) ? string.Empty : value.Replace("|", "\\|").Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');

    private static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
