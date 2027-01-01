using System.Text.Json;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Storage.Vault;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Eva.Tests;

/// <summary>
/// Phase 10E-a — the request collector engine: config validation (valid/invalid/
/// folder-mismatch), the adapter registry skip discipline (graph not registered yet,
/// unknown adapter), the <c>Data/.seen.json</c> dedup index (fresh write, retention
/// prune, corrupt → rebuild, dedup filter), the manual no-op adapter, the idempotent
/// config seeder (user edits never touched), the <c>collector</c> log actor, the
/// per-type poll due-gate with config reload every tick, and the kill-switch.
/// Production code paths (real vault, real pipeline, real seen-index files) — no
/// models, no cloud (§13 MockProvider discipline).
/// </summary>
public sealed class RequestCollectorTests : IDisposable
{
    private readonly RequestTestRig _rig = new();
    private readonly FakeCollectorAdapter _fake = new();

    private RequestCollectorService Collector => _collector ??= new RequestCollectorService(
        _rig.Vault, _rig.Service,
        new RequestCollectorRegistry([_fake, new ManualRequestCollector()]),
        _rig.Store,
        clock: () => _rig.Now);
    private RequestCollectorService? _collector;

    public void Dispose() => _rig.Dispose();

    // -- config validation (§6.10: invalid configs are logged and skipped) ------------------------

    [Fact]
    public async Task Scan_InvalidConfig_IsSkipped_AndTheScanContinues()
    {
        await WriteConfigAsync("Broken", "{ not json at all");
        await WriteConfigAsync("NoAdapter", """{"taskType": "NoAdapter"}""");
        await WriteConfigAsync("UnknownAdapter", """{"taskType": "UnknownAdapter", "adapter": "jira-ish"}""");
        await WriteConfigAsync("GoodType", """{"taskType": "GoodType", "adapter": "custom"}""");
        _fake.Provider = _ => new CollectedRequests
        {
            Items = [new CollectedRequest("custom:evt:1", "Collected fine")],
        };

        var summary = await Collector.CollectScanAsync();

        Assert.Equal(4, summary.TypesScanned);
        Assert.Equal(1, summary.TypesPolled); // only the valid config polled
        Assert.Equal(1, summary.Created);
        Assert.Equal(1, await CountRequestsAsync("GoodType"));
    }

    [Fact]
    public async Task Scan_FolderNameTaskTypeMismatch_IsSkipped()
    {
        // config.json lives under "FolderA" but declares taskType "FolderB" — the
        // folder name is canonical (PascalCase guard, §6.10); mismatch = skip.
        await WriteConfigAsync("FolderA", """{"taskType": "FolderB", "adapter": "custom"}""");
        _fake.Provider = _ => new CollectedRequests
        {
            Items = [new CollectedRequest("custom:evt:1", "Never filed")],
        };

        var summary = await Collector.CollectScanAsync();

        Assert.Equal(1, summary.TypesScanned);
        Assert.Equal(0, summary.TypesPolled);
        Assert.Equal(0, summary.Created);
        Assert.Empty(_fake.Calls);
    }

    [Fact]
    public async Task Scan_FolderWithoutConfig_IsSilentlySkipped()
    {
        // Producer folders (Voice/WikiDraft/TodoFollowUp) carry no config.json —
        // not a collector type, no warning-worthy log, no poll.
        await _rig.Service.CreateAsync(new CreateRequestInput("Voice", "x", null, null, null, null));

        var summary = await Collector.CollectScanAsync();

        Assert.Equal(1, summary.TypesScanned);
        Assert.Equal(0, summary.TypesPolled);
    }

    // -- registry skip discipline (graph not registered until 10E-b) ------------------------------

    [Fact]
    public async Task Scan_UnregisteredGraphAdapter_IsLoggedAndSkipped_RestKeepsRunning()
    {
        await WriteConfigAsync("Mails", """{"taskType": "Mails", "adapter": "graph", "pollIntervalMinutes": 60}""");
        await WriteConfigAsync("Custom", """{"taskType": "Custom", "adapter": "custom"}""");
        _fake.Provider = _ => new CollectedRequests
        {
            Items = [new CollectedRequest("custom:evt:1", "Still works")],
        };

        var summary = await Collector.CollectScanAsync();

        Assert.Equal(2, summary.TypesScanned);
        Assert.Equal(1, summary.TypesPolled); // Mails skipped, Custom polled
        Assert.Equal(1, summary.Created);
        Assert.Single(_fake.Calls);
    }

    [Fact]
    public async Task Scan_RegisteredAdapterNameWithoutImplementation_IsSkipped()
    {
        // "jira" is a valid config adapter (§6.10) but has no v1 implementation —
        // the registry resolves it to nothing: logged skip, never a crash.
        await WriteConfigAsync("Jira", """{"taskType": "Jira", "adapter": "jira"}""");

        var summary = await Collector.CollectScanAsync();

        Assert.Equal(1, summary.TypesScanned);
        Assert.Equal(0, summary.TypesPolled);
        Assert.Equal(0, summary.Created);
    }

