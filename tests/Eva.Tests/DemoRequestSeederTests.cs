using Eva.Backend.Services.Requests;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;

namespace Eva.Tests;

/// <summary>
/// §16 Wave 12 fresh-vault demo request seeding: TWO demo requests per known UI task
/// type (one PENDING born-proposed with ≥2 actions + machine-block proposal, one DONE
/// via proposed→rejected), clearly marked ([Demo] subject prefix + source kind
/// <c>seed</c>), fresh-only (marker + zero-existing-requests rule) and idempotent —
/// an existing vault is never touched. The WorkLogSubmission seeds use the GENERAL
/// allocator (the fixed 00000 pin is the collector's dedup contract, not an
/// allocation constraint).
/// </summary>
public sealed class DemoRequestSeederTests : IDisposable
{
    private readonly RequestTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private DemoRequestSeeder Seeder(RequestOptions? options = null) =>
        new(_rig.Service, _rig.Vault, options ?? new RequestOptions(),
            NullLogger<DemoRequestSeeder>.Instance);

    private async Task<int> CountAsync(string taskType)
    {
        var (_, total) = await _rig.Service.PageAsync(taskType, null, 1, 100);
        return total;
    }

    private string? ReadMarker() =>
        _rig.Vault.ReadRecordAsync(DemoRequestSeeder.MarkerRelativePath).GetAwaiter().GetResult();

    // -- the happy path ---------------------------------------------------------------------------

    [Fact]
    public async Task FreshVault_FlagOn_SeesTwoRequestsPerType_FullyFormed()
    {
        var seeded = await Seeder().SeedIfFreshAsync();

        Assert.Equal(DemoRequestSeeder.DemoTaskTypes.Count * 2, seeded);

        foreach (var taskType in DemoRequestSeeder.DemoTaskTypes)
        {
            Assert.Equal(2, await CountAsync(taskType));

            var (_, total) = await _rig.Service.PageAsync(taskType, null, 1, 100);
            Assert.Equal(2, total);

            var (rows, _) = await _rig.Service.PageAsync(taskType, null, 1, 100);
            var pending = rows.Single(r => r.Subject!.Contains("pending"));
            var done = rows.Single(r => r.Subject!.Contains("done"));

            // The PENDING one: proposed, pointer in 02, ≥2 actions (the stacked shape).
            Assert.Equal("proposed", pending.Status);
            var pendingPointer = await _rig.Store.FindPointerAsync(taskType, pending.Id);
            Assert.Equal(RequestStage.Proposed, pendingPointer!.Value.Stage);

            var pendingDetail = await _rig.Service.GetAsync(taskType, pending.Id);
            Assert.NotNull(pendingDetail);
            Assert.True(pendingDetail!.Actions.Count >= 2);
            Assert.All(pendingDetail.Actions, a =>
                Assert.Equal(RequestActionStatus.Proposed, a.Status)); // nothing approved/rejected yet
            Assert.NotEmpty(pendingDetail.Log);      // the audit trail exists
            Assert.NotNull(pendingDetail.ProposalMarkdown);
            Assert.Contains("## Proposal Actions (machine)", pendingDetail.ProposalMarkdown,
                StringComparison.Ordinal);

            // The DONE one: rejected (proposed → rejected through the public API),
            // pointer deleted, the action flipped to rejected — the full audit trail.
            Assert.Equal("rejected", done.Status);
            var donePointer = await _rig.Store.FindPointerAsync(taskType, done.Id);
            Assert.Null(donePointer); // the 02 pointer was deleted by the rejection

            var doneDetail = await _rig.Service.GetAsync(taskType, done.Id);
            Assert.NotNull(doneDetail);
            Assert.All(doneDetail!.Actions, a => Assert.Equal(RequestActionStatus.Rejected, a.Status));
            Assert.Contains(doneDetail.Log, e => e.Event == "request.rejected");

            // Every request: the demo marker + the seed source kind.
            foreach (var detail in new[] { pendingDetail, doneDetail })
            {
                Assert.StartsWith(DemoRequestSeeder.DemoSubjectPrefix, detail.Request.Subject,
                    StringComparison.Ordinal);
                Assert.Equal("seed", detail.Request.Source.Kind);
                Assert.Contains("demo seed request", detail.RequestMarkdown,
                    StringComparison.Ordinal);
            }
        }

        // The marker file: present, parseable, carries seededAt + the type list.
        var marker = ReadMarker();
        Assert.NotNull(marker);
        using (var doc = JsonDocument.Parse(marker))
        {
            Assert.True(doc.RootElement.TryGetProperty("seededAt", out _));
            var types = doc.RootElement.GetProperty("taskTypes").EnumerateArray()
                .Select(e => e.GetString() ?? string.Empty).ToList();
            Assert.Equal(DemoRequestSeeder.DemoTaskTypes, types);
        }
    }

