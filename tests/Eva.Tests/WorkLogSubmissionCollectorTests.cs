using Eva.Backend.Abstractions;
using Eva.Backend.Services.Llm;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Wiki;
using Eva.Backend.Services.Worklog;

namespace Eva.Tests;

/// <summary>
/// Wave-6 built-in daily WorkLogSubmission collector tests (§6.10 + §16 row 1092):
/// the hour gate, the DATE dedup (seen index + folder fallback), the kind filter,
/// the request.md rendering, the bounded LLM-cleanup leg with its deterministic
/// fallbacks, the born-proposed shape (02 pointer, FIXED sequence 00000, proposal.md
/// override, two deterministic actions) and the single-flight pass discipline.
/// Composite hermetic rig (temp vault + real cache + real vault service) — no
/// processes, no models, no network (§13 MockProvider discipline; the LLM is the
/// configurable stub or an explicit hanging provider).
/// </summary>
internal sealed class WorkLogSubmissionTestRig : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), $"eva-wlsub-test-{Guid.NewGuid():N}");
    public EvaCache Cache { get; }
    public VaultStore Vault { get; }
    public EvaEventHub Hub { get; } = new();
    public StubLlmProvider Llm { get; } = new();

    public WorklogRepository WorklogRepository { get; }
    public WorklogVaultService Worklog { get; }
    public WorklogQueryService Query { get; }

    public RequestVaultStore RequestStore { get; }
    public RequestRepository RequestRepository { get; }
    public RequestPipelineService Requests { get; }

    public WikiRepository WikiRepository { get; }
    public WikiService Wiki { get; }

    /// <summary>Controlled UTC clock — the collector's day anchor + the pipeline clock.</summary>
    public DateTimeOffset Now { get; set; } = new(2026, 12, 25, 17, 30, 0, TimeSpan.Zero);

    /// <summary>
    /// Optional SEPARATE pipeline clock (m2 regression): the collector's day anchor
    /// and the pipeline clock can straddle UTC midnight across the LLM leg — setting
    /// this lets a test drive exactly that race without waiting for a real midnight.
    /// </summary>
    public DateTimeOffset? PipelineNow { get; set; }

    /// <summary>Controlled LOCAL clock — the hour gate reads TimeOfDay from this.</summary>
    public DateTimeOffset LocalNow { get; set; } = new(2026, 12, 25, 17, 30, 0, TimeSpan.Zero);

    /// <summary>
    /// True when fixture seeding has written vault records that are not yet committed.
    /// The collector's READ path never depends on commit granularity (entries are read
    /// through <see cref="Query"/>'s SQLite cache — mirrored on every append regardless
    /// of the commit flag — and the collector's own vault reads are direct file reads),
    /// so the fixtures are written with <c>commit: false</c> and flushed as ONE commit
    /// right before the operation under test runs (<see cref="Collector"/>). That keeps
    /// the production invariant the tests rely on (a committed tree before the collector
    /// acts) while replacing one git commit pair per fixture write with a single batch —
    /// on a spawn-bound machine each skipped commit pair saves ~0.5-1 s.
    /// </summary>
    private bool _fixtureDirty;

    public WorklogEntryRow[] DayRows => Query.GetEntriesAsync(
            new DateTimeOffset(Now.Year, Now.Month, Now.Day, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(Now.Year, Now.Month, Now.Day, 0, 0, 0, TimeSpan.Zero).AddDays(1).AddTicks(-1),
            null, null, null, CancellationToken.None)
        .GetAwaiter().GetResult().ToArray();

    public WorkLogSubmissionCollectorService Collector(
        ILlmProvider? provider = null, TimeSpan? llmTimeout = null)
    {
        // Flush the batched fixture writes (if any) so the collector-under-test always
        // starts from a committed tree — same state the per-write commits produced,
        // one commit pair instead of one per fixture write (see _fixtureDirty).
        if (_fixtureDirty)
        {
            Vault.CommitPendingAsync("test: flush batched worklog fixture").GetAwaiter().GetResult();
            _fixtureDirty = false;
        }
        return new(Vault, Requests, Query, provider ?? Llm,
            clock: () => Now, localClock: () => LocalNow, llmTimeout: llmTimeout);
    }

    public WorkLogSubmissionTestRig()
    {
        Directory.CreateDirectory(Root);
        Cache = new EvaCache(Path.Combine(Root, "cache.db"));
        Cache.InitializeAsync().GetAwaiter().GetResult();
        Vault = new VaultStore(Root, hashes: new SqliteRecordHashStore(Cache));
        Vault.EnsureRepositoryAsync().GetAwaiter().GetResult();

        WorklogRepository = new WorklogRepository(Cache);
        Worklog = new WorklogVaultService(Vault, WorklogRepository);
        Query = new WorklogQueryService(WorklogRepository);

        RequestStore = new RequestVaultStore(Vault);
        RequestRepository = new RequestRepository(Cache);
        Requests = new RequestPipelineService(RequestStore, RequestRepository, Hub,
            new RequestOptions(), clock: () => PipelineNow ?? Now);

        WikiRepository = new WikiRepository(Cache);
        Wiki = new WikiService(new WikiVaultService(Vault, WikiRepository),
            WikiRepository, Hub, clock: () => Now);
    }

    public async Task SeedConfigAsync()
    {
        await Vault.WriteRecordAsync(
            $"requests/WorkLogSubmission/{RequestCollectorConfigSeeder.ConfigFileName}",
            RequestCollectorConfigSeeder.SerializeWorkLogSubmissionConfig(),
            "test: seed worklog submission config",
            expectedHash: null, commit: false);
        _fixtureDirty = true;
    }

    public async Task AddEntryAsync(
        string kind = WorklogEntryRecord.KindActivity,
        string? ticket = null,
        string? task = null,
        DateTimeOffset? startedAt = null)
    {
        await Worklog.AppendEntryAsync(new WorklogEntryRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            StartedAt = startedAt ?? Now.AddMinutes(-90),
            Source = "stage0",
            Kind = kind,
            Project = "Eva",
            Task = task ?? "Wave 6 backend",
            Activity = "implementing",
            JiraTicket = ticket,
            WindowTitle = "Rider — Eva",
            ProcessName = "rider",
        }, commit: false);
        _fixtureDirty = true;
    }

    public string DataFolderRelative(int sequence = RequestIds.FixedDailySequence) =>
        RequestVaultStore.DataFolderPath(
            WorkLogSubmissionCollectorService.TaskType, Now, sequence);

    public string SeenIndexPath => RequestSeenIndex.FilePath(WorkLogSubmissionCollectorService.TaskType);

    public string PointerRelative(string requestId, RequestStage stage = RequestStage.Proposed) =>
        $"requests/{WorkLogSubmissionCollectorService.TaskType}/Workflow/" +
        $"{RequestVaultStore.FolderFor(stage)}/{requestId}{RequestVaultStore.PointerExtension}";

    public void Dispose()
    {
        EvaCache.GcTryDelete(Path.Combine(Root, "cache.db"));
        TestDirectory.Delete(Root);
        Hub.Shutdown();
    }
}

