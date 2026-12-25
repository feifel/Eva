using System.Net;
using System.Net.Http.Json;
using Eva.Backend.Api;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Worklog;
using Microsoft.Extensions.DependencyInjection;

// Eva.Web contract mirrors (Wave 3b): the records the Work Log tab deserializes.
// Aliased so they never collide with the Eva.Backend.Api DTOs of the same names —
// deserializing live JSON into THESE is what catches contract drift (§3).
using WebWorklogEntryDto = Eva.Web.Services.WorklogEntryDto;
using WebWorklogListDto = Eva.Web.Services.WorklogListDto;
using WebWorklogCreateDto = Eva.Web.Services.WorklogEntryCreateDto;
using WebWorklogPatchDto = Eva.Web.Services.WorklogEntryPatchDto;

namespace Eva.Tests;

/// <summary>
/// Wave 3a (§6.1) API surface through the real host (shared hermetic
/// <see cref="EvaApiFactory"/>, collection "eva-api"): the manual-entry POST, the
/// Jira-ticket validation on POST/PATCH, the kind filter + kind/jiraTicket on the
/// list DTOs, and one end-to-end hook proof (todo quick-add → interaction entry).
/// Every assertion is id- or range-scoped (fixed 2025 dates for seeded entries) —
/// the host is shared with other collection members.
/// </summary>
[Collection("eva-api")]
public sealed class WorklogKindsApiTests
{
    /// <summary>Fixed past dates — never collide with UtcNow-seeded entries of other tests.</summary>
    private static readonly DateTimeOffset FixedDay = new(2025, 7, 10, 9, 0, 0, TimeSpan.Zero);
    private const string FixedDayRange = "?from=2025-07-10T00:00:00Z&to=2025-07-11T00:00:00Z";

    private readonly HttpClient _client;
    private readonly EvaApiFactory _factory;