    // -- .seen.json dedup (§6.10/SPECS2 §5.1.1) ------------------------------------------------------

    [Fact]
    public async Task SeenIndex_FreshWrite_FiltersTheSameEventOnTheNextPass()
    {
        await WriteConfigAsync("Mails", """{"taskType": "Mails", "adapter": "custom"}""");
        _fake.Provider = _ => new CollectedRequests
        {
            Items =
            [
                new CollectedRequest("graph:inbox:42", "First", SenderName: "alice@x.io"),
                new CollectedRequest("graph:inbox:43", "Second"),
            ],
        };

        var first = await Collector.CollectScanAsync();
        Assert.Equal(2, first.Created);

        // The index exists, maps externalId → requestId + seenAt.
        var seen = await ReadSeenAsync("Mails");
        Assert.Equal(2, seen.Count);
        foreach (var key in new[] { "graph:inbox:42", "graph:inbox:43" })
        {
            Assert.True(seen.ContainsKey(key));
            Assert.True(RequestIds.IsValid(seen[key].RequestId));
            Assert.Equal(_rig.Now, seen[key].SeenAt);
        }

        // The event source reports the SAME items again — dedup must filter them.
        _rig.Now = _rig.Now.AddMinutes(61); // past the 60-min default poll interval
        var second = await Collector.CollectScanAsync();
        Assert.Equal(2, second.ItemsCollected); // adapter items seen…
        Assert.Equal(0, second.Created);        // …but all filtered before filing
        Assert.Equal(2, _fake.Calls.Count);
        Assert.Equal(2, await CountRequestsAsync("Mails"));

        // A genuinely NEW event still gets filed alongside.
        _fake.Provider = _ => new CollectedRequests
        {
            Items = [new CollectedRequest("graph:inbox:44", "Third")],
        };
        _rig.Now = _rig.Now.AddMinutes(61);
        var third = await Collector.CollectScanAsync();
        Assert.Equal(1, third.Created);
        Assert.Equal(3, await CountRequestsAsync("Mails"));
    }

    [Fact]
    public async Task SeenIndex_RetentionPrunesEntriesOlderThanTheWindow()
    {
        await WriteConfigAsync("Mails", """{"taskType": "Mails", "adapter": "custom"}""");

        // A stale entry (91 days old) + a fresh one (yesterday).
        var stale = RequestSeenIndex.Serialize(new Dictionary<string, SeenEntry>
        {
            ["graph:inbox:old"] = new SeenEntry("2026-01-01-00001", _rig.Now.AddDays(-91)),
            ["graph:inbox:fresh"] = new SeenEntry("2026-01-02-00001", _rig.Now.AddDays(-1)),
        });
        await WriteSeenRawAsync("Mails", stale);

        _fake.Provider = _ => new CollectedRequests
        {
            Items = [new CollectedRequest("custom:evt:new", "New one")],
        };
        await Collector.CollectScanAsync();

        var seen = await ReadSeenAsync("Mails");
        Assert.DoesNotContain("graph:inbox:old", seen.Keys); // pruned (> 90 days)
        Assert.Contains("graph:inbox:fresh", seen.Keys);     // still within the window
        Assert.Contains("custom:evt:new", seen.Keys);        // the pass's own entry
    }

    [Fact]
    public async Task SeenIndex_CorruptFile_RebuildsFromRecentMetadata()
    {
        await WriteConfigAsync("Mails", """{"taskType": "Mails", "adapter": "custom"}""");

        // A request exists in the vault (externalId graph:inbox:42) — its metadata.json
        // is the rebuild source.
        await _rig.Service.CreateAsync(new CreateRequestInput(
            "Mails", "Existing", null, null, "graph:inbox:42", null));

        // The index is corrupt garbage.
        await WriteSeenRawAsync("Mails", "{ this is not json");

        // The adapter re-reports the SAME event — the rebuild must recognize it as seen.
        _fake.Provider = _ => new CollectedRequests
        {
            Items = [new CollectedRequest("graph:inbox:42", "Duplicate of the existing one")],
        };
        var summary = await Collector.CollectScanAsync();

        Assert.Equal(0, summary.Created);
        Assert.Equal(1, await CountRequestsAsync("Mails")); // no duplicate filed

        // The corrupt file healed: the rebuilt index carries the metadata entry.
        var seen = await ReadSeenAsync("Mails");
        Assert.Contains("graph:inbox:42", seen.Keys);
    }

    [Fact]
    public async Task SeenIndex_Rebuild_IgnoresMetadataOlderThanTheWindow()
    {
        await WriteConfigAsync("Mails", """{"taskType": "Mails", "adapter": "custom"}""");

        // A request whose createdAt is 100 days old — outside the rebuild window.
        _rig.Now = new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.FromHours(1));
        await _rig.Service.CreateAsync(new CreateRequestInput(
            "Mails", "Ancient", null, null, "graph:inbox:ancient", null) with
        {
            CreatedAt = _rig.Now.AddDays(-100),
        });