    [Fact]
    public async Task ProposalMachineBlock_IsParseable_ForEveryPendingSeed()
    {
        await Seeder().SeedIfFreshAsync();

        foreach (var taskType in DemoRequestSeeder.DemoTaskTypes)
        {
            var (rows, _) = await _rig.Service.PageAsync(taskType, null, 1, 100);
            var pending = rows.Single(r => r.Subject!.Contains("pending"));
            var detail = await _rig.Service.GetAsync(taskType, pending.Id);

            var parsed = RequestVaultStore.ParseProposalActions(detail!.ProposalMarkdown);
            Assert.NotNull(parsed);
            Assert.Equal(detail.Actions.Count, parsed!.Count); // every live action is in the block
            Assert.All(parsed, e => Assert.False(string.IsNullOrWhiteSpace(e.Id)));
        }
    }

    [Fact]
    public async Task Rerun_AfterMarker_NeverDuplicates()
    {
        var first = await Seeder().SeedIfFreshAsync();
        Assert.Equal(16, first);

        var second = await Seeder().SeedIfFreshAsync(); // marker present → skip
        Assert.Equal(0, second);

        foreach (var taskType in DemoRequestSeeder.DemoTaskTypes)
            Assert.Equal(2, await CountAsync(taskType)); // counts stable
    }

    [Fact]
    public async Task ExistingRequests_NoMarker_Skips_WithoutTouchingAnything()
    {
        // A user request in the vault (no marker) — the seeder must NOT add anything.
        await _rig.Service.CreateAsync(new CreateRequestInput(
            "Mails", "the user's real request", null, null, null, null));

        var seeded = await Seeder().SeedIfFreshAsync();

        Assert.Equal(0, seeded);
        Assert.Equal(1, await CountAsync("Mails")); // unchanged — only the user's request
        foreach (var taskType in DemoRequestSeeder.DemoTaskTypes.Where(t => t != "Mails"))
            Assert.Equal(0, await CountAsync(taskType)); // nothing else was seeded
        Assert.Null(ReadMarker()); // no marker — the vault was never "seeded"
    }

    [Fact]
    public async Task ConfigOnlyFolders_DoNotBlockSeeding_TheProductSeedRunsFirst()
    {
        // Production startup order: RequestCollectorConfigSeeder runs BEFORE
        // DemoRequestSeeder, so a genuinely FRESH vault already holds
        // requests/<Type>/config.json folders (Mails/Teams — the product's own
        // seeds, no Data/Workflow subtree). The any-subdirectory freshness rule
        // would have disabled the feature on every real install — a config-only
        // folder is NOT user request content and must not block the demo set.
        await _rig.Vault.WriteRecordAsync(
            "requests/Mails/config.json", "{\"taskType\":\"Mails\"}", "test: collector config seed");
        await _rig.Vault.WriteRecordAsync(
            "requests/Teams/config.json", "{\"taskType\":\"Teams\"}", "test: collector config seed");

        var seeded = await Seeder().SeedIfFreshAsync();

        Assert.Equal(16, seeded); // the config-only folders did not block a fresh vault
        Assert.NotNull(ReadMarker());
        Assert.Equal(2, await CountAsync("Mails")); // the config's own type still seeds
        Assert.Equal(2, await CountAsync("Teams"));
    }

