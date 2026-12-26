using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Eva.Backend.Abstractions;
using Eva.Backend.Api;
using Eva.Backend.Services.Capture;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Vision;
using Eva.Backend.Services.Worklog;
using Microsoft.Data.Sqlite;

namespace Eva.Tests;

/// <summary>
/// Wave 3a (§6.1 interaction-based time tracking, CR 2026-12-25): the entry-kind
/// vocabulary + tolerant legacy read, the Jira-ticket validation, the interaction
/// logger (never throws / never blocks / files entries / touches the clock), the
/// inactivity sampler (open/close consolidation, shutdown persist), the idle-capture
/// service (trigger gating, PNG OUTSIDE the vault, honest degradation, retention
/// prune) and the schema v10 migration (pre-existing databases keep their rows and
/// gain the tolerant kind read). Everything runs against the hermetic
/// <see cref="WorklogTestRig"/> (temp vault + SQLite + fakes + controllable clock) —
/// no model, no cloud, no real screen (§13).
/// </summary>
public sealed class WorklogKindsTests
{
    // -- kind vocabulary + tolerant legacy read ------------------------------------------------

    [Fact]
    public void NormalizeKind_LegacyOrUnknown_DefaultsToActivity()
    {
        Assert.Equal(WorklogEntryRecord.KindActivity, WorklogEntryRecord.NormalizeKind(null));
        Assert.Equal(WorklogEntryRecord.KindActivity, WorklogEntryRecord.NormalizeKind(""));
        Assert.Equal(WorklogEntryRecord.KindActivity, WorklogEntryRecord.NormalizeKind("bogus"));
        Assert.Equal(WorklogEntryRecord.KindActivity, WorklogEntryRecord.NormalizeKind("Interaction")); // ordinal
        Assert.Equal(WorklogEntryRecord.KindInteraction, WorklogEntryRecord.NormalizeKind("interaction"));
        Assert.Equal(WorklogEntryRecord.KindInactivity, WorklogEntryRecord.NormalizeKind("inactivity"));
        Assert.Equal(WorklogEntryRecord.KindIdleCapture, WorklogEntryRecord.NormalizeKind("idle-capture"));
        Assert.Equal(WorklogEntryRecord.KindManual, WorklogEntryRecord.NormalizeKind("manual"));
        Assert.Equal(WorklogEntryRecord.KindActivity, WorklogEntryRecord.NormalizeKind("activity"));
        Assert.Equal(5, WorklogEntryRecord.AllKinds.Count);
    }

    [Fact]
    public void ParseEntry_LegacyJsonlWithoutKind_ReadsAsActivity()
    {
        // A pre-Wave-3a JSONL line: no "kind" key at all (the tolerant read — no vault
        // rewrite migrates old lines, §6.1/§16).
        var legacy = """{"id":"old-1","started_at":"2025-01-01T09:00:00Z","source":"stage0","task":"legacy work"}""";
        var entry = WorklogJson.ParseEntry(legacy);

        Assert.NotNull(entry);
        Assert.Equal(WorklogEntryRecord.KindActivity, entry!.Kind); // the default, not NULL
        Assert.Null(entry.JiraTicket);
        Assert.Null(entry.CapturePath);
        Assert.Equal("old-1", entry.Id);

        // The same line WITH the new keys round-trips through the serializer.
        entry.Kind = WorklogEntryRecord.KindInteraction;
        entry.JiraTicket = "PROJ-42";
        var line = JsonSerializer.Serialize(entry, WorklogJson.Options);
        Assert.Contains("\"kind\":\"interaction\"", line);
        Assert.Contains("\"jira_ticket\":\"PROJ-42\"", line);
        var reparsed = WorklogJson.ParseEntry(line);
        Assert.Equal(WorklogEntryRecord.KindInteraction, reparsed!.Kind);
        Assert.Equal("PROJ-42", reparsed.JiraTicket);
    }

    // -- Jira-ticket validation ------------------------------------------------------------------

    [Fact]
    public void TicketValidation_ValidKeys_TrimAndPass()
    {
        Assert.Equal("PROJ-123", WorklogTicketValidation.Normalize("PROJ-123"));
        Assert.Equal("proj-42", WorklogTicketValidation.Normalize("  proj-42  "));
        Assert.Equal("TEAM-123-2", WorklogTicketValidation.Normalize("TEAM-123-2"));
        Assert.Equal("A", WorklogTicketValidation.Normalize("A"));
    }