/// <summary>LLM provider that never answers until its token is cancelled — drives the
/// collector's timeout-fallback leg deterministically (§8 bounded legs).</summary>
internal sealed class HangingLlmProvider : ILlmProvider
{
    public LlmProviderInfo Info { get; } =
        new("hang", "Hanging LLM", ["hang-1"], SupportsStreaming: false, SupportsVision: false, IsLocal: true);

    public int Calls { get; private set; }

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
    {
        Calls++;
        await Task.Delay(Timeout.InfiniteTimeSpan, ct); // cancelled → TaskCanceledException
        throw new InvalidOperationException("unreachable");
    }

    public IAsyncEnumerable<LlmChunk> StreamAsync(LlmRequest request, CancellationToken ct = default) =>
        throw new NotSupportedException();
}

/// <summary>
/// The collector's contract surface (§6.10 WorkLogSubmission + §16 row 1092) —
/// hour gate, dedup, kind filter, rendering, bounded cleanup leg, born-proposed
/// shape and single-flight discipline.
/// </summary>
public sealed class WorkLogSubmissionCollectorTests : IDisposable
{
    private readonly WorkLogSubmissionTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    // -- request-id pin (§16 "the sequence is fixed at 0000" → canonical 00000) ---------------

    [Fact]
    public void RequestIds_FixedDailySequence_ZeroIsThePin()
    {
        var day = new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);

        Assert.Equal("2026-12-25-00000", RequestIds.Format(day, RequestIds.FixedDailySequence));
        Assert.True(RequestIds.IsValid("2026-12-25-00000"));
        // TryParse takes the BARE id — action-pointer holders strip the "-action-NN"
        // suffix first (the AllocateIdAsync pattern), then parse the stem.
        var suffixed = "2026-12-25-00000-action-01";
        var stem = suffixed[..suffixed.IndexOf("-action-", StringComparison.Ordinal)];
        Assert.True(RequestIds.TryParse(stem, out var parsedDate, out var seq));
        // NOTE: the id carries NO offset — TryParse hands the date back with the
        // MACHINE-local offset (pre-existing DateTimeStyles.None semantics; the
        // collector's dedup is string-based and never compares offsets). Compare the
        // date component, not the instant.
        Assert.Equal(day.DateTime, parsedDate.DateTime);
        Assert.Equal(0, seq);

        // The general allocation still starts at 00001 — sequence 0 is the daily pin only.
        Assert.Equal("2026-12-25-00001", RequestIds.Format(day, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => RequestIds.Format(day, -1));
        Assert.False(RequestIds.IsValid("2026-12-25-0000")); // width must stay 5
        Assert.False(RequestIds.IsValid("2026-13-45-00000")); // non-existent calendar date
    }