    [Fact]
    public async Task FlagOff_SeesNothing_AndWritesNoMarker()
    {
        var seeded = await Seeder(new RequestOptions { SeedDemoRequests = false })
            .SeedIfFreshAsync();

        Assert.Equal(0, seeded);
        foreach (var taskType in DemoRequestSeeder.DemoTaskTypes)
            Assert.Equal(0, await CountAsync(taskType));
        Assert.Null(ReadMarker()); // flipping the flag on later still seeds a fresh vault

        // …and the same flag-off run leaves the vault seedable afterwards.
        Assert.Equal(16, await Seeder().SeedIfFreshAsync());
    }

    [Fact]
    public async Task WorkLogSubmissionSeeds_UseTheGeneralAllocator_NotTheFixedCollectorPin()
    {
        await Seeder().SeedIfFreshAsync();

        var (rows, _) = await _rig.Service.PageAsync("WorkLogSubmission", null, 1, 100);
        Assert.Equal(2, rows.Count);

        var sequences = rows.Select(r =>
        {
            // id shape: yyyy-MM-dd-##### — the last five chars are the sequence.
            Assert.Matches(@"^\d{4}-\d{2}-\d{2}-\d{5}$", r.Id);
            return int.Parse(r.Id[^5..], System.Globalization.CultureInfo.InvariantCulture);
        }).ToList();

        Assert.All(sequences, seq => Assert.True(seq >= 1,
            $"sequence {seq} — the fixed 00000 collector pin must never be allocated to a demo seed"));
        Assert.Equal(2, sequences.Distinct().Count()); // distinct per-type-per-day ids
    }

    [Fact]
    public async Task TypedPayloads_RoundTrip_ThroughThePayloadReader()
    {
        await Seeder().SeedIfFreshAsync();

        // The Mails pending draft: every typed field of the mail.draft schema rides the
        // flat-YAML payload (the executor bridge's reader).
        var (rows, _) = await _rig.Service.PageAsync("Mails", null, 1, 100);
        var pending = rows.Single(r => r.Subject!.Contains("pending"));
        var detail = await _rig.Service.GetAsync("Mails", pending.Id);
        var draft = detail!.Actions.Single(a => a.Skill == "mail.draft");

        Assert.NotNull(draft.Payload);
        Assert.True(RequestActionPayload.TryGetContextValue(draft.Payload, "to", out var to));
        Assert.Equal("colleague@contoso.com", to);
        Assert.True(RequestActionPayload.TryGetContextValue(draft.Payload, "subject", out var subject));
        Assert.Equal("Re: [Demo] quarterly report", subject);
        Assert.True(RequestActionPayload.TryGetContextValue(draft.Payload, "body", out var body));
        Assert.Equal("Draft body — demo seed content.", body);

        // The WorkLogSubmission pending Tempo action: the groups JSON survives.
        var (wlRows, _) = await _rig.Service.PageAsync("WorkLogSubmission", null, 1, 100);
        var wlPending = wlRows.Single(r => r.Subject!.Contains("pending"));
        var wlDetail = await _rig.Service.GetAsync("WorkLogSubmission", wlPending.Id);
        var tempo = wlDetail!.Actions.Single(a => a.Skill == "jira.tempo.submit");
        Assert.True(RequestActionPayload.TryGetContextValue(tempo.Payload, "groups", out var groups));
        using (var doc = JsonDocument.Parse(groups))
        {
            Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
            Assert.Equal("DEMO-1",
                doc.RootElement[0].GetProperty("ticket").GetString());
        }
    }
}