    [Fact]
    public void TicketValidation_EmptyClears_NullStays()
    {
        Assert.Null(WorklogTicketValidation.Normalize(null));   // no change (PATCH semantics)
        Assert.Null(WorklogTicketValidation.Normalize(""));      // explicit clear
        Assert.Null(WorklogTicketValidation.Normalize("   "));   // whitespace clear
    }

    [Fact]
    public void TicketValidation_Garbage_Throws()
    {
        Assert.Throws<ArgumentException>(() => WorklogTicketValidation.Normalize("not a ticket!"));
        Assert.Throws<ArgumentException>(() => WorklogTicketValidation.Normalize("123-ABC")); // digit-leading
        Assert.Throws<ArgumentException>(() => WorklogTicketValidation.Normalize("PROJ 123")); // space
        Assert.Throws<ArgumentException>(() => WorklogTicketValidation.Normalize("-PROJ"));
        Assert.Throws<ArgumentException>(() =>
            WorklogTicketValidation.Normalize(new string('A', WorklogEntryPatchDto.MaxJiraTicketLength + 1)));
        Assert.Equal(WorklogEntryPatchDto.MaxJiraTicketLength,
            WorklogTicketValidation.Normalize(new string('A', WorklogEntryPatchDto.MaxJiraTicketLength))!.Length);
    }

    // -- interaction logger (fire-and-forget contract) --------------------------------------------

    [Fact]
    public async Task InteractionLogger_NeverThrows_QueueFullDrops()
    {
        using var rig = new WorklogTestRig();
        var clock = new AppInteractionClock(() => rig.Now);
        // NOT started — the drain never runs, so the bounded queue fills up.
        var logger = new WorklogInteractionLogger(
            rig.VaultService, rig.Hub, rig.Foreground, new WorklogOptions(), clock);

        // Overflow (capacity + 5) must drop, never throw, never block.
        for (var i = 0; i < WorklogInteractionLogger.QueueCapacity + 5; i++)
            await logger.LogAsync(WorklogEntryRecord.KindInteraction, $"filler {i}");

        Assert.Equal(WorklogInteractionLogger.QueueCapacity, logger.PendingCount);
    }

    [Fact]
    public async Task InteractionLogger_FilesEntries_UnknownKindFallsBack_ClockTouched()
    {
        using var rig = new WorklogTestRig();
        rig.Now = new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);
        var clock = new AppInteractionClock(() => rig.Now);
        var logger = new WorklogInteractionLogger(
            rig.VaultService, rig.Hub, rig.Foreground, new WorklogOptions(), clock,
            clock: () => rig.Now);

        using var cts = new CancellationTokenSource();
        await logger.StartAsync(cts.Token);
        try
        {
            await logger.LogAsync(WorklogEntryRecord.KindInteraction, "chat: hello\nworld");
            await logger.LogAsync("bogus-kind", "fallback case");

            Assert.True(await logger.WaitForIdleAsync(TimeSpan.FromSeconds(10)),
                "the interaction logger did not drain within the budget");
        }
        finally
        {
            await logger.StopAsync(CancellationToken.None);
        }

        var entries = rig.Entries();
        Assert.Equal(2, entries.Count);

        var chat = Assert.Single(entries, e => e.Task!.Contains("chat:"));
        Assert.Equal(WorklogEntryRecord.KindInteraction, chat.Kind);
        Assert.Equal("chat: hello world", chat.Task); // newlines collapsed — one line
        Assert.Equal("interaction", chat.Source);
        Assert.Equal("Eva — Rider", chat.WindowTitle); // foreground context attached

        var fallback = Assert.Single(entries, e => e.Task == "fallback case");
        Assert.Equal(WorklogEntryRecord.KindInteraction, fallback.Kind); // unknown kind → interaction