    // -- config parsing (§6.10 settings, honest default degradation) ----------------------------

    [Fact]
    public void WorkLogSubmissionConfig_HonestDefaults_AndUserDeltas()
    {
        var empty = WorkLogSubmissionConfig.FromSettings(new Dictionary<string, string>());
        Assert.Equal(WorkLogSubmissionConfig.DefaultHour, empty.Hour);
        Assert.Equal("wiki", empty.ReportTarget);
        Assert.Equal(RequestAttachments.DefaultMaxAttachmentMb, empty.MaxAttachmentMb);

        var delta = WorkLogSubmissionConfig.FromSettings(new Dictionary<string, string>
        {
            ["hour"] = "09:30",
            ["reportTarget"] = "EasyStep",
            ["maxAttachmentMb"] = "10",
        });
        Assert.Equal(new TimeSpan(9, 30, 0), delta.Hour);
        Assert.Equal("easystep", delta.ReportTarget); // canonical lowercase
        Assert.Equal(10, delta.MaxAttachmentMb);

        // Garbage degrades to the documented defaults — a typo never wedges the daily pass.
        var garbage = WorkLogSubmissionConfig.FromSettings(new Dictionary<string, string>
        {
            ["hour"] = "not-a-time",
            ["reportTarget"] = "jira",
        });
        Assert.Equal(WorkLogSubmissionConfig.DefaultHour, garbage.Hour);
        Assert.Equal("wiki", garbage.ReportTarget);
    }

    // -- the adapter marker (registry resolution for the seeded config) -------------------------

    [Fact]
    public async Task WorkLogSubmissionAdapter_IsAnEmptyNoOpMarker()
    {
        var adapter = new WorkLogSubmissionAdapter();
        Assert.Equal("worklog", adapter.AdapterId);

        var result = await adapter.CollectAsync(new TaskTypeConfig(
            "WorkLogSubmission", "worklog", null, new Dictionary<string, string>()));
        Assert.Empty(result.Items); // the real filing runs in the collector service
    }

    // -- gate outcomes ----------------------------------------------------------------------------

    [Fact]
    public async Task Collect_NoConfig_NoConfig()
    {
        var outcome = await _rig.Collector().CollectOnceAsync(force: true);
        Assert.Equal(WorkLogSubmissionOutcome.NoConfig, outcome.Reason);
        Assert.Null(outcome.RequestId);
        Assert.False(File.Exists(_rig.Vault.Resolve(_rig.SeenIndexPath)));
    }

    [Fact]
    public async Task Collect_BeforeConfiguredHour_NotDue_AndNothingWritten()
    {
        await _rig.SeedConfigAsync();
        _rig.LocalNow = new DateTimeOffset(2026, 12, 25, 17, 59, 0, TimeSpan.Zero); // < 18:00

        var outcome = await _rig.Collector().CollectOnceAsync(); // no force
        Assert.Equal(WorkLogSubmissionOutcome.NotDue, outcome.Reason);
        Assert.Null(outcome.RequestId);
        Assert.False(File.Exists(_rig.Vault.Resolve(_rig.SeenIndexPath))); // nothing marked seen
    }

    [Fact]
    public async Task Collect_Force_BypassesTheHourGate()
    {
        await _rig.SeedConfigAsync();
        await _rig.AddEntryAsync();
        _rig.LocalNow = new DateTimeOffset(2026, 12, 25, 8, 0, 0, TimeSpan.Zero); // early morning

        var outcome = await _rig.Collector().CollectOnceAsync(force: true);
        Assert.Equal(WorkLogSubmissionOutcome.Created, outcome.Reason); // gate bypassed
        Assert.EndsWith("-00000", outcome.RequestId, StringComparison.Ordinal);
    }

    // -- the happy path: born-proposed daily submission (§16 row 1092 shape) ---------------------

