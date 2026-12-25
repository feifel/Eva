using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Worklog;

namespace Eva.Tests;

/// <summary>
/// Read-time task-span derivation (§5.4: "consecutive entries with the same task group
/// into a task span — derive it at read time, no extra writes"), RFC-4180 CSV (with the
/// review-m1 hardening: UTF-8 BOM + formula-injection neutralization) and Markdown
/// export. User review/edit (PATCH) lives in <c>WorklogSessionService.EditEntryAsync</c>
/// and is covered in <see cref="WorklogSessionTests"/> — it runs under the session gate
/// (review M1), so its races are tested there.
/// </summary>
public sealed class WorklogQueryServiceTests
{
    private static WorklogEntryRow Row(
        string id, string startedAt, string? endedAt, string? project, string? task,
        string source = "stage0", double? confidence = 1.0, string? notes = null,
        string window = "Rider", string process = "rider") =>
        new(id, startedAt, endedAt, project, task, "coding", source, window, process,
            confidence, notes, null, null, "activity", null, null);

    // -- span derivation -------------------------------------------------------------------

    [Fact]
    public void DeriveSpans_GroupsConsecutiveSameTask()
    {
        var spans = WorklogQueryService.DeriveSpans(
        [
            Row("e1", "2026-12-21T09:00:00.0000000+00:00", "2026-12-21T09:05:00.0000000+00:00", "Eva", "pipeline"),
            Row("e2", "2026-12-21T09:05:00.0000000+00:00", "2026-12-21T09:10:00.0000000+00:00", "Eva", "pipeline"),
            Row("e3", "2026-12-21T09:10:00.0000000+00:00", null, "Eva", "pipeline"),
        ]);

        var span = Assert.Single(spans);
        Assert.Equal("Eva", span.Project);
        Assert.Equal("pipeline", span.Task);
        Assert.Equal(3, span.EntryCount);
        Assert.Equal(["e1", "e2", "e3"], span.EntryIds);
        Assert.Null(span.EndedAt); // last entry still open → span open
        Assert.Equal("2026-12-21T09:00:00.0000000+00:00", span.StartedAt.ToString("O"));
    }

    [Fact]
    public void DeriveSpans_SplitsOnTaskOrProjectChange()
    {
        var spans = WorklogQueryService.DeriveSpans(
        [
            Row("e1", "2026-12-21T09:00:00.0000000+00:00", "2026-12-21T09:05:00.0000000+00:00", "Eva", "pipeline"),
            Row("e2", "2026-12-21T09:05:00.0000000+00:00", "2026-12-21T09:10:00.0000000+00:00", "Eva", "meeting"),
            Row("e3", "2026-12-21T09:10:00.0000000+00:00", null, "Eva", "meeting"),
            Row("e4", "2026-12-21T09:20:00.0000000+00:00", null, "Other", "pipeline"),
        ]);

        Assert.Equal(3, spans.Count);
        Assert.Equal(("Eva", "pipeline"), (spans[0].Project, spans[0].Task));
        Assert.Equal(1, spans[0].EntryCount);
        Assert.Equal(("Eva", "meeting"), (spans[1].Project, spans[1].Task));
        Assert.Equal(2, spans[1].EntryCount);
        Assert.Equal("2026-12-21T09:05:00.0000000+00:00", spans[1].StartedAt.ToString("O"));
        Assert.Equal("Other", spans[2].Project);
    }

    [Fact]
    public void DeriveSpans_NullTask_GroupsTogether_NullNotEqualToEmptyString()
    {
        var spans = WorklogQueryService.DeriveSpans(
        [
            Row("e1", "2026-12-21T09:00:00.0000000+00:00", null, "Eva", null),
            Row("e2", "2026-12-21T09:05:00.0000000+00:00", null, "Eva", null),
            Row("e3", "2026-12-21T09:10:00.0000000+00:00", null, "Eva", ""),
        ]);

        Assert.Equal(2, spans.Count); // null == null groups; "" is a different task
        Assert.Equal(2, spans[0].EntryCount);
        Assert.Equal(1, spans[1].EntryCount);
    }

    [Fact]
    public void DeriveSpans_EmptyInput_NoSpans()
    {
        Assert.Empty(WorklogQueryService.DeriveSpans([]));
    }