        // The clock was touched (caller side — the moment of LogAsync, not of the write).
        Assert.Equal(rig.Now, clock.LastInteractionUtc);
    }

    [Fact]
    public void InteractionLogger_Truncate_OneLine_Capped()
    {
        var truncated = WorklogInteractionLogger.Truncate(new string('x', WorklogInteractionLogger.MaxDescriptionLength + 100));
        Assert.Equal(WorklogInteractionLogger.MaxDescriptionLength, truncated.Length);
        Assert.EndsWith("…", truncated, StringComparison.Ordinal);
        Assert.Equal("a b", WorklogInteractionLogger.Truncate("a\r\nb"));
        Assert.Equal(string.Empty, WorklogInteractionLogger.Truncate(null));
    }

    // -- inactivity sampler (open/close consolidation) ----------------------------------------------

    [Fact]
    public async Task Inactivity_OpenClose_ConsolidatedToOneEntry()
    {
        using var rig = new WorklogTestRig();
        rig.Now = new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);
        var svc = new WorklogInactivityService(
            rig.Idle, rig.VaultService, rig.Hub, new WorklogOptions(),
            clock: () => rig.Now, sampleIntervalOverride: TimeSpan.FromMilliseconds(50));

        // Unavailable source: nothing opens, nothing closes (honesty — §6.1).
        rig.Idle.IdleMilliseconds = null;
        await svc.SampleOnceAsync();
        Assert.Null(svc.OpenStartedAt);
        Assert.Empty(rig.Entries());

        // Past the threshold (default 120 s): the period OPENS — in memory only.
        rig.Idle.IdleMilliseconds = 200_000;
        await svc.SampleOnceAsync();
        var opened = svc.OpenStartedAt;
        Assert.NotNull(opened);
        Assert.Empty(rig.Entries()); // consolidation: nothing is written per poll

        // Repeated idle samples never spam.
        rig.Now = rig.Now.AddSeconds(30);
        await svc.SampleOnceAsync();
        await svc.SampleOnceAsync();
        Assert.Empty(rig.Entries());

        // An unknown reading mid-period never fabricates a close.
        rig.Idle.IdleMilliseconds = null;
        await svc.SampleOnceAsync();
        Assert.NotNull(svc.OpenStartedAt);

        // Activity closes the period: exactly ONE entry, started→ended.
        rig.Now = rig.Now.AddMinutes(3);
        rig.Idle.IdleMilliseconds = 1000;
        await svc.SampleOnceAsync();
        Assert.Null(svc.OpenStartedAt);

        var entry = Assert.Single(rig.Entries());
        Assert.Equal(WorklogEntryRecord.KindInactivity, entry.Kind);
        Assert.Equal(
            DateTimeOffset.Parse(entry.StartedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            opened);
        Assert.NotNull(entry.EndedAt);

        // Further active samples change nothing (no double-close).
        await svc.SampleOnceAsync();
        Assert.Single(rig.Entries());
    }

    [Fact]
    public async Task Inactivity_Shutdown_PersistsOpenPeriod()
    {
        using var rig = new WorklogTestRig();
        rig.Now = new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);
        rig.Idle.IdleMilliseconds = 200_000; // idle from the first sample
        var svc = new WorklogInactivityService(
            rig.Idle, rig.VaultService, rig.Hub, new WorklogOptions(),
            clock: () => rig.Now, sampleIntervalOverride: TimeSpan.FromMilliseconds(40));

        using var cts = new CancellationTokenSource();
        await svc.StartAsync(cts.Token);
        var wait = Stopwatch.StartNew();
        while (svc.OpenStartedAt is null && wait.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(25);
        Assert.NotNull(svc.OpenStartedAt);

        cts.Cancel();
        await svc.StopAsync(CancellationToken.None); // the finally-block persists the open period

        var entry = Assert.Single(rig.Entries());
        Assert.Equal(WorklogEntryRecord.KindInactivity, entry.Kind);
        Assert.NotNull(entry.EndedAt); // shutdown boundary: ended_at = shutdown time, committed
    }

    // -- idle-capture service --------------------------------------------------------------------------

    /// <summary>Builds an idle-capture service over the rig with a real-UTC clock the
    /// test can <see cref="AppInteractionClock.ResetTo"/> into a due state, and a data
    /// dir (the PNG destination — deliberately OUTSIDE the vault root).</summary>
    private static (WorklogIdleCaptureService Svc, AppInteractionClock Clock) IdleCaptureService(
        WorklogTestRig rig, string dataDir, IScreenCaptureProvider? screen = null,
        IVisionProvider? vision = null, WorklogOptions? options = null)
    {
        var clock = new AppInteractionClock(() => DateTimeOffset.UtcNow);
        var svc = new WorklogIdleCaptureService(
            rig.Idle,
            screen ?? new SyntheticScreenCaptureProvider(),
            vision ?? new MockVisionProvider(available: false),
            new VisionOptions(),
            rig.Foreground,
            clock,
            rig.Hub,
            rig.VaultService,
            dataDir,
            options ?? new WorklogOptions(),
            clock: () => DateTimeOffset.UtcNow);
        return (svc, clock);
    }

    [Fact]
    public async Task IdleCapture_Trigger_FilesEntry_PngOutsideVault_ClockResets()
    {
        using var rig = new WorklogTestRig();
        var dataDir = Path.Combine(Path.GetTempPath(), $"eva-idle-data-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataDir);
        try
        {
            var (svc, clock) = IdleCaptureService(rig, dataDir);

            // Not due (the clock starts at the startup moment — lead decision: no
            // entry flood on the first scan after startup): nothing.
            Assert.Null(await svc.TickOnceAsync());
            Assert.Empty(rig.Entries());

            // 11 minutes of no app interaction + the OS is ACTIVE → capture.
            clock.ResetTo(DateTimeOffset.UtcNow.AddMinutes(-11));
            Assert.NotNull(await svc.TickOnceAsync());

            var entry = Assert.Single(rig.Entries());
            Assert.Equal(WorklogEntryRecord.KindIdleCapture, entry.Kind);
            Assert.StartsWith("worklog-captures/", entry.CapturePath, StringComparison.Ordinal);
            Assert.Equal("Eva — Rider", entry.WindowTitle);

            // The PNG lives in the DATA dir — NEVER in the vault (§6.1/§9).
            var png = Path.Combine(
                dataDir, WorklogIdleCaptureService.CapturesDirName,
                Path.GetFileName(entry.CapturePath!));
            Assert.True(File.Exists(png));
            Assert.Empty(Directory.EnumerateFiles(rig.Root, "*.png", SearchOption.AllDirectories));

            // The interaction clock RESETS — an immediate second scan files nothing.
            Assert.Null(await svc.TickOnceAsync());
            Assert.Single(rig.Entries());
        }
        finally
        {
            TestDirectory.Delete(dataDir);
        }
    }

    [Fact]
    public async Task IdleCapture_Gates_OsIdle_Disabled_NoEntry()
    {
        using var rig = new WorklogTestRig();
        var dataDir = Path.Combine(Path.GetTempPath(), $"eva-idle-data-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataDir);
        try
        {
            var (svc, clock) = IdleCaptureService(rig, dataDir);
            clock.ResetTo(DateTimeOffset.UtcNow.AddMinutes(-11));

            // OS idle → the inactivity sampler owns that period (§6.1 split).
            rig.Idle.IsIdle = true;
            Assert.Null(await svc.TickOnceAsync());

            // Disabled kill switch → nothing, even when due.
            rig.Idle.IsIdle = false;
            var (off, offClock) = IdleCaptureService(rig, dataDir,
                options: new WorklogOptions
                {
                    IdleCapture = new IdleCaptureOptions { Enabled = false },
                });
            offClock.ResetTo(DateTimeOffset.UtcNow.AddMinutes(-11));
            Assert.Null(await off.TickOnceAsync());
            Assert.Empty(rig.Entries());
        }
        finally
        {
            TestDirectory.Delete(dataDir);
        }
    }

    [Fact]
    public async Task IdleCapture_CaptureUnavailable_HonestMetadataOnly()
    {
        using var rig = new WorklogTestRig();
        var dataDir = Path.Combine(Path.GetTempPath(), $"eva-idle-data-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataDir);
        try
        {
            // The Linux dev-box state: the platform provider throws NotSupportedException.
            var (svc, clock) = IdleCaptureService(rig, dataDir,
                screen: new UnavailableScreenCaptureProvider());
            clock.ResetTo(DateTimeOffset.UtcNow.AddMinutes(-11));

            Assert.NotNull(await svc.TickOnceAsync());

            var entry = Assert.Single(rig.Entries());
            Assert.Equal(WorklogEntryRecord.KindIdleCapture, entry.Kind);
            Assert.Null(entry.CapturePath); // metadata-only — never a fake screenshot
            Assert.Equal("Eva — Rider", entry.WindowTitle);
            Assert.Equal("rider", entry.ProcessName);
        }
        finally
        {
            TestDirectory.Delete(dataDir);
        }
    }

    [Fact]
    public async Task IdleCapture_VisionAvailable_Classifies()
    {
        using var rig = new WorklogTestRig();
        var dataDir = Path.Combine(Path.GetTempPath(), $"eva-idle-data-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataDir);
        try
        {
            var (svc, clock) = IdleCaptureService(rig, dataDir,
                vision: new MockVisionProvider(available: true));
            clock.ResetTo(DateTimeOffset.UtcNow.AddMinutes(-11));

            Assert.NotNull(await svc.TickOnceAsync());

            var entry = Assert.Single(rig.Entries());
            Assert.Equal("mock-project", entry.Project); // stage-1 VLM classification ran
            Assert.Equal("coding", entry.Activity);
            Assert.NotNull(entry.CapturePath);
        }
        finally
        {
            TestDirectory.Delete(dataDir);
        }
    }

    [Fact]
    public async Task IdleCapture_PruneRetention_DeletesOld_KeepsFresh()
    {
        using var rig = new WorklogTestRig();
        var dataDir = Path.Combine(Path.GetTempPath(), $"eva-idle-data-{Guid.NewGuid():N}");
        var capturesDir = Path.Combine(dataDir, WorklogIdleCaptureService.CapturesDirName);
        Directory.CreateDirectory(capturesDir);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var oldFile = Path.Combine(capturesDir, "old.png");
            var freshFile = Path.Combine(capturesDir, "fresh.png");
            await File.WriteAllBytesAsync(oldFile, [1, 2, 3]);
            await File.WriteAllBytesAsync(freshFile, [4, 5, 6]);
            File.SetLastWriteTimeUtc(oldFile, now.AddDays(-6).UtcDateTime); // past the 5-day retention
            File.SetLastWriteTimeUtc(freshFile, now.UtcDateTime);

            var (svc, _) = IdleCaptureService(rig, dataDir);
            var pruned = await svc.PruneRetentionAsync();

            Assert.Equal(1, pruned);
            Assert.False(File.Exists(oldFile));
            Assert.True(File.Exists(freshFile));
        }
        finally
        {
            TestDirectory.Delete(dataDir);
        }
    }

    // -- schema v10 migration + cache round-trip ---------------------------------------------------------

    [Fact]
    public async Task CacheV10_PreExistingDb_Migrates_TolerantKind_RoundTrip()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"eva-wl-v10-{Guid.NewGuid():N}.db");
        try
        {
            // A pre-Wave-3a database: the OLD 13-column worklog_entries, one row, v9.
            await using (var legacy = new SqliteConnection($"Data Source={dbPath}"))
            {
                await legacy.OpenAsync();
                await using var cmd = legacy.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE worklog_entries (
                      id TEXT PRIMARY KEY,
                      started_at TEXT NOT NULL, ended_at TEXT,
                      project TEXT, task TEXT, activity TEXT,
                      source TEXT NOT NULL,
                      window_title TEXT, process_name TEXT,
                      confidence REAL, notes TEXT,
                      exported_jira_id TEXT, exported_wiki_path TEXT);
                    INSERT INTO worklog_entries(id, started_at, source, project, task)
                    VALUES ('legacy-wl', '2026-01-01T09:00:00Z', 'stage0', 'Eva', 'legacy task');
                    PRAGMA user_version = 9;
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            using var cache = new EvaCache(dbPath);
            // Must not throw: the v10 pre-pass adds the columns BEFORE the FTS triggers
            // (which reference new.kind) are validated by SQLite at CREATE TRIGGER time.
            await cache.InitializeAsync();

            var repo = new WorklogRepository(cache);
            var rows = await repo.QueryAsync(null, null, null, null);
            var row = Assert.Single(rows);
            Assert.Equal("legacy-wl", row.Id);
            Assert.Equal("Eva", row.Project);
            Assert.Equal(WorklogEntryRecord.KindActivity, row.Kind); // tolerant legacy read
            Assert.Null(row.JiraTicket);
            Assert.Null(row.CapturePath);

            // FTS was reshaped (kind + jira_ticket indexed) and rebuilt.
            Assert.Single(await repo.SearchAsync("legacy"));

            // The new fields round-trip through the cache.
            await repo.UpsertEntryAsync(row with
            {
                Kind = WorklogEntryRecord.KindInteraction,
                JiraTicket = "PROJ-9",
                CapturePath = "worklog-captures/x.png",
            });
            var updated = Assert.Single(await repo.QueryAsync(null, null, null, null));
            Assert.Equal(WorklogEntryRecord.KindInteraction, updated.Kind);
            Assert.Equal("PROJ-9", updated.JiraTicket);
            Assert.Equal("worklog-captures/x.png", updated.CapturePath);
            Assert.Single(await repo.SearchAsync("PROJ"));

            // Idempotent re-initialization.
            await cache.InitializeAsync();
            Assert.Single(await repo.QueryAsync(null, null, null, null));
        }
        finally
        {
            EvaCache.GcTryDelete(dbPath);
        }
    }

    [Fact]
    public async Task Cache_FreshDb_KindJiraTicket_SurviveRoundTrip()
    {
        using var rig = new WorklogTestRig();
        await rig.Repository.UpsertEntryAsync(new WorklogEntryRow(
            "k-1", "2026-01-05T09:00:00Z", "2026-01-05T09:05:00Z",
            "Eva", "pipeline", "coding", "interaction", null, null,
            0.9, null, null, null,
            "interaction", "TEAM-7", "worklog-captures/y.png"));

        var row = Assert.Single(await rig.Repository.QueryAsync(null, null, null, null));
        Assert.Equal("interaction", row.Kind);
        Assert.Equal("TEAM-7", row.JiraTicket);
        Assert.Equal("worklog-captures/y.png", row.CapturePath);

        // The kind filter works on the query path.
        Assert.Single(await rig.Repository.QueryAsync(null, null, null, null, kind: "interaction"));
        Assert.Empty(await rig.Repository.QueryAsync(null, null, null, null, kind: "manual"));

        // The session-service projection keeps the fields (API surface).
        var record = new WorklogEntryRecord
        {
            Id = "k-2", StartedAt = DateTimeOffset.UtcNow, Source = "manual",
            Kind = WorklogEntryRecord.KindManual, JiraTicket = "X-1",
        };
        var roundTripped = record.ToRow();
        Assert.Equal(WorklogEntryRecord.KindManual, roundTripped.Kind);
        Assert.Equal("X-1", roundTripped.JiraTicket);
    }

    // -- Wave-3 review fixes (m1/m2/m3/m7) ----------------------------------------------------------------

    [Fact]
    public async Task InteractionLogger_StartedAt_IsActionTime_NotDrainTime()
    {
        // Review m2: under a queue backlog the entry's StartedAt must be the MOMENT
        // OF THE ACTION (caller side), not the moment the drain happens.
        using var rig = new WorklogTestRig();
        var actionTime = new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero);
        rig.Now = actionTime;
        var clock = new AppInteractionClock(() => rig.Now);
        var logger = new WorklogInteractionLogger(
            rig.VaultService, rig.Hub, rig.Foreground, new WorklogOptions(), clock,
            clock: () => rig.Now);

        // Enqueue FIRST, then advance the clock 30 s (queue backlog), THEN start the
        // drain — deterministic: the drain can only see the post-advance clock, while
        // the entry must still carry the action stamp (review m2).
        await logger.LogAsync(WorklogEntryRecord.KindInteraction, "m2 probe");
        rig.Now = rig.Now.AddSeconds(30);

        using var cts = new CancellationTokenSource();
        await logger.StartAsync(cts.Token);
        Assert.True(await logger.WaitForIdleAsync(TimeSpan.FromSeconds(10)));
        await logger.StopAsync(CancellationToken.None);

        var entry = Assert.Single(rig.Entries());
        Assert.Equal(actionTime,
            DateTimeOffset.Parse(entry.StartedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
    }

    [Fact]
    public async Task IdleCapture_TouchDuringCapture_IsNotRewound()
    {
        // Review m3: a Touch() landing DURING a multi-second capture must survive the
        // post-capture clock reset (never rewind a genuine interaction).
        using var rig = new WorklogTestRig();
        var dataDir = Path.Combine(Path.GetTempPath(), $"eva-idle-m3-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataDir);
        try
        {
            var clock = new AppInteractionClock(() => DateTimeOffset.UtcNow);
            clock.ResetTo(DateTimeOffset.UtcNow.AddMinutes(-11));
            var screen = new TouchDuringCaptureProvider(clock);
            var svc = new WorklogIdleCaptureService(
                rig.Idle, screen, new MockVisionProvider(available: false), new VisionOptions(),
                rig.Foreground, clock, rig.Hub, rig.VaultService, dataDir, new WorklogOptions(),
                clock: () => DateTimeOffset.UtcNow);

            Assert.NotNull(await svc.TickOnceAsync());

            Assert.Single(rig.Entries());
            Assert.True(screen.TouchedAt != default, "the capture must have run");
            Assert.True(clock.LastInteractionUtc >= screen.TouchedAt,
                "a Touch during the capture must not be rewound by the post-capture reset");
            Assert.True(clock.SinceLastInteraction(DateTimeOffset.UtcNow) < TimeSpan.FromMinutes(1),
                "the clock must stand at the touched moment");
        }
        finally
        {
            TestDirectory.Delete(dataDir);
        }
    }

    [Fact]
    public async Task IdleCapture_WriteFailureOrCaptureThrow_StillFilesMetadataOnly_AndResets()
    {
        // Review m7: any capture/write failure degrades to a metadata-only entry —
        // the tick must still file and reset (never a per-tick error loop).
        using var rig = new WorklogTestRig();
        var dataDir = Path.Combine(Path.GetTempPath(), $"eva-idle-m7-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataDir);

        // (a) the captures dir path is blocked by a regular file → the write fails.
        await File.WriteAllBytesAsync(Path.Combine(dataDir, WorklogIdleCaptureService.CapturesDirName), [1, 2, 3]);
        var clockA = new AppInteractionClock(() => DateTimeOffset.UtcNow);
        clockA.ResetTo(DateTimeOffset.UtcNow.AddMinutes(-11));
        var svcA = new WorklogIdleCaptureService(
            rig.Idle, new SyntheticScreenCaptureProvider(),
            new MockVisionProvider(available: false), new VisionOptions(),
            rig.Foreground, clockA, rig.Hub, rig.VaultService, dataDir, new WorklogOptions(),
            clock: () => DateTimeOffset.UtcNow);

        Assert.NotNull(await svcA.TickOnceAsync());
        var entryA = Assert.Single(rig.Entries());
        Assert.Equal(WorklogEntryRecord.KindIdleCapture, entryA.Kind);
        Assert.Null(entryA.CapturePath); // metadata-only — honest degradation
        Assert.True(clockA.SinceLastInteraction(DateTimeOffset.UtcNow) < TimeSpan.FromMinutes(1),
            "the clock must reset even when the PNG write failed");

        // (b) the capture itself throws a NON-IO exception (the escaping-exception
        // class m7 protects against at the capture stage).
        var dirB = Path.Combine(Path.GetTempPath(), $"eva-idle-m7b-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dirB);
        try
        {
            var clockB = new AppInteractionClock(() => DateTimeOffset.UtcNow);
            clockB.ResetTo(DateTimeOffset.UtcNow.AddMinutes(-11));
            var svcB = new WorklogIdleCaptureService(
                rig.Idle, new ThrowingCaptureProvider(),
                new MockVisionProvider(available: false), new VisionOptions(),
                rig.Foreground, clockB, rig.Hub, rig.VaultService, dirB, new WorklogOptions(),
                clock: () => DateTimeOffset.UtcNow);

            Assert.NotNull(await svcB.TickOnceAsync());

            var entries = rig.Entries();
            Assert.Equal(2, entries.Count);
            Assert.Null(entries[1].CapturePath);
            Assert.True(clockB.SinceLastInteraction(DateTimeOffset.UtcNow) < TimeSpan.FromMinutes(1),
                "the clock must reset even when the capture threw");
        }
        finally
        {
            TestDirectory.Delete(dirB);
            TestDirectory.Delete(dataDir);
        }
    }

    [Fact]
    public async Task IdleCapture_DisabledGate_StillPrunesAtStartup_AndLoopsCleanly()
    {
        // Review m1: with the gate OFF the retention prune must keep its startup run
        // AND the process must survive the prune-only loop (no crash on Start/Stop).
        using var rig = new WorklogTestRig();
        var dataDir = Path.Combine(Path.GetTempPath(), $"eva-idle-m1-{Guid.NewGuid():N}");
        var capturesDir = Path.Combine(dataDir, WorklogIdleCaptureService.CapturesDirName);
        Directory.CreateDirectory(capturesDir);
        try
        {
            var oldFile = Path.Combine(capturesDir, "old.png");
            await File.WriteAllBytesAsync(oldFile, [9]);
            File.SetLastWriteTimeUtc(oldFile, DateTimeOffset.UtcNow.AddDays(-6).UtcDateTime);

            var svc = new WorklogIdleCaptureService(
                rig.Idle, new SyntheticScreenCaptureProvider(),
                new MockVisionProvider(available: false), new VisionOptions(),
                rig.Foreground, new AppInteractionClock(), rig.Hub, rig.VaultService, dataDir,
                new WorklogOptions
                {
                    IdleCapture = new IdleCaptureOptions { Enabled = false },
                },
                scanIntervalOverride: TimeSpan.FromMilliseconds(40));

            using var cts = new CancellationTokenSource();
            await svc.StartAsync(cts.Token);
            await Task.Delay(150); // a few prune-only ticks
            cts.Cancel();
            await svc.StopAsync(CancellationToken.None); // must not throw

            Assert.False(File.Exists(oldFile), "the startup prune runs even while the gate is OFF");
            Assert.Empty(rig.Entries()); // disabled → no captures, no entries
        }
        finally
        {
            TestDirectory.Delete(dataDir);
        }
    }

    /// <summary>Capture provider that touches the interaction clock MID-capture
    /// (review m3: the post-capture reset must not rewind the touch).</summary>
    private sealed class TouchDuringCaptureProvider : IScreenCaptureProvider
    {
        private readonly AppInteractionClock _clock;

        public TouchDuringCaptureProvider(AppInteractionClock clock) => _clock = clock;

        public DateTimeOffset TouchedAt { get; private set; }

        public Task<CaptureResult> CaptureScreenAsync(bool allMonitors = false, int maxLongEdge = 1024, CancellationToken ct = default)
        {
            TouchedAt = DateTimeOffset.UtcNow;
            _clock.Touch();
            return Task.FromResult(new CaptureResult([1, 2, 3], 8, 8, TouchedAt, "test"));
        }

        public Task<CaptureResult> CaptureForegroundAsync(int maxLongEdge = 1024, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CaptureResult> CaptureWindowAsync(nint window, int maxLongEdge = 1024, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CaptureResult> CaptureRegionAsync(EvaRectangle screenRegion, CancellationToken ct = default, int maxLongEdge = 1024) =>
            throw new NotSupportedException();

        public ForegroundInfo GetForegroundInfo(CancellationToken ct = default) =>
            new(null, null, null, false, TimeSpan.Zero);
    }

    /// <summary>Capture provider whose capture throws a NON-IO exception (review m7).</summary>
    private sealed class ThrowingCaptureProvider : IScreenCaptureProvider
    {
        public Task<CaptureResult> CaptureScreenAsync(bool allMonitors = false, int maxLongEdge = 1024, CancellationToken ct = default) =>
            throw new InvalidOperationException("synthetic capture explosion");

        public Task<CaptureResult> CaptureForegroundAsync(int maxLongEdge = 1024, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CaptureResult> CaptureWindowAsync(nint window, int maxLongEdge = 1024, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CaptureResult> CaptureRegionAsync(EvaRectangle screenRegion, CancellationToken ct = default, int maxLongEdge = 1024) =>
            throw new NotSupportedException();

        public ForegroundInfo GetForegroundInfo(CancellationToken ct = default) =>
            new(null, null, null, false, TimeSpan.Zero);
    }
}