        _fake.Provider = _ => new CollectedRequests
        {
            Items = [new CollectedRequest("graph:inbox:ancient", "Old event, re-reported")],
        };
        var summary = await Collector.CollectScanAsync();

        // Beyond retention the event counts as new again (the documented prune
        // semantics: the index only guarantees the last 90 days).
        Assert.Equal(1, summary.Created);
        Assert.Equal(2, await CountRequestsAsync("Mails"));
    }

    // -- manual adapter (no-op poller) ------------------------------------------------------------------

    [Fact]
    public async Task ManualAdapter_IsAValidNoOpPoller()
    {
        var manual = new ManualRequestCollector();
        Assert.Equal("manual", manual.AdapterId);

        var result = await manual.CollectAsync(new TaskTypeConfig("Mails", "manual", null,
            new Dictionary<string, string>()));
        Assert.Empty(result.Items);

        // And a config with adapter "manual" polls without error spam.
        await WriteConfigAsync("Inbox", """{"taskType": "Inbox", "adapter": "manual"}""");
        var summary = await Collector.CollectScanAsync();
        Assert.Equal(1, summary.TypesPolled);
        Assert.Equal(0, summary.Created);
    }

    // -- seeder (idempotent, user-owned configs never touched) ---------------------------------------

    [Fact]
    public async Task Seeder_WritesTheV1Defaults_Once()
    {
        var seeder = new RequestCollectorConfigSeeder(_rig.Vault);

        Assert.Equal(6, await seeder.SeedDefaultsAsync()); // Mails + Teams + WorkLogSubmission (Wave 6) + JiraTickets + RoadmapReady + GitLab (Wave 7a)

        var mails = await File.ReadAllTextAsync(
            _rig.Vault.Resolve("requests/Mails/config.json"));
        var teams = await File.ReadAllTextAsync(
            _rig.Vault.Resolve("requests/Teams/config.json"));

        // The seeds are valid configs (§6.10 contract) — Mails 60 min, Teams 10 min.
        var mailsConfig = TaskTypeConfig.TryParse(mails);
        Assert.NotNull(mailsConfig);
        Assert.Equal("Mails", mailsConfig!.TaskType);
        Assert.Equal("graph", mailsConfig.Adapter);
        Assert.Equal(60, mailsConfig.PollIntervalMinutes);

        var teamsConfig = TaskTypeConfig.TryParse(teams);
        Assert.NotNull(teamsConfig);
        Assert.Equal("Teams", teamsConfig!.TaskType);
        Assert.Equal("graph", teamsConfig.Adapter);
        Assert.Equal(10, teamsConfig.PollIntervalMinutes);

        // 10E-b: the graph adapter's REQUIRED settings ride the seeds — kind
        // (mail/teams) + the attachment size limit (default 25, as a STRING).
        Assert.Equal("mail", mailsConfig.Settings["kind"]);
        Assert.Equal("25", mailsConfig.Settings["maxAttachmentMb"]);
        Assert.Equal("teams", teamsConfig.Settings["kind"]);
        Assert.Equal("25", teamsConfig.Settings["maxAttachmentMb"]);

        // The MAIL seed carries the received-date window default (fresh-vault
        // visibility); the Teams seed does NOT (chat freshness is the read point).
        Assert.Equal("21", mailsConfig.Settings["maxAgeDays"]);
        Assert.False(teamsConfig.Settings.ContainsKey("maxAgeDays"));

        // No secrets in the seeds (§6.10/§6.9) — the adapter resolves credentials
        // through sign-in, never through the config.
        Assert.DoesNotContain("token", mails, StringComparison.OrdinalIgnoreCase);

        // Wave 6: the built-in daily collector's config is seeded too (§6.10
        // WorkLogSubmission) — adapter marker "worklog", the default local hour
        // (18:00), the wiki report target and the attachment cap. NO poll interval:
        // the daily cadence is the hour gate.
        var worklog = await File.ReadAllTextAsync(
            _rig.Vault.Resolve("requests/WorkLogSubmission/config.json"));
        var wlConfig = TaskTypeConfig.TryParse(worklog);
        Assert.NotNull(wlConfig);
        Assert.Equal("WorkLogSubmission", wlConfig!.TaskType);
        Assert.Equal("worklog", wlConfig.Adapter);
        Assert.Null(wlConfig.PollIntervalMinutes); // no poll interval — the hour gate drives the cadence
        Assert.Equal("18:00", wlConfig.Settings["hour"]);
        Assert.Equal("wiki", wlConfig.Settings["reportTarget"]);
        Assert.Equal("25", wlConfig.Settings["maxAttachmentMb"]);

        // Wave 7a (§14.1 row 7): the JIRA seeds carry the four §5.5 saved views as a
        // JSON-object STRING (the only structured shape TaskTypeConfig keeps) + the
        // RoadmapReady example view; the GitLab seed starts with an EMPTY project list
        // (the user fills it in). No secrets in any seed (§6.10/§9).
        var jiraTickets = await File.ReadAllTextAsync(
            _rig.Vault.Resolve("requests/JiraTickets/config.json"));
        var jtConfig = TaskTypeConfig.TryParse(jiraTickets);
        Assert.NotNull(jtConfig);
        Assert.Equal("JiraTickets", jtConfig!.TaskType);
        Assert.Equal("jira", jtConfig.Adapter);
        Assert.Equal(60, jtConfig.PollIntervalMinutes);
        var jtViews = JiraCollectorSettings.ParseViews(jtConfig.Settings, out var jtErr);
        Assert.Null(jtErr);
        Assert.Equal(4, jtViews.Count);
        Assert.Equal(
            "project = MP AND labels = Veracode AND statusCategory != \"Done\"",
            jtViews["veracode-open"]);
        Assert.Equal(
            "project = MP AND assignee is EMPTY AND statusCategory != \"Done\"",
            jtViews["mp-unassigned"]);
        Assert.Equal(
            "project = MP AND sprint in openSprints() AND \"Epic Link\" is EMPTY AND statusCategory != \"Done\"",
            jtViews["sprint-no-epic"]);
        Assert.Equal(
            "project = MP AND issuetype = Blocker AND resolution = Unresolved",
            jtViews["unresolved-blocker"]);

        var roadmap = await File.ReadAllTextAsync(
            _rig.Vault.Resolve("requests/RoadmapReady/config.json"));
        var rmConfig = TaskTypeConfig.TryParse(roadmap);
        Assert.NotNull(rmConfig);
        Assert.Equal("RoadmapReady", rmConfig!.TaskType);
        Assert.Equal("jira", rmConfig.Adapter);
        Assert.Equal(120, rmConfig.PollIntervalMinutes);
        var rmViews = JiraCollectorSettings.ParseViews(rmConfig.Settings, out var rmErr);
        Assert.Null(rmErr);
        Assert.Single(rmViews);

        var gitlab = await File.ReadAllTextAsync(
            _rig.Vault.Resolve("requests/GitLab/config.json"));
        var glConfig = TaskTypeConfig.TryParse(gitlab);
        Assert.NotNull(glConfig);
        Assert.Equal("GitLab", glConfig!.TaskType);
        Assert.Equal("gitlab", glConfig.Adapter);
        Assert.Equal(120, glConfig.PollIntervalMinutes);
        Assert.Equal("", glConfig.Settings["projects"]); // empty until the user fills it in
        Assert.Equal("30", glConfig.Settings["ageDays"]);
        Assert.DoesNotContain("token", gitlab, StringComparison.OrdinalIgnoreCase); // no secrets (§9)
    }

    [Fact]
    public async Task Seeder_IsIdempotent_AndNeverOverwritesUserEdits()
    {
        var seeder = new RequestCollectorConfigSeeder(_rig.Vault);
        Assert.Equal(6, await seeder.SeedDefaultsAsync()); // Mails + Teams + WorkLogSubmission (Wave 6) + JiraTickets + RoadmapReady + GitLab (Wave 7a)

        // The user edits the Mails config (different adapter + interval + settings).
        var edited = """{"taskType": "Mails", "adapter": "manual", "pollIntervalMinutes": 5, "settings": {"folder": "Archive"}}""";
        await File.WriteAllTextAsync(_rig.Vault.Resolve("requests/Mails/config.json"), edited);

        Assert.Equal(0, await seeder.SeedDefaultsAsync()); // second run: no-op
        Assert.Equal(0, await seeder.SeedDefaultsAsync()); // …and still a no-op

        Assert.Equal(edited, await File.ReadAllTextAsync(
            _rig.Vault.Resolve("requests/Mails/config.json"))); // user edit intact
    }

    // -- log actor (§6.10 actor list) -------------------------------------------------------------------

    [Fact]
    public async Task LogActor_CollectorPathIsCollector_ManualIntakeEndpointIsUser()
    {
        await WriteConfigAsync("Mails", """{"taskType": "Mails", "adapter": "custom"}""");
        _fake.Provider = _ => new CollectedRequests
        {
            Items = [new CollectedRequest("custom:evt:1", "Filed")],
        };
        await Collector.CollectScanAsync();

        // The collector path logs actor "collector" (passed explicitly by
        // RequestCollectorService — §6.10 actor list).
        var rows = await _rig.Service.ListAsync("Mails", null, null, 0, 10, CancellationToken.None);
        var record = Assert.Single(rows);
        var log = await _rig.Store.ReadLogAsync(record.Path);
        var created = Assert.Single(log, e => e.Event == "request.created");
        Assert.Equal(RequestLogEvent.ActorCollector, created.Actor);

        // The pipeline default (no explicit actor) is unchanged — "collector".
        var defaultActor = await _rig.Service.CreateAsync(
            new CreateRequestInput("Mails", "Default", null, null, null, null));
        Assert.Equal(RequestLogEvent.ActorCollector,
            Assert.Single(await _rig.Store.ReadLogAsync(defaultActor.DataPath),
                e => e.Event == "request.created").Actor);

        // Manual intake through the ENDPOINT logs "user" (a human action — lead
        // decision 10E-a review): the endpoint passes ActorUser explicitly.
        var manual = await _rig.Service.CreateAsync(
            new CreateRequestInput("Mails", "Manual", null, null, null, null),
            CancellationToken.None, RequestLogEvent.ActorUser);
        Assert.Equal(RequestLogEvent.ActorUser,
            Assert.Single(await _rig.Store.ReadLogAsync(manual.DataPath),
                e => e.Event == "request.created").Actor);
    }

    // -- poll due-gate + config reload (documented: re-read every tick) --------------------------------

    [Fact]
    public async Task PollInterval_DueGate_HoldsTheTypeUntilTheIntervalElapsed()
    {
        await WriteConfigAsync("Mails", """{"taskType": "Mails", "adapter": "custom"}""");
        _fake.Provider = _ => new CollectedRequests
        {
            Items = [new CollectedRequest("custom:evt:1", "One")],
        };

        await Collector.CollectScanAsync(); // due immediately (first attempt)
        Assert.Single(_fake.Calls);

        // 59 minutes later: inside the 60-min default interval → not due.
        _rig.Now = _rig.Now.AddMinutes(59);
        await Collector.CollectScanAsync();
        Assert.Single(_fake.Calls);

        // 61 minutes after the first attempt: due again.
        _rig.Now = _rig.Now.AddMinutes(2);
        await Collector.CollectScanAsync();
        Assert.Equal(2, _fake.Calls.Count);
    }

    [Fact]
    public async Task ConfigPollInterval_OverridesTheDefault()
    {
        await WriteConfigAsync("Teams", """{"taskType": "Teams", "adapter": "custom", "pollIntervalMinutes": 10}""");
        _fake.Provider = _ => CollectedRequests.Empty;

        await Collector.CollectScanAsync();
        Assert.Single(_fake.Calls);

        _rig.Now = _rig.Now.AddMinutes(9); // inside the 10-min interval
        await Collector.CollectScanAsync();
        Assert.Single(_fake.Calls);

        _rig.Now = _rig.Now.AddMinutes(1); // due at exactly 10
        await Collector.CollectScanAsync();
        Assert.Equal(2, _fake.Calls.Count);
    }

    [Fact]
    public async Task Configs_AreReloadedEveryTick_ANewFolderStartsCollecting()
    {
        _fake.Provider = _ => new CollectedRequests
        {
            Items = [new CollectedRequest("custom:evt:1", "One")],
        };

        // First tick: nothing configured.
        Assert.Equal(0, (await Collector.CollectScanAsync()).TypesScanned);

        // The user adds a task type (config.json only — §6.10 "no-code" criterion).
        await WriteConfigAsync("Fresh", """{"taskType": "Fresh", "adapter": "custom"}""");

        var summary = await Collector.CollectScanAsync();
        Assert.Equal(1, summary.TypesScanned);
        Assert.Equal(1, summary.Created);
    }

    // -- kill-switch + loop plumbing ---------------------------------------------------------------------

    [Fact]
    public void LoopService_ClampsTheConfiguredInterval()
    {
        var collector = Collector;
        Assert.Equal(TimeSpan.FromSeconds(60),
            new RequestCollectorLoopService(collector).Tick); // default
        Assert.Equal(TimeSpan.FromSeconds(1),
            new RequestCollectorLoopService(collector, scanSeconds: 0).Tick); // clamped up
        Assert.Equal(TimeSpan.FromSeconds(3600),
            new RequestCollectorLoopService(collector, scanSeconds: 999999).Tick); // clamped down
    }

    [Fact]
    public async Task LoopService_ScanOnce_DelegatesToTheScanPass()
    {
        await WriteConfigAsync("Mails", """{"taskType": "Mails", "adapter": "custom"}""");
        _fake.Provider = _ => new CollectedRequests
        {
            Items = [new CollectedRequest("custom:evt:1", "One")],
        };

        var summary = await new RequestCollectorLoopService(Collector).ScanOnceAsync();

        Assert.Equal(1, summary.Created);
        Assert.Equal(1, await CountRequestsAsync("Mails"));
    }

    [Fact]
    public async Task LoopService_DisabledFlag_NeverCollects()
    {
        // Kill-switch (requests:collectors:enabled=false — the test factory uses it):
        // the service stays registered but never runs a pass, so a due config never
        // collects behind a test's back.
        await WriteConfigAsync("Mails", """{"taskType": "Mails", "adapter": "custom"}""");
        _fake.Provider = _ => new CollectedRequests
        {
            Items = [new CollectedRequest("custom:evt:1", "One")],
        };

        var loop = new RequestCollectorLoopService(Collector, scanSeconds: 1, enabled: false);
        await loop.StartAsync(CancellationToken.None);
        await Task.Delay(TimeSpan.FromSeconds(2)); // several ticks would fire if enabled
        await loop.StopAsync(CancellationToken.None);

        Assert.Empty(_fake.Calls);
        Assert.Equal(0, await CountRequestsAsync("Mails"));
    }

    [Fact]
    public async Task CollectedItem_TimestampDrivesTheRequestReceivedDay()
    {
        await WriteConfigAsync("Mails", """{"taskType": "Mails", "adapter": "custom"}""");
        var receivedAt = _rig.Now.AddDays(-2);
        _fake.Provider = _ => new CollectedRequests
        {
            Items = [new CollectedRequest("graph:inbox:42", "Old mail", Timestamp: receivedAt)],
        };

        await Collector.CollectScanAsync();

        // The request lands under the RECEIVED day's id sequence (§6.10 per-type-per-day).
        var rows = await _rig.Service.ListAsync("Mails", null, null, 0, 10, CancellationToken.None);
        var row = Assert.Single(rows);
        Assert.StartsWith(receivedAt.ToString("yyyy-MM-dd"), row.Id, StringComparison.Ordinal);
        Assert.Equal("graph:inbox:42", row.ExternalId);

        // source.kind falls back to the config's adapter when the item carries none.
        var detail = await _rig.Service.GetAsync("Mails", row.Id, CancellationToken.None);
        Assert.NotNull(detail);
        Assert.Equal("custom", detail!.Request.Source.Kind);
        Assert.Equal(receivedAt, detail.Request.CreatedAt);
    }

    [Fact]
    public async Task ItemValidation_BrokenItemsAreSkippedNotFatal()
    {
        await WriteConfigAsync("Mails", """{"taskType": "Mails", "adapter": "custom"}""");
        _fake.Provider = _ => new CollectedRequests
        {
            Items =
            [
                new CollectedRequest("", "No externalId"),
                new CollectedRequest("custom:evt:2", "   "),          // blank subject
                new CollectedRequest("custom:evt:3", new string('x', RequestLimits.MaxSubjectLength + 1)),
                new CollectedRequest("custom:evt:4", "Valid"),
            ],
        };

        var summary = await Collector.CollectScanAsync();

        // Only the TRULY broken items skip (no externalId, blank subject). evt:3
        // (oversized subject) is FILED with a capped subject — review 10E-MAJOR: an
        // oversized item must never be rejected forever (it would stay unseen and be
        // re-collected + re-failed on every poll).
        Assert.Equal(2, summary.Created);
        var rows = await _rig.Service.ListAsync("Mails", null, null, 0, 10, CancellationToken.None);
        Assert.Equal(2, rows.Count);
        var valid = Assert.Single(rows, r => r.ExternalId == "custom:evt:4");
        Assert.Equal("Valid", valid.Subject);

        var cappedRow = Assert.Single(rows, r => r.ExternalId == "custom:evt:3");
        var capped = await _rig.Service.GetAsync("Mails", cappedRow.Id, CancellationToken.None);
        Assert.NotNull(capped);
        Assert.True(capped!.Request.Subject.Length <= RequestLimits.MaxSubjectLength);
        Assert.EndsWith("…", capped.Request.Subject, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateFromItem_OversizedSubjectAndBody_AreCappedAndFiled_NeverReFiled()
    {
        // Review 10E-MAJOR: the Teams adapter passes the FULL chat body and the mail
        // adapter an untruncated subject — an item over the domain limits used to
        // throw inside the create, get swallowed by the catch-all and stay UNSEEN:
        // re-collected + re-failed on EVERY poll (log spam, attachments re-downloaded
        // each cycle). The limits are now enforced HONESTLY before validation — the
        // item files with capped fields and the next pass dedups it.
        await WriteConfigAsync("Mails", """{"taskType": "Mails", "adapter": "custom"}""");
        var longSubject = new string('s', RequestLimits.MaxSubjectLength + 500);
        var longBody = new string('b', RequestLimits.MaxBodyLength + 4096);
        _fake.Provider = _ => new CollectedRequests
        {
            Items = [new CollectedRequest("custom:evt:big", longSubject, longBody)],
        };

        var first = await Collector.CollectScanAsync();
        Assert.Equal(1, first.Created); // filed DESPITE the limits — capped, not rejected

        var rows = await _rig.Service.ListAsync("Mails", null, null, 0, 10, CancellationToken.None);
        var row = Assert.Single(rows);
        Assert.Equal("custom:evt:big", row.ExternalId);

        var detail = await _rig.Service.GetAsync("Mails", row.Id, CancellationToken.None);
        Assert.NotNull(detail);

        // Subject: trimmed + ellipsis-capped INSIDE the limit (Teams-preview discipline).
        var subject = detail!.Request.Subject;
        Assert.True(subject.Length <= RequestLimits.MaxSubjectLength);
        Assert.EndsWith("…", subject, StringComparison.Ordinal);
        Assert.Equal(longSubject[..(RequestLimits.MaxSubjectLength - 1)], subject[..^1]);

        // Body: capped at the limit with an explicit truncation marker — the full
        // oversized body never reaches the vault.
        var markdown = await File.ReadAllTextAsync(
            Path.Combine(_rig.Root, detail.Request.DataPath, "request.md"));
        Assert.Contains(longBody[..(RequestLimits.MaxBodyLength - "\n…[truncated by Eva]".Length)],
            markdown, StringComparison.Ordinal);
        Assert.Contains("[truncated by Eva]", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain(longBody, markdown, StringComparison.Ordinal);

        // The next pass: the event is SEEN — never re-filed (no duplicate, no spam).
        _rig.Now = _rig.Now.AddMinutes(61);
        var second = await Collector.CollectScanAsync();
        Assert.Equal(1, second.ItemsCollected); // the adapter reports it again…
        Assert.Equal(0, second.Created);        // …but dedup filters it
        Assert.Equal(1, await CountRequestsAsync("Mails"));
    }

    [Fact]
    public async Task CreateFromItem_OversizedSenderName_IsCapped_NotRejectedForever()
    {
        // Same defect class as the MAJOR: the sender becomes the request's first
        // participant, and ValidateCreateInput caps participants at
        // RequestLimits.MaxParticipantLength — an oversized sender name would fail
        // forever (swallowed + re-collected on every poll). Capped instead.
        await WriteConfigAsync("Mails", """{"taskType": "Mails", "adapter": "custom"}""");
        _fake.Provider = _ => new CollectedRequests
        {
            Items =
            [
                new CollectedRequest("custom:evt:sender", "Sender cap",
                    SenderName: new string('n', RequestLimits.MaxParticipantLength + 100)),
            ],
        };

        var summary = await Collector.CollectScanAsync();
        Assert.Equal(1, summary.Created);

        var rows = await _rig.Service.ListAsync("Mails", null, null, 0, 10, CancellationToken.None);
        var row = Assert.Single(rows);
        var detail = await _rig.Service.GetAsync("Mails", row.Id, CancellationToken.None);
        var participant = Assert.Single(detail!.Request.Participants);
        Assert.Equal(RequestLimits.MaxParticipantLength, participant.Length);
        Assert.EndsWith("…", participant, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SeenIndex_StaleIndex_MergesMetadataEntries_NoDuplicateFiling()
    {
        // Review 10E-MINOR-1: the request-create commit and the seen-index save are
        // SEPARATE commits — a crash in between leaves a STALE (not corrupt) index
        // that parses fine. Trusting it would re-file the event (duplicate request).
        // metadata.json IS atomically visible (part of the create commit), so the
        // missing entry is derived from it and merged: no duplicate.
        await WriteConfigAsync("Mails", """{"taskType": "Mails", "adapter": "custom"}""");

        // The request exists (externalId graph:inbox:42) — its metadata.json is the
        // crash-window survivor…
        await _rig.Service.CreateAsync(new CreateRequestInput(
            "Mails", "Existing", null, null, "graph:inbox:42", null));

        // …but the seen index is STALE: the entry is missing (valid empty index —
        // parses fine, so the old code would trust it and re-file).
        await WriteSeenRawAsync("Mails", RequestSeenIndex.Serialize(
            new Dictionary<string, SeenEntry>()));

        _fake.Provider = _ => new CollectedRequests
        {
            Items = [new CollectedRequest("graph:inbox:42", "Duplicate of the existing one")],
        };
        var summary = await Collector.CollectScanAsync();

        Assert.Equal(0, summary.Created); // no duplicate — the merge recognized it
        Assert.Equal(1, await CountRequestsAsync("Mails"));

        // The durable index healed: the metadata-derived entry is now in .seen.json.
        var seen = await ReadSeenAsync("Mails");
        Assert.Contains("graph:inbox:42", seen.Keys);
    }

    [Fact]
    public async Task AttachmentWriteFailure_LoggedIntoTheRequestTrail_Review10EMinor3()
    {
        // Review 10E-MINOR-3: an attachment write failure used to leave NO durable
        // trace (the request files, the event stays SEEN, the log.jsonl stays silent).
        // The failed attempt is now recorded as collector.attachment_failed.
        await WriteConfigAsync("Mails", """{"taskType": "Mails", "adapter": "custom"}""");
        _fake.Provider = _ => new CollectedRequests
        {
            Items =
            [
                new CollectedRequest("custom:evt:att", "Attachment request",
                    Attachments: [new CollectedAttachment("report.pdf", "invoice"u8.ToArray())]),
            ],
        };

        // Deterministic failure injection: the Updated observer fires INSIDE the
        // create transition (before the collector writes the attachments) — it plants
        // a DIRECTORY with the attachment name; the atomic write-rename cannot target
        // a directory → the write throws → the collector's best-effort failure path.
        _rig.Service.Updated += payload =>
        {
            if (payload.Kind != "created" || payload.TaskType != "Mails")
                return;
            var sequence = int.Parse(payload.Id[11..], System.Globalization.CultureInfo.InvariantCulture);
            var dataPath = RequestVaultStore.DataFolderPath(payload.TaskType, _rig.Now, sequence);
            Directory.CreateDirectory(Path.Combine(_rig.Root, dataPath, "attachments", "report.pdf"));
        };

        var summary = await Collector.CollectScanAsync();

        // The request still files (the attachment is best-effort)…
        Assert.Equal(1, summary.Created);
        var rows = await _rig.Service.ListAsync("Mails", null, null, 0, 10, CancellationToken.None);
        var row = Assert.Single(rows);

        // …and the FAILED attempt is recorded in the request's log.jsonl (names +
        // sizes + error, never contents).
        var log = await _rig.Store.ReadLogAsync(row.Path);
        var failure = Assert.Single(log, e => e.Event == "collector.attachment_failed");
        Assert.Equal(RequestLogEvent.ActorCollector, failure.Actor);
        Assert.Contains("report.pdf", failure.Detail!, StringComparison.Ordinal);

        // The attachment itself is NOT on disk (the write failed)…
        Assert.False(File.Exists(Path.Combine(_rig.Root, row.Path, "attachments", "report.pdf")));

        // …but the audit line is committed (the working tree carries no log.jsonl
        // change — the cache.db-wal/shm churn inside the vault root is irrelevant
        // here, hence the targeted assertion).
        var status = await _rig.Vault.Git.StatusPorcelainAsync();
        Assert.DoesNotContain(status, s => s.Contains("log.jsonl", StringComparison.Ordinal));
    }

    [Fact]
    public void Config_NumericSettingValue_IsAccepted_AsItsRawText()
    {
        // Review 10E-NIT-2: a hand-written config naturally writes a NUMBER
        // ("maxAttachmentMb": 25) — TaskTypeConfig only keeps strings, so the number
        // is accepted as its raw text instead of being silently dropped (dropping it
        // would apply the DEFAULT limit instead of the configured one).
        var config = TaskTypeConfig.TryParse("""
            {"taskType": "Mails", "adapter": "graph",
             "settings": {"kind": "mail", "maxAttachmentMb": 5}}
            """);

        Assert.NotNull(config);
        Assert.Equal("5", config!.Settings["maxAttachmentMb"]);
        Assert.Equal(5, RequestAttachments.ParseMaxAttachmentMb(config.Settings));

        // String values keep working (the seeded shape) — unchanged behavior.
        var seeded = TaskTypeConfig.TryParse("""
            {"taskType": "Mails", "adapter": "graph", "settings": {"maxAttachmentMb": "7"}}
            """);
        Assert.Equal("7", seeded!.Settings["maxAttachmentMb"]);

        // Non-string/non-number values stay dropped (honest defaults downstream).
        var bogus = TaskTypeConfig.TryParse("""
            {"taskType": "Mails", "adapter": "graph", "settings": {"maxAttachmentMb": true}}
            """);
        Assert.False(bogus!.Settings.ContainsKey("maxAttachmentMb"));
    }

    [Fact]
    public void RequestOptions_BindsTheCollectorSettings()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["requests:collectors:scanSeconds"] = "30",
            })
            .Build();
        var options = RequestOptions.Bind(config);
        Assert.Equal(30, options.CollectorsScanSeconds);
        Assert.True(options.CollectorsEnabled); // live by default

        // Out-of-range values fall back to the defaults.
        var bad = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["requests:collectors:scanSeconds"] = "0",
            })
            .Build();
        Assert.Equal(60, RequestOptions.Bind(bad).CollectorsScanSeconds);

        // The kill-switch: only an explicit false disables.
        var disabled = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["requests:collectors:enabled"] = "false",
            })
            .Build();
        Assert.False(RequestOptions.Bind(disabled).CollectorsEnabled);
    }

    // -- helpers --------------------------------------------------------------------------------------------------

    private async Task WriteConfigAsync(string taskType, string json) =>
        await _rig.Vault.WriteRecordAsync(
            $"requests/{taskType}/config.json", json + "\n",
            commitMessage: "test: write collector config",
            expectedHash: null, commit: false, CancellationToken.None);

    private async Task WriteSeenRawAsync(string taskType, string json) =>
        await _rig.Vault.WriteRecordAsync(
            RequestSeenIndex.FilePath(taskType), json,
            commitMessage: "test: write seen index",
            expectedHash: null, commit: false, CancellationToken.None);

    private async Task<Dictionary<string, SeenEntry>> ReadSeenAsync(string taskType)
    {
        var raw = await _rig.Vault.ReadRecordAsync(RequestSeenIndex.FilePath(taskType), CancellationToken.None);
        Assert.NotNull(raw);
        var parsed = RequestSeenIndex.Parse(raw!);
        Assert.NotNull(parsed);
        return parsed!.ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);
    }

    private async Task<int> CountRequestsAsync(string taskType) =>
        (await _rig.Service.ListAsync(taskType, null, null, 0, 200, CancellationToken.None)).Count;

    /// <summary>Controllable <see cref="IRequestCollector"/> fake (registered as "custom").</summary>
    private sealed class FakeCollectorAdapter : IRequestCollector
    {
        public string AdapterId => "custom";

        public List<TaskTypeConfig> Calls { get; } = [];

        public Func<TaskTypeConfig, CollectedRequests>? Provider { get; set; }

        public Task<CollectedRequests> CollectAsync(TaskTypeConfig config, CancellationToken ct = default)
        {
            Calls.Add(config);
            return Task.FromResult(Provider?.Invoke(config) ?? CollectedRequests.Empty);
        }
    }
}
