using Eva.Backend.Services.Counters;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Tests;

/// <summary>
/// Phase 10E-c (§5.6/§16; count definition superseded §16 2027-01-01): the counter
/// tiles are PIPELINE PENDING counts — the number of top-level <c>*.ptr</c> pointers
/// across the task type's THREE workflow stages <c>01-Requests</c> +
/// <c>02-AiActionProposals</c> + <c>03-ApprovedActions</c> (quarantine subfolders
/// <c>_failed/</c>/<c>_deadletter/</c> EXCLUDED in every stage), cached with
/// <c>source = "pipeline:&lt;TaskType&gt;"</c>. Pending = every NON-TERMINAL request —
/// terminal requests carry no pointer, so the pointer sum IS the pending count.
/// Covers: 0/1/n counting across the stages, quarantine/foreign-file exclusion, the
/// cache shape, the startup refresh, the event-driven refresh (transition → fresh tile,
/// incl. the 01→02 move publishing), the stale path and the kill-switch.
/// Hermetic rig (<see cref="RequestTestRig"/>): real vault + cache + pipeline, no
/// models, no adapters, no processes (§13).
/// </summary>
public sealed class RequestBacklogCounterTests : IDisposable
{
    private readonly RequestTestRig _rig = new();
    private readonly CountersRepository _counters;
    private readonly DateTimeOffset _now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    public RequestBacklogCounterTests() => _counters = new CountersRepository(_rig.Cache);

    public void Dispose() => _rig.Dispose();

    // -- helpers --------------------------------------------------------------------------------------