    [Fact]
    public async Task Collect_DueDay_CreatesBornProposedSubmission_WithFixedSequenceAndTwoActions()
    {
        await _rig.SeedConfigAsync();
        _rig.LocalNow = new DateTimeOffset(2026, 12, 25, 19, 30, 0, TimeSpan.Zero); // ≥ 18:00
        await _rig.AddEntryAsync(ticket: "EVA-4711");
        await _rig.AddEntryAsync(); // no ticket
        await _rig.AddEntryAsync(kind: WorklogEntryRecord.KindInteraction, task: "noise-task-interaction");
        _rig.Llm.ResponseText = "# Cleaned daily report\n\n- EVA-4711 work landed\n";

        var outcome = await _rig.Collector().CollectOnceAsync();

        // -- outcome + id --------------------------------------------------------------------
        Assert.Equal(WorkLogSubmissionOutcome.Created, outcome.Reason);
        Assert.Equal("2026-12-25-00000", outcome.RequestId); // FIXED sequence (§16)
        Assert.True(outcome.CleanedByLlm);
        Assert.Equal(1, _rig.Llm.Calls);

        // -- pointer: directly in 02, ONE commit ---------------------------------------------
        Assert.True(File.Exists(_rig.Vault.Resolve(_rig.PointerRelative(outcome.RequestId!, RequestStage.Proposed))));
        Assert.False(Directory.Exists(_rig.Vault.Resolve(
            $"requests/WorkLogSubmission/Workflow/{RequestVaultStore.RequestedFolder}/{outcome.RequestId}")));

        // -- data folder: the canonical fixed-sequence layout ---------------------------------
        var data = _rig.Vault.Resolve(_rig.DataFolderRelative());
        Assert.True(File.Exists(Path.Combine(data, "metadata.json")));
        Assert.True(File.Exists(Path.Combine(data, "request.md")));
        Assert.True(File.Exists(Path.Combine(data, "proposal.md")));
        Assert.True(File.Exists(Path.Combine(data, "action-01.md")));
        Assert.True(File.Exists(Path.Combine(data, "action-02.md")));
        Assert.True(File.Exists(Path.Combine(data, "log.jsonl")));

        var metadata = RequestMetadataFile.Parse(
            await File.ReadAllTextAsync(Path.Combine(data, "metadata.json")),
            "WorkLogSubmission", _rig.DataFolderRelative());
        Assert.NotNull(metadata);
        Assert.Equal("WorkLogSubmission", metadata!.TaskType);
        Assert.Equal(RequestStatus.Proposed, metadata.Status); // born-proposed
        Assert.Equal("worklog:2026-12-25", metadata.ExternalId); // DATE dedup anchor

        // -- request.md = the day's worklog (kind filter applied, tickets summarized) ---------
        var requestMd = await File.ReadAllTextAsync(Path.Combine(data, "request.md"));
        Assert.Contains("Jira tickets: EVA-4711", requestMd, StringComparison.Ordinal);
        Assert.Contains("| Started | Ended | Kind |", requestMd, StringComparison.Ordinal);
        Assert.Contains("Wave 6 backend", requestMd, StringComparison.Ordinal);
        Assert.DoesNotContain("noise-task-interaction", requestMd, StringComparison.Ordinal); // internal noise excluded

        // -- proposal.md = the AI cleanup verbatim (the mock's deterministic rewrite) ----------
        Assert.Equal(_rig.Llm.ResponseText.Trim(), await File.ReadAllTextAsync(Path.Combine(data, "proposal.md")));

        // -- the two deterministic actions -----------------------------------------------------
        var action01 = await File.ReadAllTextAsync(Path.Combine(data, "action-01.md"));
        Assert.Contains("jira.tempo.submit", action01, StringComparison.Ordinal);
        Assert.Contains("EVA-4711", action01, StringComparison.Ordinal); // tickets ride the payload
        Assert.Contains("groups:", action01, StringComparison.Ordinal);  // Wave 7a: the Tempo submission input
        var action02 = await File.ReadAllTextAsync(Path.Combine(data, "action-02.md"));
        Assert.Contains("worklog.report", action02, StringComparison.Ordinal);
        Assert.Contains("wiki", action02, StringComparison.Ordinal); // config target

        // -- seen index: the day is marked ------------------------------------------------------
        var seenRaw = await File.ReadAllTextAsync(_rig.Vault.Resolve(_rig.SeenIndexPath));
        var seen = RequestSeenIndex.Parse(seenRaw);
        Assert.NotNull(seen);
        Assert.Equal(outcome.RequestId, seen!["worklog:2026-12-25"].RequestId);

        // -- the cache/detail surface sees the whole shape -------------------------------------
        var detail = await _rig.Requests.GetAsync("WorkLogSubmission", outcome.RequestId!);
        Assert.NotNull(detail);
        Assert.Equal(RequestStatus.Proposed, detail!.Request.Status);
        Assert.Equal(["jira.tempo.submit", "worklog.report"], detail.Actions.Select(a => a.Skill));
        Assert.False(string.IsNullOrWhiteSpace(detail.ProposalMarkdown));
        Assert.False(string.IsNullOrWhiteSpace(detail.RequestMarkdown));
    }

    // -- dedup on the DATE: seen index first, folder existence authoritative ----------------------

    [Fact]
    public async Task Collect_DayAlreadyFiled_AlreadyCollected()
    {
        await _rig.SeedConfigAsync();
        _rig.LocalNow = new DateTimeOffset(2026, 12, 25, 19, 0, 0, TimeSpan.Zero);
        await _rig.AddEntryAsync();

        var first = await _rig.Collector().CollectOnceAsync(force: true);
        Assert.Equal(WorkLogSubmissionOutcome.Created, first.Reason);

        var second = await _rig.Collector().CollectOnceAsync(force: true);
        Assert.Equal(WorkLogSubmissionOutcome.AlreadyCollected, second.Reason);
        Assert.Null(second.RequestId);
        Assert.Equal(1, _rig.Llm.Calls); // the dedup short-circuits BEFORE the LLM leg
    }