    // -- CSV export (RFC 4180 + review-m1 hardening) --------------------------------------

    [Fact]
    public void ToCsv_Rfc4180_QuotingAndCrlf()
    {
        var csv = WorklogQueryService.ToCsv(
        [
            Row("e1", "2026-12-21T09:00:00.0000000+00:00", null, "Eva, Inc.", "say \"hello\"\nworld"),
        ]);

        // UTF-8 BOM first (review m1 — Excel on Windows ignores charset=utf-8) …
        Assert.StartsWith("\uFEFF", csv, StringComparison.Ordinal);
        var lines = csv.Split("\r\n");
        Assert.Equal("id,started_at,ended_at,kind,project,task,activity,jira_ticket,source,window_title,process_name,confidence,notes", lines[0][1..]);
        // Comma → quoted; embedded quotes doubled; newline inside a quoted field.
        Assert.Contains("\"Eva, Inc.\"", csv);
        Assert.Contains("\"say \"\"hello\"\"\nworld\"", csv);
        Assert.EndsWith("\r\n", csv);
        // Confidence renders invariant ("1" for 1.0 via "R").
        Assert.Contains(",1,", csv);
    }

    [Fact]
    public void ToCsv_EmptyRange_HeaderOnly()
    {
        var csv = WorklogQueryService.ToCsv([]);
        Assert.Equal("\uFEFFid,started_at,ended_at,kind,project,task,activity,jira_ticket,source,window_title,process_name,confidence,notes\r\n", csv);
    }

    [Fact]
    public void ToCsv_NeutralizesFormulaInjection()
    {
        // Window titles/tasks are arbitrary foreign text — a leading =, +, - or @
        // must not become a live Excel formula (review m1, OWASP CSV mitigation).
        var csv = WorklogQueryService.ToCsv(
        [
            Row("e1", "2026-12-21T09:00:00.0000000+00:00", null, "=SUM(1+9)", "t"),
            Row("e2", "2026-12-21T09:00:00.0000000+00:00", null, "+cmd|' /C calc'!A0", "t"),
            Row("e3", "2026-12-21T09:00:00.0000000+00:00", null, "-2+3", "t"),
            Row("e4", "2026-12-21T09:00:00.0000000+00:00", null, "@SUM(A1:A9)", "t"),
            Row("e5", "2026-12-21T09:00:00.0000000+00:00", null, "Eva", "normal"), // untouched
        ]);

        Assert.Contains("'=SUM(1+9)", csv);
        Assert.Contains("'+cmd|' /C calc'!A0", csv);
        Assert.Contains("'-2+3", csv);
        Assert.Contains("'@SUM(A1:A9)", csv);
        // Neutralization never touches ordinary fields.
        Assert.Contains(",Eva,normal", csv);
        // No bare (unquoted-and-unprefixed) formula cell remains.
        Assert.DoesNotContain(",=SUM", csv);
    }

    // -- Markdown export -----------------------------------------------------------------------

    [Fact]
    public void ToMarkdown_DayGroupedTable_EscapesPipes()
    {
        var md = WorklogQueryService.ToMarkdown(
        [
            Row("e1", "2026-12-21T09:00:00.0000000+00:00", "2026-12-21T09:05:00.0000000+00:00", "Eva", "a|b"),
            Row("e2", "2026-12-21T10:00:00.0000000+00:00", null, "Eva", "c"),
            Row("e3", "2026-12-22T09:00:00.0000000+00:00", null, "Eva", "d"),
        ]);

        Assert.Contains("# Work Log Export", md);
        Assert.Contains("## 2026-12-21", md);
        Assert.Contains("## 2026-12-22", md);
        Assert.Contains("| Started | Ended | Kind | Project | Task | Activity | Jira | Source | Conf | Window | Process | Notes |", md);
        Assert.Contains(@"a\|b", md); // pipe escaped inside the cell
        // The day-21 section holds two rows, day-22 one.
        var day21 = md[md.IndexOf("## 2026-12-21", StringComparison.Ordinal)..md.IndexOf("## 2026-12-22", StringComparison.Ordinal)];
        Assert.Equal(2, day21.Split('\n').Count(l => l.StartsWith("| 2026", StringComparison.Ordinal)));
    }
}