    public WorklogKindsApiTests(EvaApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private WorklogVaultService VaultService => _factory.Services.GetRequiredService<WorklogVaultService>();
    private WorklogInteractionLogger InteractionLogger => _factory.Services.GetRequiredService<WorklogInteractionLogger>();

    private Task SeedEntryAsync(string id, string kind, string? jiraTicket = null) =>
        VaultService.AppendEntryAsync(new WorklogEntryRecord
        {
            Id = id,
            StartedAt = FixedDay,
            Kind = kind,
            Source = kind,
            Task = $"seeded {kind}",
            JiraTicket = jiraTicket,
        });

    private async Task<WorklogEntryDto?> EntryAsync(string id)
    {
        // Unbounded — manual entries land at UtcNow (seeded ones at the fixed 2025 day).
        var response = await _client.GetFromJsonAsync<WorklogListDto>("/api/worklog");
        return response?.Days
            .SelectMany(d => d.Entries)
            .FirstOrDefault(e => e.Id == id);
    }

    // -- manual entry (§6.1 "Add to worklog") ------------------------------------------------------

    [Fact]
    public async Task ManualEntry_Post_CreatesKindManual_WithTicket()
    {
        var response = await _client.PostAsJsonAsync("/api/worklog",
            new { text = "Reviewed the Wave 3a spec with the team", jiraTicket = "PROJ-123" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var created = await response.Content.ReadFromJsonAsync<WorklogEntryDto>();
        Assert.NotNull(created);
        Assert.Equal(WorklogEntryRecord.KindManual, created!.Kind);
        Assert.Equal("PROJ-123", created.JiraTicket);
        Assert.Equal("Reviewed the Wave 3a spec with the team", created.Task);

        // Readable back through the list surface.
        var listed = await EntryAsync(created.Id);
        Assert.NotNull(listed);
        Assert.Equal(WorklogEntryRecord.KindManual, listed!.Kind);
        Assert.Equal("PROJ-123", listed.JiraTicket);
    }

    [Fact]
    public async Task ManualEntry_Post_Validation_400s()
    {
        // Missing text → 400.
        var noText = await _client.PostAsJsonAsync("/api/worklog", new { text = "   " });
        Assert.Equal(HttpStatusCode.BadRequest, noText.StatusCode);

        // Garbage ticket → 400 (the field must never carry arbitrary text into the
        // export or the Wave-6 Tempo submission).
        var badTicket = await _client.PostAsJsonAsync("/api/worklog",
            new { text = "valid text", jiraTicket = "not a ticket!" });
        Assert.Equal(HttpStatusCode.BadRequest, badTicket.StatusCode);

        // Over-length text → 400.
        var tooLong = await _client.PostAsJsonAsync("/api/worklog",
            new { text = new string('x', WorklogEntryPatchDto.MaxFieldLength + 1) });
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);

        // Over-length ticket → 400.
        var longTicket = await _client.PostAsJsonAsync("/api/worklog",
            new { text = "ok", jiraTicket = new string('A', WorklogEntryPatchDto.MaxJiraTicketLength + 1) });
        Assert.Equal(HttpStatusCode.BadRequest, longTicket.StatusCode);
    }

    // -- Jira ticket on PATCH (extend the existing endpoint — no fork) -------------------------------

    [Fact]
    public async Task JiraTicket_Patch_RoundTrip_ThenClear()
    {
        await SeedEntryAsync("kinds-api-ticket", WorklogEntryRecord.KindActivity);
        // Set.
        var set = await _client.PatchAsJsonAsync("/api/worklog/kinds-api-ticket",
            new { jiraTicket = "TEAM-456" });
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        var setDto = await set.Content.ReadFromJsonAsync<WorklogEntryDto>();
        Assert.Equal("TEAM-456", setDto!.JiraTicket);

        // Round-trips through the cache.
        var listed = await EntryAsync("kinds-api-ticket");
        Assert.Equal("TEAM-456", listed!.JiraTicket);

        // Clear (empty string).
        var cleared = await _client.PatchAsJsonAsync("/api/worklog/kinds-api-ticket",
            new { jiraTicket = "" });
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        var clearDto = await cleared.Content.ReadFromJsonAsync<WorklogEntryDto>();
        Assert.Null(clearDto!.JiraTicket);

        // Garbage → 400.
        var bad = await _client.PatchAsJsonAsync("/api/worklog/kinds-api-ticket",
            new { jiraTicket = "<script>" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        // Unknown kind is Eva-owned — PATCH cannot change it.
        var kindPatch = await _client.PatchAsJsonAsync("/api/worklog/kinds-api-ticket",
            new { kind = "interaction" });
        Assert.Equal(HttpStatusCode.OK, kindPatch.StatusCode);
        var kindDto = await kindPatch.Content.ReadFromJsonAsync<WorklogEntryDto>();
        Assert.Equal(WorklogEntryRecord.KindActivity, kindDto!.Kind); // untouched
    }

    // -- kind filter + DTO fields ----------------------------------------------------------------------

    [Fact]
    public async Task WorklogList_KindFilter_AndDtoFields()
    {
        await SeedEntryAsync("kinds-api-act", WorklogEntryRecord.KindActivity);
        await SeedEntryAsync("kinds-api-man", WorklogEntryRecord.KindManual, jiraTicket: "MAN-1");
        await SeedEntryAsync("kinds-api-int", WorklogEntryRecord.KindInteraction);

        var all = await _client.GetFromJsonAsync<WorklogListDto>("/api/worklog" + FixedDayRange);
        Assert.NotNull(all);
        var mine = all!.Days.SelectMany(d => d.Entries)
            .Where(e => e.Id.StartsWith("kinds-api-", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, mine.Count);

        var manualOnly = await _client.GetFromJsonAsync<WorklogListDto>($"/api/worklog{FixedDayRange}&kind=manual");
        Assert.NotNull(manualOnly);
        var manual = Assert.Single(manualOnly!.Days.SelectMany(d => d.Entries),
            e => e.Id == "kinds-api-man");
        Assert.Equal("MAN-1", manual.JiraTicket);

        var interactionOnly = await _client.GetFromJsonAsync<WorklogListDto>($"/api/worklog{FixedDayRange}&kind=interaction");
        Assert.Single(interactionOnly!.Days.SelectMany(d => d.Entries), e => e.Id == "kinds-api-int");

        // Empty/whitespace kind = unfiltered (Phase-4 rule).
        var emptyKind = await _client.GetFromJsonAsync<WorklogListDto>($"/api/worklog{FixedDayRange}&kind=");
        Assert.NotNull(emptyKind);
        Assert.Equal(3, emptyKind!.Days.SelectMany(d => d.Entries)
            .Count(e => e.Id.StartsWith("kinds-api-", StringComparison.Ordinal)));
    }

    // -- review NITs: invalid kind → 400 (list + export), export kind facet -------------------------------

    [Fact]
    public async Task KindFilter_InvalidKind_400_AndExportKindFacet()
    {
        // A non-empty kind outside the §6.1 vocabulary is a client bug → 400
        // (a silent empty 200 would hide the typo).
        var badList = await _client.GetAsync("/api/worklog?kind=bogus");
        Assert.Equal(HttpStatusCode.BadRequest, badList.StatusCode);

        var badExport = await _client.GetAsync("/api/worklog/export?format=csv&kind=bogus");
        Assert.Equal(HttpStatusCode.BadRequest, badExport.StatusCode);

        // The export kind facet: manual-only excludes activity rows.
        await SeedEntryAsync("kinds-api-xact", WorklogEntryRecord.KindActivity);
        await SeedEntryAsync("kinds-api-xman", WorklogEntryRecord.KindManual, jiraTicket: "EXP-1");

        // FixedDayRange carries the leading "?"; the export query needs its own "?".
        var ok = await _client.GetAsync($"/api/worklog/export?format=csv&{FixedDayRange[1..]}&kind=manual");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var body = await ok.Content.ReadAsStringAsync();
        Assert.Contains("kinds-api-xman", body, StringComparison.Ordinal);
        Assert.DoesNotContain("kinds-api-xact", body, StringComparison.Ordinal);

        // Empty kind stays unfiltered (Phase-4 rule).
        var empty = await _client.GetAsync("/api/worklog?kind=");
        Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
    }

    // -- hook proof: todo quick-add → interaction entry (§6.1) ------------------------------------------

    [Fact]
    public async Task Hook_TodoQuickAdd_FilesInteractionEntry()
    {
        var title = $"wave3a-hook-{Guid.NewGuid():N}";
        var created = await _client.PostAsJsonAsync("/api/todos", new { title });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        // The interaction logger is fire-and-forget — wait for the bounded drain.
        Assert.True(await InteractionLogger.WaitForIdleAsync(TimeSpan.FromSeconds(15)),
            "the interaction logger did not drain the todo hook entry");

        var list = await _client.GetFromJsonAsync<WorklogListDto>("/api/worklog?kind=interaction");
        Assert.NotNull(list);
        var entry = Assert.Single(list!.Days.SelectMany(d => d.Entries),
            e => e.Task!.Contains(title, StringComparison.Ordinal));
        Assert.Equal(WorklogEntryRecord.KindInteraction, entry.Kind);
        Assert.Equal($"todo quick-add: {title}", entry.Task);
    }

    // -- Eva.Web mirror drift (Wave 3b) ---------------------------------------------------------------

    /// <summary>
    /// The Work Log tab's contract mirrors (<c>Eva.Web.Services</c>) deserialize the
    /// LIVE JSON with the Wave-3a fields attached: POST/PATCH round-trip the Jira
    /// ticket through the mirror records, and the list surface carries kind +
    /// capturePath. Any backend rename/removal fails here, not in the browser.
    /// </summary>
    [Fact]
    public async Task WebMirrors_DeserializeLiveWorklogJson_WithKindAndTicket()
    {
        // Manual entry posted in the mirror's create shape → 201, kind + ticket on the body.
        var created = await _client.PostAsJsonAsync("/api/worklog",
            new WebWorklogCreateDto("Wave 3b UI-contract proof", "W3B-7"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var webEntry = await created.Content.ReadFromJsonAsync<WebWorklogEntryDto>();
        Assert.NotNull(webEntry);
        Assert.Equal(WorklogEntryRecord.KindManual, webEntry!.Kind);
        Assert.Equal("W3B-7", webEntry.JiraTicket);
        Assert.Null(webEntry.CapturePath); // metadata-only until a capture exists

        // The list surface deserializes into the mirror with the Wave-3a fields.
        var list = await _client.GetFromJsonAsync<WebWorklogListDto>("/api/worklog");
        Assert.NotNull(list);
        var listed = list!.Days.SelectMany(d => d.Entries)
            .First(e => e.Id == webEntry.Id);
        Assert.Equal(WorklogEntryRecord.KindManual, listed.Kind);
        Assert.Equal("W3B-7", listed.JiraTicket);

        // The patch mirror round-trips the ticket: set → clear ("" = explicit clear).
        var patched = await _client.PatchAsJsonAsync($"/api/worklog/{webEntry.Id}",
            new WebWorklogPatchDto(JiraTicket: "W3B-8"));
        Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
        var patchedEntry = await patched.Content.ReadFromJsonAsync<WebWorklogEntryDto>();
        Assert.Equal("W3B-8", patchedEntry!.JiraTicket);

        var cleared = await _client.PatchAsJsonAsync($"/api/worklog/{webEntry.Id}",
            new WebWorklogPatchDto(JiraTicket: ""));
        var clearedEntry = await cleared.Content.ReadFromJsonAsync<WebWorklogEntryDto>();
        Assert.Null(clearedEntry!.JiraTicket);
    }
}