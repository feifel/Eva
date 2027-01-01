using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;

namespace Eva.Tests;

/// <summary>
/// The request vault store (§6.10/SPECS2 §2–§4): pointer format + traversal guards,
/// per-type-per-day id allocation (in-memory + restart scan), atomic pointer moves
/// (exactly-one-folder invariant), append-only log with half-line truncation and the
/// conflict-checked metadata RMW. Hermetic rig: temp vault + SQLite cache (the same
/// wiring the production DI uses).
/// </summary>
public sealed class RequestVaultStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eva-req-vault-{Guid.NewGuid():N}");
    private readonly EvaCache _cache;
    private readonly VaultStore _vault;
    private readonly RequestVaultStore _store;

    public RequestVaultStoreTests()
    {
        Directory.CreateDirectory(_root);
        _cache = new EvaCache(Path.Combine(_root, "cache.db"));
        _cache.InitializeAsync().GetAwaiter().GetResult();
        _vault = new VaultStore(_root, hashes: new SqliteRecordHashStore(_cache));
        _vault.EnsureRepositoryAsync().GetAwaiter().GetResult();
        _store = new RequestVaultStore(_vault);
    }

    public void Dispose()
    {
        EvaCache.GcTryDelete(Path.Combine(_root, "cache.db"));
        TestDirectory.Delete(_root);
    }

    private static readonly DateTimeOffset Day = new(2026, 12, 24, 9, 15, 0, TimeSpan.FromHours(1));

    private RequestRecord NewRecord(string taskType = "Mails", string subject = "Test",
        string? externalId = null) => new(
        Id: string.Empty,
        TaskType: taskType,
        ExternalId: externalId ?? "manual:test",
        Source: new RequestSource("manual", externalId ?? "manual:test", null),
        CreatedAt: Day,
        Status: RequestStatus.Requested,
        Priority: "normal",
        Subject: subject,
        Participants: ["alice@contoso.com"],
        DataPath: string.Empty);

    // -- pointer format ----------------------------------------------------------------------------

    [Fact]
    public async Task LogSnapshots_CanRunAlongsideAtomicAppends()
    {
        var (_, dataPath, _) = await _store.CreateRequestAsync(NewRecord(), "Fixture");
        var payload = new string('x', 64 * 1024);
        await _store.AppendLogEventAsync(dataPath,
            RequestLogEvent.ActionExecuted(Day, "action-01", payload), "fixture", commit: false);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readers = Enumerable.Range(0, 4).Select(async _ =>
        {
            await start.Task;
            for (var i = 0; i < 12; i++)
            {
                var log = await _store.ReadLogAsync(dataPath);
                Assert.InRange(log.Count, 2, 14);
                Assert.Equal("request.created", log[0].Event);
                Assert.All(log.Skip(1), e => Assert.Equal(payload, e.Result));
            }
        }).ToArray();
        var writer = AppendAsync();
        start.SetResult();
        await Task.WhenAll(readers.Append(writer));
        Assert.Equal(14, (await _store.ReadLogAsync(dataPath)).Count);

        async Task AppendAsync()
        {
            await start.Task;
            for (var i = 0; i < 12; i++)
                await _store.AppendLogEventAsync(dataPath,
                    RequestLogEvent.ActionExecuted(Day, "action-01", payload), "fixture", commit: false);
        }
    }

    [Fact]
    public async Task CreateRequest_WritesFullDataFolder_SingleLinePointer_Committed()
    {
        var baseline = await _vault.Git.CommitCountAsync();

        var (record, dataPath, pointerPath) = await _store.CreateRequestAsync(NewRecord(), "Do the thing.");

        // id shape + data folder layout (§6.10: Data/yyyy/MM/dd/#####).
        Assert.Matches("^2026-12-24-\\d{5}$", record.Id);
        Assert.Equal("requests/Mails/Data/2026/12/24/00001", dataPath);
        Assert.Equal("requests/Mails/Workflow/01-Requests/" + record.Id + ".ptr", pointerPath);

        // The data folder holds the permanent record files + an empty attachments/.
        foreach (var file in new[] { "metadata.json", "request.md", "log.jsonl" })
            Assert.True(File.Exists(_vault.Resolve($"{dataPath}/{file}")), $"{file} missing");
        Assert.True(Directory.Exists(_vault.Resolve($"{dataPath}/attachments")));

        // Pointer: exactly one line, forward slashes, relative (SPECS2 §3.1).
        var content = await File.ReadAllTextAsync(_vault.Resolve(pointerPath));
        var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);
        Assert.Equal("../../Data/2026/12/24/00001", lines[0].Trim());
        Assert.DoesNotContain("\\", lines[0]);

        // The pointer resolves back to the data folder (validation path exercised).
        var resolved = _store.ResolvePointer("Mails", pointerPath, content);
        Assert.Equal(dataPath, resolved);

        // metadata.json carries the current state (§3.3 shape).
        var metadata = await File.ReadAllTextAsync(_vault.Resolve($"{dataPath}/metadata.json"));
        Assert.Contains("\"id\": \"" + record.Id + "\"", metadata);
        Assert.Contains("\"taskType\": \"Mails\"", metadata);
        Assert.Contains("\"status\": \"requested\"", metadata);

        // log.jsonl starts with request.created (actor collector).
        var log = await _store.ReadLogAsync(dataPath);
        var created = Assert.Single(log);
        Assert.Equal("request.created", created.Event);
        Assert.Equal("collector", created.Actor);

        // One commit per transition (§6.7 user-paced).
        Assert.Equal(baseline + 1, await _vault.Git.CommitCountAsync());
    }

    // -- pointer traversal guards (§9) -------------------------------------------------------------------

    [Fact]
    public async Task ResolvePointer_RejectsTraversalAbsoluteAndForeignPaths()
    {
        var (record, dataPath, pointerPath) = await _store.CreateRequestAsync(NewRecord(), null);

        // Traversal escaping the requests tree.
        Assert.Throws<VaultException>(() =>
            _store.ResolvePointer("Mails", pointerPath, "../../../evil"));

        // Absolute path.
        Assert.Throws<VaultException>(() =>
            _store.ResolvePointer("Mails", pointerPath, "/etc/passwd"));

        // Backslashes / drive colons (Windows aliases).
        Assert.Throws<VaultException>(() =>
            _store.ResolvePointer("Mails", pointerPath, "..\\..\\Data\\2026\\12\\24\\00001"));
        Assert.Throws<VaultException>(() =>
            _store.ResolvePointer("Mails", pointerPath, "C:\\Data"));

        // A valid relative path pointing OUTSIDE the task type's Data/ (sibling task type).
        Assert.Throws<VaultException>(() =>
            _store.ResolvePointer("Mails", pointerPath, "../../Other/Data/2026/12/24/00001"));

        // Multi-line pointer content.
        Assert.Throws<VaultException>(() =>
            _store.ResolvePointer("Mails", pointerPath, "../../Data/2026/12/24/00001\nextra"));

        // The untouched pointer still resolves (the guard never breaks the happy path).
        var ok = _store.ResolvePointer("Mails", pointerPath, "../../Data/2026/12/24/00001");
        Assert.Equal(dataPath, ok);
    }

    [Fact]
    public async Task ResolvePointer_RejectsMissingDataFolder()
    {
        // A pointer whose target folder does not exist is refused (the record must exist).
        Assert.Throws<VaultException>(() =>
            _store.ResolvePointer("Mails",
                "requests/Mails/Workflow/01-Requests/2026-12-24-99999.ptr",
                "../../Data/2026/12/24/99999"));
    }

    // -- id allocation (§6.10: sequence per task type per day) ------------------------------------------

    [Fact]
    public async Task AllocateId_IsPerTaskTypePerDay_ZeroPaddedMonotonic()
    {
        var first = await _store.AllocateIdAsync("Mails", Day);
        var second = await _store.AllocateIdAsync("Mails", Day);
        var otherType = await _store.AllocateIdAsync("JiraBlockers", Day);
        var nextDay = await _store.AllocateIdAsync("Mails", Day.AddDays(1));

        Assert.Equal("2026-12-24-00001", first);
        Assert.Equal("2026-12-24-00002", second);
        Assert.Equal("2026-12-24-00001", otherType); // independent sequence per type
        Assert.Equal("2026-12-25-00001", nextDay);   // resets per day
    }

    [Fact]
    public async Task AllocateId_AfterRestart_ContinuesFromExistingFoldersAndPointers()
    {
        // First "run": create two requests (data folders exist).
        await _store.CreateRequestAsync(NewRecord(), null);
        await _store.CreateRequestAsync(NewRecord(), null);

        // A NEW store instance over the SAME vault (restart: in-memory counters gone).
        var restarted = new RequestVaultStore(_vault);
        var next = await restarted.AllocateIdAsync("Mails", Day);
        Assert.Equal("2026-12-24-00003", next);

        // A pointer whose data folder was deleted externally must NOT cause a re-used
        // sequence — the pointer scan keeps the id space monotonic.
        Directory.Delete(_vault.Resolve("requests/Mails/Data/2026/12/24/00002"), recursive: true);
        var orphanScanner = new RequestVaultStore(_vault); // in-memory counters empty again
        var afterOrphan = await orphanScanner.AllocateIdAsync("Mails", Day);
        Assert.Equal("2026-12-24-00003", afterOrphan); // 00002 is NOT re-used (its pointer survives)
    }

    // -- atomic moves: the exactly-one-folder invariant -----------------------------------------------------

    [Fact]
    public async Task MovePointer_KeepsExactlyOneFolderInvariant()
    {
        var (record, dataPath, pointerPath) = await _store.CreateRequestAsync(NewRecord(), null);

        await _store.MovePointerAsync("Mails", record.Id,
            RequestStage.Requested, RequestStage.Proposed, "requests: move test");

        AssertPointerExistsInExactlyOneFolder(record.Id);

        // The moved pointer keeps its content (the data folder is unchanged).
        var moved = _vault.Resolve("requests/Mails/Workflow/02-AiActionProposals/" + record.Id + ".ptr");
        Assert.True(File.Exists(moved));
        Assert.Equal("../../Data/2026/12/24/00001",
            (await File.ReadAllTextAsync(moved)).Split('\n')[0].Trim());
        Assert.False(File.Exists(_vault.Resolve(pointerPath)));

        // Deleting the pointer (reject/executor path) leaves zero folders holding it.
        await _store.DeletePointerAsync("Mails", RequestStage.Proposed,
            record.Id + ".ptr", "requests: delete test");
        AssertPointerExistsInExactlyOneFolder(record.Id, expectedCount: 0);

        // The DATA folder survives (permanent audit record, §6.10).
        Assert.True(Directory.Exists(_vault.Resolve(dataPath)));
    }

    [Fact]
    public async Task MovePointer_Conflicts_WhenTargetAlreadyHoldsAPointer()
    {
        var (record, _, _) = await _store.CreateRequestAsync(NewRecord(), null);

        // A hostile/external pointer already sits in 02.
        await _vault.WriteRecordAsync(
            "requests/Mails/Workflow/02-AiActionProposals/" + record.Id + ".ptr",
            "../../Data/2026/12/24/00001\n", "seed");

        await Assert.ThrowsAsync<RequestConflictException>(() => _store.MovePointerAsync(
            "Mails", record.Id, RequestStage.Requested, RequestStage.Proposed, "move"));
    }

    [Fact]
    public async Task DeletePointer_AlreadyGone_FlushesPendingTransitionWrites()
    {
        // Review 10B-MINOR-7b: when the pointer was already deleted externally,
        // DeleteRecordAsync returns false WITHOUT committing — the transition
        // boundary must not silently not fire: the store flushes the caller's
        // uncommitted writes under the same message (one commit per transition).
        var (record, dataPath, _) = await _store.CreateRequestAsync(NewRecord(), null);
        var baseline = await _vault.Git.CommitCountAsync();

        // An uncommitted transition write (log/metadata/action files ride the same
        // boundary in the pipeline) — on disk, NOT committed.
        await _store.WriteDataFileAsync(dataPath, "pending.md", "pending transition content");
        Assert.Equal(baseline, await _vault.Git.CommitCountAsync());

        // The pointer is already gone (external change) → the delete returns false.
        var deleted = await _store.DeletePointerAsync(
            "Mails", RequestStage.Requested, "does-not-exist.ptr", "requests: flush test");
        Assert.False(deleted);

        // The boundary fired anyway: the pending write is committed and the tree is
        // clean — nothing dangles in the working tree.
        Assert.Equal(baseline + 1, await _vault.Git.CommitCountAsync());
        Assert.Empty(await _vault.Git.StatusPorcelainAsync());
        Assert.True(File.Exists(_vault.Resolve($"{dataPath}/pending.md")));
    }

    // -- log.jsonl: append-only + half-line truncation --------------------------------------------------------

    [Fact]
    public async Task Log_AppendIsAppendOnly_AndHalfWrittenLastLineIsTruncatedOnNextAccess()
    {
        var (record, dataPath, _) = await _store.CreateRequestAsync(NewRecord(), null);
        var logPath = $"{dataPath}/log.jsonl";

        // Simulate a crash mid-write: a half JSON line behind the valid one.
        await File.AppendAllTextAsync(_vault.Resolve(logPath),
            "{\"at\":\"2026-12-24T10:00:00+01:00\",\"actor\":\"proposer\",\"eve");

        // The READ detects it (the half line is skipped, the file is NOT rewritten).
        var before = await _store.ReadLogAsync(dataPath);
        Assert.Single(before);

        // The next WRITE access truncates the half line and appends the new event.
        await _store.AppendLogEventAsync(dataPath,
            RequestLogEvent.Proposed(Day.AddMinutes(5), ["action-01"]),
            commitMessage: "test append");

        var lines = (await File.ReadAllTextAsync(_vault.Resolve(logPath)))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length); // the half line is GONE

        var events = await _store.ReadLogAsync(dataPath);
        Assert.Equal(2, events.Count);
        Assert.Equal("request.created", events[0].Event);
        Assert.Equal("proposal.created", events[1].Event);

        // Every surviving line is parseable JSON (§3.7).
        foreach (var line in lines)
            Assert.NotNull(RequestLogLine.Parse(line));
    }

    // -- metadata conflict-checked RMW (§6.7) --------------------------------------------------------------------

    [Fact]
    public async Task UpdateMetadata_ExternalChange_IsDetected_AndRetried()
    {
        var (record, dataPath, _) = await _store.CreateRequestAsync(NewRecord(), null);
        var metadataPath = _vault.Resolve($"{dataPath}/metadata.json");

        var attempts = 0;
        var storeWithHook = new RequestVaultStore(_vault, beforeDurableWrite: (path, ct) =>
        {
            // First attempt only: an external writer edits the file between our read
            // and rename — the expectedHash must catch it (bounded retry, never clobber).
            if (path.EndsWith("metadata.json", StringComparison.Ordinal) && attempts == 0)
            {
                attempts++;
                return File.WriteAllTextAsync(metadataPath,
                    (File.ReadAllText(metadataPath))
                        .Replace("\"priority\": \"normal\"", "\"priority\": \"high\""));
            }
            return Task.CompletedTask;
        });

        var updated = await storeWithHook.UpdateMetadataAsync(dataPath,
            r => r with { Status = RequestStatus.Proposed }, "test flip");

        Assert.Equal(RequestStatus.Proposed, updated.Status);
        Assert.Equal(1, attempts); // the conflict fired exactly once, then the retry succeeded

        // The external edit survived the retry (no silent clobber, §6.7).
        var final = await File.ReadAllTextAsync(metadataPath);
        Assert.Contains("\"priority\": \"high\"", final);
        Assert.Contains("\"status\": \"proposed\"", final);
    }

    [Fact]
    public async Task UpdateMetadata_KeepsExternalEditWhenRetryExhausted()
    {
        var (record, dataPath, _) = await _store.CreateRequestAsync(NewRecord(), null);
        var metadataPath = _vault.Resolve($"{dataPath}/metadata.json");

        // Every attempt hits a DIFFERENT external edit → the bounded retry exhausts and
        // the external change survives (never a silent clobber, §6.7).
        var attempts = 0;
        var store = new RequestVaultStore(_vault, beforeDurableWrite: (path, ct) =>
        {
            if (!path.EndsWith("metadata.json", StringComparison.Ordinal))
                return Task.CompletedTask;
            attempts++;
            var n = attempts;
            // ALWAYS land a different edit (regex, not a fixed replacement — a fixed
            // string only fires once and the second attempt would silently succeed).
            return File.WriteAllTextAsync(metadataPath,
                System.Text.RegularExpressions.Regex.Replace(
                    File.ReadAllText(metadataPath),
                    "\"subject\": \"[^\"]*\"",
                    $"\"subject\": \"ExternalEdit-{n}\""));
        });

        await Assert.ThrowsAsync<RequestConflictException>(() => store.UpdateMetadataAsync(
            dataPath, r => r with { Status = RequestStatus.Proposed }, "test flip"));

        var text = await File.ReadAllTextAsync(metadataPath);
        Assert.Contains("\"subject\": \"ExternalEdit-3\"", text); // last external edit won
        Assert.Contains("\"status\": \"requested\"", text);       // our flip never landed
    }

    // -- helpers ---------------------------------------------------------------------------------------------

    private void AssertPointerExistsInExactlyOneFolder(string requestId, int expectedCount = 1)
    {
        var count = 0;
        foreach (var folder in new[] { "01-Requests", "02-AiActionProposals", "03-ApprovedActions" })
        {
            var dir = Path.Combine(_root, "requests", "Mails", "Workflow", folder);
            if (!Directory.Exists(dir))
                continue;
            count += Directory.EnumerateFiles(dir, requestId + "*.ptr").Count();
        }
        Assert.Equal(expectedCount, count);
    }
}