    [Fact]
    public async Task Collect_CorruptSeenIndex_FolderExistenceIsAuthoritative_AndHeals()
    {
        await _rig.SeedConfigAsync();
        await _rig.AddEntryAsync();
        var first = await _rig.Collector().CollectOnceAsync(force: true);
        Assert.Equal(WorkLogSubmissionOutcome.Created, first.Reason);

        // Corrupt the index — the data folder must still dedup the day (no duplicate filing).
        await _rig.Vault.WriteRecordAsync(_rig.SeenIndexPath, "{{{ not json",
            "test: corrupt seen index", expectedHash: null, commit: true);

        var second = await _rig.Collector().CollectOnceAsync(force: true);
        Assert.Equal(WorkLogSubmissionOutcome.AlreadyCollected, second.Reason);

        // The folder check healed the index (best-effort self-heal).
        var healed = RequestSeenIndex.Parse(await File.ReadAllTextAsync(_rig.Vault.Resolve(_rig.SeenIndexPath)));
        Assert.NotNull(healed);
        Assert.Equal(first.RequestId, healed!["worklog:2026-12-25"].RequestId);
    }

    [Fact]
    public async Task Collect_HealWithValidIndex_Merges_AndKeepsOtherDays()
    {
        // n1 (Wave-6 review): the heal path must MERGE into the parsed index — never
        // replace it with a single-entry state (inconsistent with SaveSeenAsync's
        // merge discipline). Simulated drift: a VALID index that lost today's entry
        // while the durable folder still exists.
        await _rig.SeedConfigAsync();
        await _rig.AddEntryAsync();
        var first = await _rig.Collector().CollectOnceAsync(force: true);
        Assert.Equal(WorkLogSubmissionOutcome.Created, first.Reason);

        // Drift: rewrite the index to contain ONLY another day (today's entry lost).
        await _rig.Vault.WriteRecordAsync(_rig.SeenIndexPath,
            RequestSeenIndex.Serialize(new Dictionary<string, SeenEntry>
            {
                ["worklog:2026-12-24"] = new SeenEntry("2026-12-24-00000", _rig.Now.AddDays(-1)),
            }),
            "test: simulate seen-index drift", expectedHash: null, commit: true);

        var second = await _rig.Collector().CollectOnceAsync(force: true);
        Assert.Equal(WorkLogSubmissionOutcome.AlreadyCollected, second.Reason); // the folder still dedups

        // The heal MERGED: BOTH days survive in the index.
        var healed = RequestSeenIndex.Parse(await File.ReadAllTextAsync(_rig.Vault.Resolve(_rig.SeenIndexPath)));
        Assert.NotNull(healed);
        Assert.Equal(2, healed.Count);
        Assert.Equal(first.RequestId, healed["worklog:2026-12-25"]!.RequestId);
        Assert.Equal("2026-12-24-00000", healed["worklog:2026-12-24"]!.RequestId);
    }

    [Fact]
    public async Task Collect_MidnightStraddle_FilesUnderTheCollectorsDay()
    {
        // m2 (Wave-6 review): the day string / externalId come from the COLLECTOR's
        // clock, but the pipeline clock can run up to the LLM-leg timeout later —
        // a first pass straddling UTC midnight must never file the day under the
        // NEXT day's folder (the next day's pass would then "see the folder" and
        // silently skip). The collector pins CreatedAt; the pipeline honors it
        // (same discipline as CreateAsync:185).
        await _rig.SeedConfigAsync();
        _rig.Now = new DateTimeOffset(2026, 12, 25, 23, 59, 50, TimeSpan.Zero); // collector's day anchor
        _rig.LocalNow = new DateTimeOffset(2026, 12, 25, 23, 59, 50, TimeSpan.Zero);
        _rig.PipelineNow = new DateTimeOffset(2026, 12, 26, 0, 0, 5, TimeSpan.Zero); // straddled during the LLM leg
        await _rig.AddEntryAsync(); // startedAt = Now-90min — same (collector) day
        _rig.Llm.ResponseText = "# Cleaned\n";

        var outcome = await _rig.Collector().CollectOnceAsync(force: true);

        Assert.Equal(WorkLogSubmissionOutcome.Created, outcome.Reason);
        Assert.Equal("2026-12-25-00000", outcome.RequestId); // the collector's day, NOT 2026-12-26
        Assert.True(File.Exists(_rig.Vault.Resolve(
            _rig.PointerRelative("2026-12-25-00000", RequestStage.Proposed))));
        Assert.True(Directory.Exists(_rig.Vault.Resolve(
            "requests/WorkLogSubmission/Data/2026/12/25/00000")));
        Assert.False(Directory.Exists(_rig.Vault.Resolve(
            "requests/WorkLogSubmission/Data/2026/12/26"))); // never the straddled day
    }

