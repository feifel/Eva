using System.Net;
using System.Net.Http.Json;
using Eva.Backend.Api;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Worklog;
using Microsoft.Extensions.DependencyInjection;

namespace Eva.Tests;

/// <summary>
/// The worklog API surface through the real host (shared hermetic <see cref="EvaApiFactory"/>,
/// collection "eva-api"): the §5.4 recording toggle + SSE, the Work Log tab reads
/// (day-grouped entries + derived spans, segments timeline), user review/edit PATCH
/// (§6.7 user-owned partition), Markdown/CSV export and the explicit batched sync
/// (§6.7). Recording state is reset in Dispose — the host is shared with other
/// collection members, so every assertion is id- or range-scoped (fixed 2025 dates
/// for seeded entries; segment diffs for toggle tests).
/// </summary>
[Collection("eva-api")]
public sealed class WorklogApiTests : IDisposable
{
    /// <summary>Fixed past dates — never collide with UtcNow-seeded entries of other tests.</summary>
    private static readonly DateTimeOffset FixedDay = new(2025, 6, 15, 9, 0, 0, TimeSpan.Zero);
    private const string FixedDayRange = "?from=2025-06-15T00:00:00Z&to=2025-06-16T00:00:00Z";

    private readonly HttpClient _client;
    private readonly EvaApiFactory _factory;

