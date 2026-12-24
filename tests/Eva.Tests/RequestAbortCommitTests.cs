using Eva.Backend.Services.Requests;

namespace Eva.Tests;

/// <summary>
/// The compensating boundary of the transitions (10B backlog item, fixed in 10C):
/// a transition that throws AFTER uncommitted durable writes must not leave the
/// vault working tree dirty (dangling writes would ride an unrelated future
/// commit and break "one commit per transition"). <c>RequestPipelineService</c>
/// answers with an ABORT-COMMIT — the pending writes are committed under an
/// explicit <c>requests: abort …</c> message, the pointer location stays the
/// status authority, the original exception is never masked — and a retry of the
/// transition succeeds.
///
/// NOTE: the rig keeps its SQLite cache inside the vault root (ChatConfirmationTests
/// precedent) — the cache's transient WAL/SHM files legitimately show as modified
/// and ride every commit; the assertions therefore pin the REQUESTS/ paths, never
/// absolute tree cleanliness.
/// </summary>
public sealed class RequestAbortCommitTests : IDisposable
{
    private readonly RequestTestRig _rig;
    private bool _failOnMetadata;

    public RequestAbortCommitTests()
    {
        // The seam fires BEFORE every durable write (metadata/log/action). We inject
        // the failure at the METADATA write of the propose transition — by then the
        // action files, proposal.md and the log line are already on disk but
        // uncommitted (the pointer move would have carried them).
        _failOnMetadata = false;
        _rig = new RequestTestRig(beforeDurableWrite: (path, ct) =>
            _failOnMetadata && path.EndsWith("metadata.json", StringComparison.Ordinal)
                ? throw new InvalidOperationException("injected failure before the metadata write")
                : Task.CompletedTask);
    }

    public void Dispose() => _rig.Dispose();

    /// <summary>Porcelain lines that are NOT the cache's transient files.</summary>
    private async Task<List<string>> NonCacheStatusAsync()
    {
        var porcelain = await _rig.Vault.Git.StatusPorcelainAsync();
        return porcelain.Where(l => !l.Contains("cache.db", StringComparison.Ordinal)).ToList();
    }

    [Fact]
    public async Task FailedTransition_CommitsAnAbort_KeepsTheTreeClean_RetrySucceeds()
    {
        var created = await _rig.Service.CreateAsync(
            new CreateRequestInput("Mails", "Abort test", null, null, null, null));
        var commitsBefore = await _rig.Vault.Git.CommitCountAsync();

        // -- the transition throws after the durable writes ----------------------------------------
        _failOnMetadata = true;
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _rig.Service.ProposeAsync("Mails", created.Id,
                [new ProposeActionInput("NoAction", "nothing")]));

        // No REQUESTS/ file is left dirty — the abort commit swept the dangling writes.
        Assert.Empty(await NonCacheStatusAsync());

        // The abort commit exists, is named after the failed operation, and is the
        // ONE new commit of the failed pass.
        Assert.Equal(commitsBefore + 1, await _rig.Vault.Git.CommitCountAsync());
        var logLines = await _rig.Vault.Git.LogOnelineAsync(5);
        Assert.Contains(logLines, l => l.Contains("requests: abort propose", StringComparison.Ordinal));

        // The pointer never moved (location = status authority) and the metadata on
        // disk still says requested (its write was the one that failed).
        var found = await _rig.Store.FindPointerAsync("Mails", created.Id);
        Assert.Equal(RequestStage.Requested, found!.Value.Stage);
        var metadata = await File.ReadAllTextAsync(
            _rig.Vault.Resolve($"{created.DataPath}/metadata.json"));
        Assert.Contains("\"status\": \"requested\"", metadata, StringComparison.Ordinal);

        // -- the retry of the SAME transition succeeds (nothing was half-applied) ------------------
        _failOnMetadata = false;
        await _rig.Service.ProposeAsync("Mails", created.Id,
            [new ProposeActionInput("NoAction", "nothing")]);

        found = await _rig.Store.FindPointerAsync("Mails", created.Id);
        Assert.Equal(RequestStage.Proposed, found!.Value.Stage);
        Assert.NotNull(await _rig.Store.ReadActionAsync(created.DataPath, "action-01"));
        Assert.Empty(await NonCacheStatusAsync());
    }

    [Fact]
    public async Task AbortCommit_IsANoOpOnACleanTree()
    {
        // A transition that fails BEFORE any durable write (illegal state) must not
        // touch request content at all: same pointer, same log, same files.
        // (Git-level "was a commit created?" is NOT asserted: the rig's cache lives
        // inside the vault root, so its transient WAL/SHM files can make the tree
        // dirty at any moment and ride an unrelated commit — ChatConfirmationTests
        // precedent. In production the cache is outside the vault.)
        var created = await _rig.Service.CreateAsync(
            new CreateRequestInput("Mails", "Clean fail", null, null, null, null));
        await _rig.Service.ProposeAsync("Mails", created.Id,
            [new ProposeActionInput("NoAction", "nothing")]);

        var filesBefore = SnapshotVaultRequests();
        var logBefore = (await _rig.Store.ReadLogAsync(created.DataPath)).Count;

        // Propose again → RequestConflictException from EnsureStatus, BEFORE writes.
        await Assert.ThrowsAsync<RequestConflictException>(
            () => _rig.Service.ProposeAsync("Mails", created.Id,
                [new ProposeActionInput("NoAction", "nothing")]));

        // Nothing changed: pointer still in 02, no new log events, no new/edited files.
        var found = await _rig.Store.FindPointerAsync("Mails", created.Id);
        Assert.Equal(RequestStage.Proposed, found!.Value.Stage);
        Assert.Equal(logBefore, (await _rig.Store.ReadLogAsync(created.DataPath)).Count);
        Assert.Equal(filesBefore, SnapshotVaultRequests());
    }

    /// <summary>Content snapshot of the requests/ tree (path → content hash).</summary>
    private Dictionary<string, string> SnapshotVaultRequests()
    {
        var root = Path.Combine(_rig.Root, "requests");
        var snapshot = new Dictionary<string, string>();
        if (!Directory.Exists(root))
            return snapshot;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            snapshot[Path.GetRelativePath(_rig.Root, file)] =
                Eva.Backend.Services.Storage.Vault.RecordHashing
                    .Compute(File.ReadAllText(file));
        return snapshot;
    }
}