    // -- empty day: skip WITHOUT marking seen (self-heal if entries appear later) -----------------

    [Fact]
    public async Task Collect_NoEntries_SkipsWithoutSeenMark_ThenFilesWhenEntriesAppear()
    {
        await _rig.SeedConfigAsync();

        var empty = await _rig.Collector().CollectOnceAsync(force: true);
        Assert.Equal(WorkLogSubmissionOutcome.NoEntries, empty.Reason);
        Assert.False(File.Exists(_rig.Vault.Resolve(_rig.SeenIndexPath))); // NOT marked seen

        await _rig.AddEntryAsync(); // entries appear later the same day
        var filed = await _rig.Collector().CollectOnceAsync(force: true);
        Assert.Equal(WorkLogSubmissionOutcome.Created, filed.Reason);
    }

    // -- kind filter: only the user-visible worklog rides the submission --------------------------

    [Fact]
    public async Task Collect_InternalNoiseKinds_Excluded_ManualAndActivityIncluded()
    {
        await _rig.SeedConfigAsync();
        await _rig.AddEntryAsync(kind: WorklogEntryRecord.KindInteraction, task: "noise-interaction");
        await _rig.AddEntryAsync(kind: WorklogEntryRecord.KindInactivity, task: "noise-inactivity");
        await _rig.AddEntryAsync(kind: WorklogEntryRecord.KindIdleCapture, task: "noise-idle");

        var onlyNoise = await _rig.Collector().CollectOnceAsync(force: true);
        Assert.Equal(WorkLogSubmissionOutcome.NoEntries, onlyNoise.Reason);

        await _rig.AddEntryAsync(kind: WorklogEntryRecord.KindManual, task: "manual-note-task");
        var filed = await _rig.Collector().CollectOnceAsync(force: true);
        Assert.Equal(WorkLogSubmissionOutcome.Created, filed.Reason);

        var requestMd = await File.ReadAllTextAsync(
            _rig.Vault.Resolve(Path.Combine(_rig.DataFolderRelative(), "request.md")));
        Assert.Contains("manual-note-task", requestMd, StringComparison.Ordinal);
        Assert.DoesNotContain("noise-interaction", requestMd, StringComparison.Ordinal);
        Assert.DoesNotContain("noise-inactivity", requestMd, StringComparison.Ordinal);
        Assert.DoesNotContain("noise-idle", requestMd, StringComparison.Ordinal);
    }

    // -- the bounded cleanup leg: every failure path falls back to the worklog text (§8) ---------

    private static string ExpectedWorklogMarkdown(WorkLogSubmissionTestRig rig) =>
        WorkLogSubmissionPrompts.BuildRequestMarkdown("2026-12-25", rig.DayRows);

    [Fact]
    public async Task Collect_LlmTimeout_FallsBackToTheWorklogText()
    {
        await _rig.SeedConfigAsync();
        await _rig.AddEntryAsync();
        var hanging = new HangingLlmProvider();

        var outcome = await _rig.Collector(provider: hanging, llmTimeout: TimeSpan.FromMilliseconds(100))
            .CollectOnceAsync(force: true);

        Assert.Equal(WorkLogSubmissionOutcome.Created, outcome.Reason);
        Assert.False(outcome.CleanedByLlm); // the leg timed out — honest fallback
        Assert.Equal(1, hanging.Calls);
        Assert.Equal(ExpectedWorklogMarkdown(_rig),
            await File.ReadAllTextAsync(_rig.Vault.Resolve(
                Path.Combine(_rig.DataFolderRelative(), "proposal.md"))));
    }

    [Fact]
    public async Task Collect_LlmFault_FallsBackToTheWorklogText()
    {
        await _rig.SeedConfigAsync();
        await _rig.AddEntryAsync();
        _rig.Llm.Fault = new InvalidOperationException("provider down");

        var outcome = await _rig.Collector().CollectOnceAsync(force: true);

        Assert.Equal(WorkLogSubmissionOutcome.Created, outcome.Reason);
        Assert.False(outcome.CleanedByLlm);
        Assert.Equal(1, _rig.Llm.Calls);
        Assert.Equal(ExpectedWorklogMarkdown(_rig),
            await File.ReadAllTextAsync(_rig.Vault.Resolve(
                Path.Combine(_rig.DataFolderRelative(), "proposal.md"))));
    }

    [Fact]
    public async Task Collect_LlmBlankAnswer_FallsBackToTheWorklogText()
    {
        await _rig.SeedConfigAsync();
        await _rig.AddEntryAsync();
        _rig.Llm.ResponseText = "   \n\t ";

        var outcome = await _rig.Collector().CollectOnceAsync(force: true);

        Assert.Equal(WorkLogSubmissionOutcome.Created, outcome.Reason);
        Assert.False(outcome.CleanedByLlm);
        Assert.Equal(ExpectedWorklogMarkdown(_rig),
            await File.ReadAllTextAsync(_rig.Vault.Resolve(
                Path.Combine(_rig.DataFolderRelative(), "proposal.md"))));
    }