    public WorklogApiTests(EvaApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    public void Dispose()
    {
        // Reset the shared host's recording flag …
        _factory.Services.GetRequiredService<EvaStateService>().SetScreenRecording(false);

        // …and converge the shared worklog SESSION (close any open entry/segment,
        // leave a break open): every toggle test starts from a known state, so its
        // before/after segment diffs are deterministic regardless of test order.
        _factory.Services.GetRequiredService<WorklogSessionService>()
            .OnRecordingToggledAsync(false)
            .GetAwaiter().GetResult();
    }

    private WorklogVaultService VaultService => _factory.Services.GetRequiredService<WorklogVaultService>();
    private WorklogRepository Repository => _factory.Services.GetRequiredService<WorklogRepository>();
    private VaultStore Vault => _factory.Services.GetRequiredService<VaultStore>();

    private Task SeedEntryAsync(string id, DateTimeOffset startedAt, string? project = "Eva",
        string? task = "pipeline", string? activity = "coding", string source = "stage0",
        double? confidence = 1.0, string? notes = null, string? window = "Rider", string process = "rider") =>
        VaultService.AppendEntryAsync(new WorklogEntryRecord
        {
            Id = id,
            StartedAt = startedAt,
            Project = project,
            Task = task,
            Activity = activity,
            Source = source,
            WindowTitle = window,
            ProcessName = process,
            Confidence = confidence,
            Notes = notes,
        });

    private async Task<IReadOnlyList<WorklogSegmentDto>> SegmentsAsync(string url = "/api/worklog/segments")
    {
        var result = await _client.GetFromJsonAsync<WorklogSegmentsDto>(url);
        return result!.Segments;
    }

    /// <summary>Segments that appeared since <paramref name="before"/> (set diff by id).</summary>
    private static IReadOnlyList<WorklogSegmentDto> NewSince(
        IReadOnlyList<WorklogSegmentDto> before, IReadOnlyList<WorklogSegmentDto> after) =>
        after.Where(s => before.All(b => b.Id != s.Id)).ToList();

    // -- recording toggle (§5.4) --------------------------------------------------------------

    [Fact]
    public async Task ToggleScreen_On_ReturnsNewState_AndOpensWorkSegment()
    {
        var before = await SegmentsAsync();

        var response = await _client.PostAsJsonAsync("/api/state/recording/screen", new { on = true });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var status = await response.Content.ReadFromJsonAsync<RecordingStatusDto>();
        Assert.NotNull(status);
        Assert.True(status!.ScreenRecording);
        Assert.False(status.AudioRecording);

        // …and the state endpoint agrees.
        var state = await _client.GetFromJsonAsync<StateSnapshotDto>("/api/state");
        Assert.True(state!.Recording.ScreenRecording);

        // …exactly one new segment opened: kind=work, trigger=toggle, still open.
        var after = await SegmentsAsync();
        var opened = Assert.Single(NewSince(before, after));
        Assert.Equal("work", opened.Kind);
        Assert.Equal("toggle", opened.Trigger);
        Assert.Null(opened.EndedAt);
    }

    [Fact]
    public async Task ToggleSequence_OffClosesEntryAndWorkSegment_OnClosesBreak()
    {
        var before = await SegmentsAsync();

        await _client.PostAsJsonAsync("/api/state/recording/screen", new { on = true });

        // The open entry comes from the SESSION (a tick's ObserveAsync), not a direct
        // seed — the toggle closes the session's open entry (§5.4).
        var session = _factory.Services.GetRequiredService<WorklogSessionService>();
        await session.ObserveAsync(new WorklogObservation(
            "Rider", "rider", "stage0", "Eva", "pipeline", "coding", 1.0));
        var openEntryId = session.OpenEntry!.Id;
        var openEntry = (await Repository.QueryAsync(null, null, null, null))
            .Single(e => e.Id == openEntryId);
        Assert.Null(openEntry.EndedAt); // open before the toggle

        // OFF → the open entry closes (ended_at set) …
        await _client.PostAsJsonAsync("/api/state/recording/screen", new { on = false });
        var closedEntry = (await Repository.QueryAsync(null, null, null, null))
            .Single(e => e.Id == openEntryId);
        Assert.NotNull(closedEntry.EndedAt);

        // …the work segment closes and a break opens.
        var afterOff = await SegmentsAsync();
        var sinceOn = NewSince(before, afterOff);
        Assert.Equal(2, sinceOn.Count); // work + break
        Assert.Contains(sinceOn, s => s.Kind == "work" && s.EndedAt is not null);
        var openBreak = Assert.Single(sinceOn, s => s.Kind == "break" && s.EndedAt is null);
        Assert.Equal("toggle", openBreak.Trigger);

        // ON again closes the break and reopens a work segment.
        await _client.PostAsJsonAsync("/api/state/recording/screen", new { on = true });
        var afterOn = await SegmentsAsync();
        Assert.Contains(afterOn, s => s.Id == openBreak.Id && s.EndedAt is not null);
        var reopened = Assert.Single(NewSince(afterOff, afterOn));
        Assert.Equal("work", reopened.Kind);
        Assert.Null(reopened.EndedAt);
    }

    [Fact]
    public async Task ToggleScreen_PublishesRecordingStateSseEvent()
    {
        var hub = _factory.Services.GetRequiredService<EvaEventHub>();
        var channel = hub.Subscribe();
        try
        {
            var response = await _client.PostAsJsonAsync("/api/state/recording/screen", new { on = true });
            response.EnsureSuccessStatusCode();

            Assert.True(channel.Reader.TryRead(out var frame), "expected a recording-state frame");
            Assert.Contains("\"type\":\"recording-state\"", frame);
            Assert.Contains("\"screenRecording\":true", frame);
        }
        finally
        {
            hub.Unsubscribe(channel);
        }
    }

    // -- Work Log tab reads (§5.5 tab 2) ----------------------------------------------------------

    [Fact]
    public async Task Worklog_List_DayGrouped_WithDerivedSpans()
    {
        await SeedEntryAsync("api-w1", FixedDay, task: "alpha");
        await SeedEntryAsync("api-w2", FixedDay.AddMinutes(10), task: "alpha");
        await SeedEntryAsync("api-w3", FixedDay.AddMinutes(20), task: "beta");

        var list = await _client.GetFromJsonAsync<WorklogListDto>("/api/worklog" + FixedDayRange);
        Assert.NotNull(list);

        // Exactly one day group holding the three fixed-date entries.
        var day = Assert.Single(list!.Days);
        Assert.Equal("2025-06-15", day.Date);
        Assert.Equal(3, day.Entries.Count);
        Assert.Equal(["api-w1", "api-w2", "api-w3"], day.Entries.Select(e => e.Id).ToList());

        // Spans derived at read time: alpha (2 consecutive) then beta (1).
        var alpha = Assert.Single(list.Spans, s => s.Task == "alpha");
        Assert.Equal(2, alpha.EntryCount);
        Assert.Equal(["api-w1", "api-w2"], alpha.EntryIds);
        Assert.Equal(FixedDay, alpha.StartedAt);
        var beta = Assert.Single(list.Spans, s => s.Task == "beta");
        Assert.Equal(1, beta.EntryCount);
        Assert.Equal(2, list.Spans.Count);
    }

    [Fact]
    public async Task Worklog_List_Filters_ByActivityAndProject()
    {
        const string day = "2025-06-16"; // own date — never collides with other tests' ranges
        await SeedEntryAsync("api-f1", new DateTimeOffset(2025, 6, 16, 9, 0, 0, TimeSpan.Zero),
            project: "Eva", activity: "coding");
        await SeedEntryAsync("api-f2", new DateTimeOffset(2025, 6, 16, 9, 5, 0, TimeSpan.Zero),
            project: "Other", activity: "meeting");

        var coding = await _client.GetFromJsonAsync<WorklogListDto>($"/api/worklog?activity=coding&from={day}T00:00:00Z&to=2025-06-17T00:00:00Z");
        Assert.Contains(coding!.Days.SelectMany(d => d.Entries), e => e.Id == "api-f1");
        Assert.DoesNotContain(coding.Days.SelectMany(d => d.Entries), e => e.Id == "api-f2");

        var other = await _client.GetFromJsonAsync<WorklogListDto>($"/api/worklog?project=Other&from={day}T00:00:00Z&to=2025-06-17T00:00:00Z");
        Assert.Contains(other!.Days.SelectMany(d => d.Entries), e => e.Id == "api-f2");
        Assert.DoesNotContain(other.Days.SelectMany(d => d.Entries), e => e.Id == "api-f1");
    }

    [Fact]
    public async Task Worklog_List_InvalidRange_Returns400()
    {
        var response = await _client.GetAsync("/api/worklog?from=not-a-date");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Worklog_List_EmptyFilterParams_AreTreatedAsAbsent_Not400()
    {
        // QA phase4 MAJOR: the Blazor Work Log tab sent `to=&activity=&project=` for its
        // unset filters and the endpoint 400'd on the empty strings — the tab never
        // rendered. Empty/whitespace range + filter params must mean "unfiltered".
        const string day = "2025-06-18"; // own date — never collides with other tests
        await SeedEntryAsync("api-empty-1", new DateTimeOffset(2025, 6, 18, 9, 0, 0, TimeSpan.Zero),
            project: "Eva", activity: "coding");

        var response = await _client.GetAsync(
            $"/api/worklog?from={day}T00:00:00Z&to=&activity=&project=");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var list = await response.Content.ReadFromJsonAsync<WorklogListDto>();
        Assert.Contains(list!.Days.SelectMany(d => d.Entries), e => e.Id == "api-empty-1");

        // Segments endpoint with an empty `to=` too (the tab's other 400).
        var segResponse = await _client.GetAsync($"/api/worklog/segments?from={day}T00:00:00Z&to=");
        Assert.Equal(HttpStatusCode.OK, segResponse.StatusCode);

        // Whitespace-only counts as absent as well.
        var ws = await _client.GetAsync("/api/worklog?to=%20&activity=%20");
        Assert.Equal(HttpStatusCode.OK, ws.StatusCode);
    }

    [Fact]
    public async Task Worklog_Segments_TimelineOrdered()
    {
        var before = await SegmentsAsync();

        await _client.PostAsJsonAsync("/api/state/recording/screen", new { on = true });
        await _client.PostAsJsonAsync("/api/state/recording/screen", new { on = false });

        var after = await SegmentsAsync();
        var fresh = NewSince(before, after);
        Assert.Equal(2, fresh.Count);
        Assert.Equal("work", fresh[0].Kind);  // opened first…
        Assert.Equal("break", fresh[1].Kind); // …then the break (chronological order)
    }

    // -- PATCH (user review/edit) ---------------------------------------------------------------------

    [Fact]
    public async Task Worklog_Patch_UpdatesUserFields_PreservesEvaFields()
    {
        await SeedEntryAsync("api-p1", new DateTimeOffset(2025, 6, 17, 9, 0, 0, TimeSpan.Zero),
            project: "wrong", task: "wrong", source: "stage1", confidence: 0.55,
            window: "Firefox", process: "firefox");

        var response = await _client.PatchAsJsonAsync("/api/worklog/api-p1", new WorklogEntryPatchDto(
            Project: "Eva", Task: "Phase 4", Activity: "writing", Notes: "reviewed"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var patched = await response.Content.ReadFromJsonAsync<WorklogEntryDto>();

        Assert.Equal("Eva", patched!.Project);
        Assert.Equal("Phase 4", patched.Task);
        Assert.Equal("writing", patched.Activity);
        Assert.Equal("reviewed", patched.Notes);
        // Eva-owned fields survived.
        Assert.Equal("stage1", patched.Source);
        Assert.Equal(0.55, patched.Confidence);
        Assert.Equal("Firefox", patched.WindowTitle);
        Assert.Equal("firefox", patched.ProcessName);

        // …and the vault record was rewritten (survives reconciliation).
        var rows = await Repository.QueryAsync(null, null, null, null);
        var row = rows.Single(r => r.Id == "api-p1");
        Assert.Equal("Eva", row.Project);
        Assert.Equal("stage1", row.Source);
    }

    [Fact]
    public async Task Worklog_Patch_UnknownId_404_InvalidActivity_400()
    {
        var missing = await _client.PatchAsJsonAsync("/api/worklog/does-not-exist",
            new WorklogEntryPatchDto(Project: "x"));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        await SeedEntryAsync("api-p2", new DateTimeOffset(2025, 6, 17, 9, 30, 0, TimeSpan.Zero), project: "Eva");
        var invalid = await _client.PatchAsJsonAsync("/api/worklog/api-p2",
            new WorklogEntryPatchDto(Activity: "karaoke"));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task Worklog_Patch_OverLimitField_400WithErrorShape()
    {
        // Review m4: project/task/notes are capped at 8 KB — every span extension
        // re-serializes + rewrites the whole daily JSONL, so a multi-MB field would
        // degrade the 60 s tick loop.
        await SeedEntryAsync("api-p3", new DateTimeOffset(2025, 6, 17, 9, 45, 0, TimeSpan.Zero));

        var response = await _client.PatchAsJsonAsync("/api/worklog/api-p3", new WorklogEntryPatchDto(
            Notes: new string('x', WorklogEntryPatchDto.MaxFieldLength + 1)));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("error").GetString()));
    }

    // -- export (§5.5 tab 2) ---------------------------------------------------------------------------

    [Fact]
    public async Task Worklog_Export_Markdown_Download()
    {
        await SeedEntryAsync("api-x1", new DateTimeOffset(2025, 6, 18, 9, 0, 0, TimeSpan.Zero),
            task: "export-test", notes: "pipes | and commas,");

        var response = await _client.GetAsync("/api/worklog/export?format=markdown&from=2025-06-18T00:00:00Z&to=2025-06-19T00:00:00Z");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/markdown; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.Contains("worklog-", response.Content.Headers.ContentDisposition?.FileName);

        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("# Work Log Export", body);
        Assert.Contains("export-test", body);
        Assert.Contains(@"pipes \| and commas,", body); // pipe escaped
    }

    [Fact]
    public async Task Worklog_Export_Csv_Rfc4180_Download()
    {
        await SeedEntryAsync("api-x2", new DateTimeOffset(2025, 6, 19, 9, 0, 0, TimeSpan.Zero),
            project: "Eva, Inc.", task: "csv-test");

        var response = await _client.GetAsync("/api/worklog/export?format=csv&from=2025-06-19T00:00:00Z&to=2025-06-20T00:00:00Z");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv; charset=utf-8", response.Content.Headers.ContentType?.ToString());

        var body = await response.Content.ReadAsStringAsync();
        // UTF-8 BOM first (review m1 — Excel on Windows ignores charset=utf-8) …
        Assert.StartsWith("\uFEFFid,started_at,ended_at,project,task,activity,source,window_title,process_name,confidence,notes\r\n", body);
        Assert.Contains("\"Eva, Inc.\"", body); // comma → quoted
        Assert.EndsWith("\r\n", body);
    }

    [Fact]
    public async Task Worklog_Export_InvalidFormat_400()
    {
        var response = await _client.GetAsync("/api/worklog/export?format=pdf");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // -- explicit batched sync (§6.7) -------------------------------------------------------------------

    [Fact]
    public async Task Worklog_Sync_CommitsPendingChanges_ThenIdempotent()
    {
        var baseline = await Vault.Git.CommitCountAsync();

        await SeedEntryAsync("api-s1", DateTimeOffset.UtcNow, notes: "pending uncommitted change");

        var first = await _client.PostAsJsonAsync("/api/worklog/sync", new { });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstResult = await first.Content.ReadFromJsonAsync<WorklogSyncDto>();
        Assert.True(firstResult!.Committed);
        Assert.False(string.IsNullOrWhiteSpace(firstResult.Commit));
        Assert.Equal(baseline + 1, await Vault.Git.CommitCountAsync());

        var second = await _client.PostAsJsonAsync("/api/worklog/sync", new { });
        var secondResult = await second.Content.ReadFromJsonAsync<WorklogSyncDto>();
        Assert.False(secondResult!.Committed); // nothing pending → no empty commit
        Assert.Null(secondResult.Commit);
        Assert.Equal(baseline + 1, await Vault.Git.CommitCountAsync());
    }

    // -- degraded-state visibility (§6.2) -----------------------------------------------------------------

    [Fact]
    public async Task State_ExposesWorklogEnvironment_DegradedByDefault()
    {
        var state = await _client.GetFromJsonAsync<StateSnapshotDto>("/api/state");

        Assert.NotNull(state!.Worklog);
        // §13/§6.2 on this dev box: automatic capture is unavailable and VISIBLE.
        Assert.False(state.Worklog.CaptureAvailable);
        Assert.False(string.IsNullOrWhiteSpace(state.Worklog.Reason));
        Assert.False(string.IsNullOrWhiteSpace(state.Worklog.SessionType));
    }
}