    /// <summary>Writes a raw pointer file into a workflow folder (counting tests only —
    /// the count is a directory listing, git state is irrelevant). Returns the folder.</summary>
    private string WritePointer(string taskType, string subFolder, string fileName)
    {
        var dir = Path.Combine(
            _rig.Root, RequestVaultStore.RootDirectory, taskType, "Workflow", subFolder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, fileName), "data: some/request/path\n");
        return dir;
    }

    private RequestBacklogCounterService Build(
        Func<string, CancellationToken, Task<int>>? countOverride = null,
        bool enabled = true) =>
        new(_counters, _rig.Store, _rig.Service,
            clock: () => _now, logger: NullLogger<RequestBacklogCounterService>.Instance,
            enabled: enabled, countOverride: countOverride);

    /// <summary>Bounded poll — the event-driven refresh is fire-and-forget
    /// (single-flight); waits until the tile shows the EXPECTED value.</summary>
    private async Task<int?> ProbeAsync(string tileId, int expected, int attempts = 50)
    {
        for (var i = 0; i < attempts; i++)
        {
            var cached = await _counters.GetAllAsync();
            if (cached.TryGetValue(tileId, out var entry) && entry.Value == expected)
                return entry.Value;
            await Task.Delay(100);
        }
        return null;
    }

    // -- counting (§5.6/§16: top-level *.ptr across stages 01+02+03) ------------------------------------

    [Fact]
    public async Task Backlog_CountsTopLevelPointers_ZeroOneMany()
    {
        var service = Build();

        // Empty vault: a missing workflow folder is an EMPTY backlog (0), not an error.
        await service.RefreshAllAsync();
        Assert.Equal(0, (await _counters.GetAllAsync())["mail"].Value);
        Assert.Equal(0, (await _counters.GetAllAsync())["teams"].Value);

        // One pointer…
        WritePointer("Mails", RequestVaultStore.RequestedFolder, "2026-12-24-00001" + RequestVaultStore.PointerExtension);
        await service.RefreshAllAsync();
        Assert.Equal(1, (await _counters.GetAllAsync())["mail"].Value);

        // …n pointers — and only the counted type moves (teams stays 0).
        WritePointer("Mails", RequestVaultStore.RequestedFolder, "2026-12-24-00002" + RequestVaultStore.PointerExtension);
        WritePointer("Mails", RequestVaultStore.RequestedFolder, "2026-12-24-00003" + RequestVaultStore.PointerExtension);
        await service.RefreshAllAsync();
        var cached = await _counters.GetAllAsync();
        Assert.Equal(3, cached["mail"].Value);
        Assert.Equal(0, cached["teams"].Value);
        Assert.False(cached["mail"].Stale);
    }

    // -- Wave 9 (§5.1/§16): CountAllBacklog is the FULL type union -------------------------------------

    [Fact]
    public void CountAllBacklog_FreshVault_ReturnsTheFullTypeUnion()
    {
        var service = Build();

        var counts = service.CountAllBacklog();

        // The code-registered types are ALWAYS reported — a missing folder is a 0
        // backlog, never a missing icon (the §5.1 icon row renders every known type
        // on a fresh vault; an empty icon row is a bug, §16 Wave 9).
        foreach (var taskType in TaskTypeNames.Known)
            Assert.Contains(taskType, counts.Keys);

        // …and so are the collector-seeder defaults (graph + Wave 7a jira/gitlab).
        foreach (var taskType in RequestCollectorConfigSeeder.SeededTaskTypes)
            Assert.Contains(taskType, counts.Keys);

        // Nothing else sneaks in on a fresh vault: registry ∪ seeder, exactly.
        var expected = TaskTypeNames.Known
            .Concat(RequestCollectorConfigSeeder.SeededTaskTypes)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Equal(expected, counts.Keys.ToHashSet(StringComparer.Ordinal));

        // Every count is an honest 0 (no folders exist yet).
        Assert.All(counts.Values, v => Assert.Equal(0, v));
    }

    [Fact]
    public void CountAllBacklog_PresentFolder_JoinsTheUnion()
    {
        var service = Build();
        WritePointer("CustomType", RequestVaultStore.RequestedFolder,
            "2026-12-24-00001" + RequestVaultStore.PointerExtension);

        var counts = service.CountAllBacklog();

        // An externally registered type appears with its real backlog…
        Assert.Equal(1, counts["CustomType"]);
        // …while the union stays complete (present folders ADD, never replace).
        foreach (var taskType in TaskTypeNames.Known)
            Assert.Contains(taskType, counts.Keys);
        foreach (var taskType in RequestCollectorConfigSeeder.SeededTaskTypes)
            Assert.Contains(taskType, counts.Keys);
    }

    [Fact]
    public async Task Backlog_ExcludesFailedQuarantineAndForeignFiles()
    {
        var service = Build();
        var folder = RequestVaultStore.RequestedFolder;
        WritePointer("Mails", folder, "2026-12-24-00001" + RequestVaultStore.PointerExtension);
        WritePointer("Mails", folder, "2026-12-24-00002" + RequestVaultStore.PointerExtension);
        // The _failed/ quarantine is a SUBFOLDER — inert until a human moves it back
        // (§6.10) and must NOT inflate the tile.
        WritePointer("Mails", RequestVaultStore.FailedSubfolder, "2026-12-24-00003" + RequestVaultStore.PointerExtension);
        // Foreign names/extensions are ignored.
        WritePointer("Mails", folder, "notes.txt");
        WritePointer("Mails", folder, "README.md");
        WritePointer("Mails", folder, "backup.ptr.bak");

        await service.RefreshAllAsync();

        Assert.Equal(2, (await _counters.GetAllAsync())["mail"].Value);
    }

    // -- pending = 01+02+03 pointer sum (§16, 2027-01-01: supersedes the 01-only definition) ------------

    [Fact]
    public async Task Pending_SumsTopLevelPointers_AcrossAllThreeStages()
    {
        var service = Build();

        // 1 pointer in 01 + 2 in 02 + 3 in 03 → the tile shows 6: every NON-TERMINAL
        // request is pending, whatever stage its pointer sits in (the proposer moves
        // pointers 01→02 once actions are filed — a 01-only count showed 0 while 94
        // requests awaited review, the user-reported misleading zero).
        WritePointer("Mails", RequestVaultStore.RequestedFolder,
            "2026-12-24-00001" + RequestVaultStore.PointerExtension);
        WritePointer("Mails", RequestVaultStore.ProposedFolder,
            "2026-12-24-00002" + RequestVaultStore.PointerExtension);
        WritePointer("Mails", RequestVaultStore.ProposedFolder,
            "2026-12-24-00003" + RequestVaultStore.PointerExtension);
        WritePointer("Mails", RequestVaultStore.ApprovedFolder,
            "2026-12-24-00004-action-01" + RequestVaultStore.PointerExtension);
        WritePointer("Mails", RequestVaultStore.ApprovedFolder,
            "2026-12-24-00005-action-01" + RequestVaultStore.PointerExtension);
        WritePointer("Mails", RequestVaultStore.ApprovedFolder,
            "2026-12-24-00006-action-01" + RequestVaultStore.PointerExtension);

        await service.RefreshAllAsync();

        Assert.Equal(6, (await _counters.GetAllAsync())["mail"].Value);
    }

    [Fact]
    public async Task Pending_ExcludesQuarantineSubfolders_InEveryStage()
    {
        var service = Build();
        WritePointer("Mails", RequestVaultStore.RequestedFolder,
            "2026-12-24-00001" + RequestVaultStore.PointerExtension);
        // Quarantine subfolders UNDER any stage folder are inert until a human moves
        // them back (§6.10) — the dead-letter slot of 03 excluded the same way.
        WritePointer("Mails",
            RequestVaultStore.RequestedFolder + "/" + RequestVaultStore.FailedSubfolder,
            "2026-12-24-00002" + RequestVaultStore.PointerExtension);
        WritePointer("Mails",
            RequestVaultStore.ProposedFolder + "/" + RequestVaultStore.FailedSubfolder,
            "2026-12-24-00003" + RequestVaultStore.PointerExtension);
        WritePointer("Mails",
            RequestVaultStore.ApprovedFolder + "/" + RequestVaultStore.DeadLetterSubfolder,
            "2026-12-24-00004-action-01" + RequestVaultStore.PointerExtension);

        await service.RefreshAllAsync();

        Assert.Equal(1, (await _counters.GetAllAsync())["mail"].Value);
    }

    [Fact]
    public async Task Pending_MissingStageFolders_ContributeZero()
    {
        var service = Build();
        // ONLY 02 exists — the missing 01/03 stage folders contribute 0 (never errors).
        WritePointer("Teams", RequestVaultStore.ProposedFolder,
            "2026-12-24-00001" + RequestVaultStore.PointerExtension);

        await service.RefreshAllAsync();

        var cached = await _counters.GetAllAsync();
        Assert.Equal(1, cached["teams"].Value);
        Assert.Equal(0, cached["mail"].Value); // no folders at all → honest 0
    }

    // -- cache shape (§16: source=pipeline:<Typ>, stale=0) ----------------------------------------------

    [Fact]
    public async Task Backlog_WritesTileCache_WithPipelineSource()
    {
        var service = Build();
        await service.RefreshAllAsync();

        var cached = await _counters.GetAllAsync();
        Assert.Equal(0, cached["mail"].Value);
        Assert.Equal(0, cached["teams"].Value);
        Assert.False(cached["mail"].Stale);
        Assert.False(cached["teams"].Stale);

        var sources = await _counters.GetSourcesAsync();
        Assert.Equal("pipeline:Mails", sources["mail"]);
        Assert.Equal("pipeline:Teams", sources["teams"]);

        // The static mapping is the documented tile↔type pair (§5.6) and every task
        // type is a valid vault folder name (§6.10 TaskTypeNames).
        Assert.Equal("Mails", RequestBacklogCounterService.TileToTaskType["mail"]);
        Assert.Equal("Teams", RequestBacklogCounterService.TileToTaskType["teams"]);
        Assert.All(RequestBacklogCounterService.TileToTaskType.Values,
            t => Assert.True(TaskTypeNames.IsValid(t)));
        Assert.Equal(RequestBacklogCounterService.TileToTaskType.Keys.OrderBy(k => k, StringComparer.Ordinal),
            RequestBacklogCounterService.OwnedTileIds.OrderBy(k => k, StringComparer.Ordinal));
    }

    // -- startup refresh ---------------------------------------------------------------------------------

    [Fact]
    public async Task Backlog_StartupRefresh_PopulatesCache()
    {
        WritePointer("Teams", RequestVaultStore.RequestedFolder,
            "2026-12-24-00001" + RequestVaultStore.PointerExtension);

        using var cts = new CancellationTokenSource();
        var service = Build();
        await service.StartAsync(cts.Token); // ExecuteAsync: the initial sweep
        try
        {
            // The startup refresh runs in the background — bounded poll (both tiles).
            Assert.Equal(1, await ProbeAsync("teams", 1));
            Assert.Equal(0, await ProbeAsync("mail", 0));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    // -- event-driven refresh (§5.6: "refreshed with every pipeline transition") ---------------------------

    [Fact]
    public async Task Backlog_PipelineTransitions_KeepTilesFresh_ThroughAllStages()
    {
        var service = Build();
        await service.RefreshAllAsync(); // prime: mail=0, teams=0
        Assert.Equal(0, (await _counters.GetAllAsync())["mail"].Value);

        // Manual intake lands in 01 — the tile follows (event-driven, fire-and-forget).
        var created = await _rig.CreateAsync("Mails", "Unread inbox message");
        Assert.Equal(1, await ProbeAsync("mail", 1));

        // The proposer transition moves the pointer 01 → 02 — the request is STILL
        // PENDING (02 pointers count), so the tile HOLDS at 1 (superseded 10E-c
        // semantics dropped it to 0 — the misleading zero the §16 row of 2027-01-01
        // fixes). An explicit re-count makes the assertion deterministic; the move's
        // publish is proven event-driven in the cross-type test below.
        await _rig.Service.ProposeAsync("Mails", created.Id,
            [new ProposeActionInput("NoAction", "seed")]);
        await service.RefreshAllAsync();
        Assert.Equal(1, (await _counters.GetAllAsync())["mail"].Value);

        // Let any in-flight event-driven refresh from the transitions above drain so
        // the reject-triggered one is NOT single-flight-skipped (same settle pattern
        // as the kill-switch test below).
        await Task.Delay(200);

        // Reject deletes the 02 pointer (the request is terminal — §6.10) — the tile
        // drops to 0 EVENT-DRIVEN: no explicit refresh call, the Updated seam fires it.
        // (The 03-stage count is covered by Pending_SumsTopLevelPointers_AcrossAllThreeStages;
        // the approve move's publish by the cross-type test below.)
        await _rig.Service.RejectAsync("Mails", created.Id);
        Assert.Equal(0, await ProbeAsync("mail", 0));
    }

    [Fact]
    public async Task Backlog_StageMoves_PublishUpdated_OtherTilesRefreshWithoutSafetyNet()
    {
        var service = Build();
        await service.RefreshAllAsync(); // prime: all tiles 0

        // Create + let its event-driven refresh fully settle, so NO refresh is in
        // flight when the staleness below is set up (single-flight would otherwise
        // skip the trigger under test).
        var created = await _rig.CreateAsync("Mails", "Move probe");
        Assert.Equal(1, await ProbeAsync("mail", 1));
        await Task.Delay(250);

        // A Teams pointer in 02 written AFTER every refresh — the cache is stale BY
        // CONSTRUCTION (teams=0; no transition has fired since).
        WritePointer("Teams", RequestVaultStore.ProposedFolder,
            "2026-12-24-00001" + RequestVaultStore.PointerExtension);
        Assert.Equal(0, (await _counters.GetAllAsync())["teams"].Value);

        // The Mails 01 → 02 move publishes "proposed" — the fire-and-forget refresh
        // recomputes ALL tiles: teams must pick up its 02 pointer WITHOUT waiting for
        // the 60 s safety net. If the move ever stops publishing, teams stays 0 here
        // and this probe times out.
        await _rig.Service.ProposeAsync("Mails", created.Id,
            [new ProposeActionInput("NoAction", "seed")]);
        Assert.Equal(1, await ProbeAsync("teams", 1));

        // …and the moved request itself stays counted (it lives in 02 now).
        Assert.Equal(1, await ProbeAsync("mail", 1));

        // Let the propose-triggered refresh fully drain (its jira_new enumeration
        // must not race the raw write below), then make jira_new stale the same way.
        await Task.Delay(250);

        // Same proof for the 02 → 03 APPROVE move: a JiraTickets pointer in 03 written
        // after the last refresh (jira_new=0 stale), then the approve must refresh it.
        WritePointer("JiraTickets", RequestVaultStore.ApprovedFolder,
            "2026-12-24-00001-action-01" + RequestVaultStore.PointerExtension);
        Assert.Equal(0, (await _counters.GetAllAsync())["jira_new"].Value);

        await _rig.Service.ApproveAsync("Mails", created.Id, null);
        Assert.Equal(1, await ProbeAsync("jira_new", 1));

        // The approved request stays pending (its action pointer lives in 03 now).
        Assert.Equal(1, await ProbeAsync("mail", 1));
    }

    // -- stale path (§5.6: last value kept + stale indicator) -------------------------------------------------

    [Fact]
    public async Task Backlog_CountFailure_KeepsLastValueAndMarksStale()
    {
        WritePointer("Mails", RequestVaultStore.RequestedFolder,
            "2026-12-24-00001" + RequestVaultStore.PointerExtension);
        var healthy = Build();
        await healthy.RefreshAllAsync();
        var before = (await _counters.GetAllAsync())["mail"];
        Assert.Equal(1, before.Value);
        Assert.False(before.Stale);

        // A counting failure (the countOverride seam — §13) keeps the last value,
        // FetchedAt AND the source, and flips stale — per type: teams fails too,
        // but the mail row above proves the value survives.
        var failing = Build(countOverride: (_, _) => throw new IOException("disk gone"));
        await failing.RefreshAllAsync();

        var after = (await _counters.GetAllAsync())["mail"];
        Assert.Equal(1, after.Value);
        Assert.True(after.Stale);
        Assert.Equal(before.FetchedAt, after.FetchedAt);
        Assert.Equal("pipeline:Mails", (await _counters.GetSourcesAsync())["mail"]);

        // A recovery clears the stale flag again.
        await healthy.RefreshAllAsync();
        var recovered = (await _counters.GetAllAsync())["mail"];
        Assert.Equal(1, recovered.Value);
        Assert.False(recovered.Stale);
    }

    [Fact]
    public async Task Backlog_CountFailure_WithoutCacheEntry_WritesUnknownStale()
    {
        // Nothing cached yet when the count fails: an honest UNKNOWN (null + stale),
        // not a silent skip — /api/state then renders the stale placeholder.
        var failing = Build(countOverride: (_, _) => throw new IOException("disk gone"));
        await failing.RefreshAllAsync();

        var cached = await _counters.GetAllAsync();
        Assert.Null(cached["mail"].Value);
        Assert.True(cached["mail"].Stale);
        Assert.Equal("pipeline:Teams", (await _counters.GetSourcesAsync())["teams"]);
    }

    // -- kill-switch (§16 hermeticity: registered but inert) ---------------------------------------------------

    [Fact]
    public async Task Backlog_KillSwitch_ServiceStaysRegisteredButInert()
    {
        var service = Build(enabled: false);
        Assert.False(service.Enabled);

        using var cts = new CancellationTokenSource();
        await service.StartAsync(cts.Token); // ExecuteAsync returns immediately
        await service.StopAsync(CancellationToken.None);

        // A transition fires NOTHING (the handler is not subscribed when disabled).
        await _rig.CreateAsync("Mails", "Would have counted");
        await Task.Delay(300); // let any stray fire-and-forget land, then assert absence

        var cached = await _counters.GetAllAsync();
        Assert.DoesNotContain("mail", cached.Keys);
        Assert.DoesNotContain("teams", cached.Keys);
    }
}