    // -- the domain caps: an oversized day is capped, never rejected forever (10E-MAJOR class) ----

    [Fact]
    public async Task Collect_OversizedDay_IsCapped_InsideEveryDomainLimit()
    {
        await _rig.SeedConfigAsync();
        // 40 entries × ~1.6 KB of task text → ~66 KB of markdown, over the collector cap.
        for (var i = 0; i < 40; i++)
            await _rig.AddEntryAsync(task: $"task-{i:D3}-" + new string('w', 1500));
        _rig.Llm.ResponseText = "   "; // blank answer → the deterministic fallback (the capped worklog text)

        var outcome = await _rig.Collector().CollectOnceAsync(force: true);

        Assert.Equal(WorkLogSubmissionOutcome.Created, outcome.Reason);
        var proposal = await File.ReadAllTextAsync(_rig.Vault.Resolve(
            Path.Combine(_rig.DataFolderRelative(), "proposal.md")));
        Assert.True(proposal.Length <= WorkLogSubmissionCollectorService.MaxWorklogContentChars);
        Assert.Contains(WorkLogSubmissionPrompts.TruncationMarker, proposal, StringComparison.Ordinal);

        // The request body and the action payloads stay inside their own limits too.
        var detail = await _rig.Requests.GetAsync("WorkLogSubmission", outcome.RequestId!);
        Assert.NotNull(detail);
        Assert.True(detail!.RequestMarkdown!.Length <= RequestLimits.MaxBodyLength);
        foreach (var action in detail.Actions)
            Assert.True((action.Payload ?? string.Empty).Length <= RequestLimits.MaxPayloadLength,
                $"{action.Skill} payload must stay inside the domain limit");
    }

    [Fact]
    public async Task Collect_QuoteDenseDay_StaysInsidePayloadLimit_ThroughTheRecap()
    {
        // m1 (Wave-6 review): Frontmatter.Quote DOUBLES every \n/"/\ — a quote-dense
        // day (code/JSON in the notes) pushes the payload past MaxPayloadLength even
        // when the RAW markdown fits its 61 440-char cap. Measure-then-recap must
        // shrink the entries markdown and file — never a fail-forever day with 60 s
        // retry/log spam. 60 KB of pure quote characters: raw stays under the cap,
        // the quoted payload would double to ~120 KB without the recap.
        await _rig.SeedConfigAsync();
        await _rig.AddEntryAsync(task: new string('"', 60_000));
        _rig.Llm.ResponseText = "# Cleaned\n";

        var outcome = await _rig.Collector().CollectOnceAsync(force: true);

        Assert.Equal(WorkLogSubmissionOutcome.Created, outcome.Reason); // files, never throws
        var detail = await _rig.Requests.GetAsync("WorkLogSubmission", outcome.RequestId!);
        Assert.NotNull(detail);
        foreach (var action in detail!.Actions)
            Assert.True((action.Payload ?? string.Empty).Length <= RequestLimits.MaxPayloadLength,
                $"{action.Skill} payload must stay inside the domain limit after the recap");
    }

    // -- single-flight: concurrent passes never double-file a day ----------------------------------

    [Fact]
    public async Task Collect_ConcurrentPasses_FileTheDayExactlyOnce()
    {
        await _rig.SeedConfigAsync();
        await _rig.AddEntryAsync();

        // ONE service instance — the production DI shape (singleton): its gate is the
        // single-flight boundary the test asserts.
        var collector = _rig.Collector();
        var results = await Task.WhenAll(
            collector.CollectOnceAsync(force: true),
            collector.CollectOnceAsync(force: true));

        Assert.Single(results, r => r.Reason == WorkLogSubmissionOutcome.Created);
        Assert.Single(results, r => r.Reason == WorkLogSubmissionOutcome.AlreadyCollected);
    }

    // -- the MockProvider cleanup branch (§13: the tested path runs without a model) ---------------

    [Fact]
    public async Task MockLlmProvider_CleanupMarker_AnswersWithDeterministicFormattingOnlyRewrite()
    {
        var provider = new MockLlmProvider();
        var prompt = WorkLogSubmissionPrompts.Build(
            "2026-12-25", "  # Report\n\n\n- line one\n- line two\n\n  ");

        var response = await provider.CompleteAsync(
            new LlmRequest([new LlmMessage("user", prompt)], Temperature: 0));

        Assert.False(string.IsNullOrWhiteSpace(response.Text));
        Assert.Contains("line one", response.Text!, StringComparison.Ordinal);
        Assert.Contains("line two", response.Text!, StringComparison.Ordinal);
        Assert.DoesNotContain(WorkLogSubmissionPrompts.CleanupMarker, response.Text!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MockLlmProvider_CleanupMarker_MalformedPrompt_NeverEmpty()
    {
        var provider = new MockLlmProvider();
        var prompt = WorkLogSubmissionPrompts.CleanupMarker + "\ngarbage without worklog tags";

        var response = await provider.CompleteAsync(
            new LlmRequest([new LlmMessage("user", prompt)], Temperature: 0));

        Assert.False(string.IsNullOrWhiteSpace(response.Text)); // never an empty proposal
    }

    // -- the loop service: interval clamping + kill-switch shape ------------------------------------

    [Fact]
    public void WorkLogSubmissionLoopService_ClampsTheScanInterval()
    {
        var collector = _rig.Collector();

        Assert.Equal(TimeSpan.FromSeconds(1), new WorkLogSubmissionLoopService(collector, scanSeconds: 0).Tick);
        Assert.Equal(TimeSpan.FromSeconds(3600), new WorkLogSubmissionLoopService(collector, scanSeconds: 99_999).Tick);
        Assert.Equal(TimeSpan.FromSeconds(45), new WorkLogSubmissionLoopService(collector, scanSeconds: 45).Tick);
    }

    // -- Wave 7a: the groups payload (the authoritative Tempo submission input) ----------------------

    [Fact]
    public void BuildGroupsJson_GroupsPerTicket_KeepsEntryDurations_AndSkipsUnticketed()
    {
        WorklogEntryRow Entry(string id, string? started, string? ended, string? ticket) =>
            new(id, started!, ended, null, "task-" + id, null, "activity", null, null, null,
                null, null, null, "activity", ticket, null);

        var rows = new[]
        {
            Entry("1", "2026-12-25T09:00:00Z", "2026-12-25T10:00:00Z", "MP-1"), // 3600 s
            Entry("2", "2026-12-25T11:00:00Z", "2026-12-25T11:30:00Z", "MP-1"), // 1800 s
            Entry("3", "2026-12-25T13:00:00Z", null, "MP-2"),                   // open → 0 s
            Entry("4", "2026-12-25T14:00:00Z", "2026-12-25T14:10:00Z", null),   // unticketed → excluded
        };

        var json = WorkLogSubmissionCollectorService.BuildGroupsJson(rows);
        var array = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsArray();

        Assert.Equal(2, array.Count); // MP-1 + MP-2 (unticketed never rides the payload)

        var group1 = array[0]!.AsObject();
        Assert.Equal("MP-1", (string)group1["ticket"]!);
        var entries1 = group1["entries"]!.AsArray();
        Assert.Equal(2, entries1.Count);
        Assert.Equal(3600, entries1[0]!["seconds"]!.GetValue<long>());
        Assert.Equal(1800, entries1[1]!["seconds"]!.GetValue<long>());

        var group2 = array[1]!.AsObject();
        Assert.Equal("MP-2", (string)group2["ticket"]!);
        var openEntry = group2["entries"]![0]!.AsObject();
        Assert.Equal(0, openEntry["seconds"]!.GetValue<long>()); // the honest zero
        Assert.Null(openEntry["endedAt"]);                        // …and the missing end stamp
    }

    [Fact]
    public void BuildGroupsJson_IsBounded_ByTheEntryCap_AndTheQuotedByteBudget()
    {
        // Review M1 (Wave-7a fixes): BOTH bounds apply — the documented entry cap AND
        // the QUOTED byte budget. Quote-dense entries (full ISO stamps with offset —
        // Frontmatter.Quote doubles every ") push 500 entries past the 48 KB quoted
        // budget, so the LAST entries are dropped (they ride the markdown only) until
        // the quoted size fits — the payload builder never has to shrink the entries
        // markdown to empty to fit under the cap (the old daily-failure defect).
        var rows = Enumerable.Range(0, WorkLogSubmissionCollectorService.MaxGroupedEntries + 50)
            .Select(i => new WorklogEntryRow(
                i.ToString(),
                "2026-12-25T09:00:00.1234567+02:00",
                "2026-12-25T09:00:01.1234567+02:00",
                null,
                "task", null, "activity", null, null, null, null, null, null,
                "activity", "MP-BULK", null))
            .ToArray();

        var json = WorkLogSubmissionCollectorService.BuildGroupsJson(rows);
        var entries = System.Text.Json.Nodes.JsonNode.Parse(json)![0]!["entries"]!.AsArray();

        // The budget kicked in: strictly FEWER than the entry cap rode …
        Assert.True(entries.Count < WorkLogSubmissionCollectorService.MaxGroupedEntries,
            $"the byte budget did not drop any entries ({entries.Count} rode)");
        // … and the quoted size is inside the budget.
        Assert.True(Frontmatter.Quote(json).Length <=
            WorkLogSubmissionCollectorService.GroupsQuotedBudgetChars);
    }
}
