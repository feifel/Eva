using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;

namespace Eva.Tests;

/// <summary>
/// M1 regression (Wave-6 review): the restart-scan's data-folder branch must parse
/// the 5-char sequence folder name — before the fix it fed names to the 16-char
/// <see cref="RequestIds.TryParse"/> and the branch was DEAD since 10B: a
/// post-restart same-day allocation whose pointers were all consumed re-allocated
/// an existing sequence and <c>WriteUncommittedAsync</c> (expectedHash: null)
/// silently overwrote the permanent audit record. n3 regression: the
/// <c>fixedSequence</c> seam rejects foreign values.
/// </summary>
public sealed class RequestAllocationRestartTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eva-restart-test-{Guid.NewGuid():N}");
    private readonly EvaCache _cache;
    private readonly VaultStore _vault;

    public RequestAllocationRestartTests()
    {
        Directory.CreateDirectory(_root);
        _cache = new EvaCache(Path.Combine(_root, "cache.db"));
        _cache.InitializeAsync().GetAwaiter().GetResult();
        _vault = new VaultStore(_root, hashes: new SqliteRecordHashStore(_cache));
        _vault.EnsureRepositoryAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        EvaCache.GcTryDelete(Path.Combine(_root, "cache.db"));
        TestDirectory.Delete(_root);
    }

    private static RequestRecord Record(DateTimeOffset at) =>
        new(string.Empty, "General", null, new RequestSource("manual", null, null),
            at, RequestStatus.Requested, "Normal", "restart probe", [], string.Empty);

    [Fact]
    public async Task AllocateId_RestartScan_NeverRefilesAnExistingSequence()
    {
        var clock = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        var store1 = new RequestVaultStore(_vault);
        var (first, _, pointer) = await store1.CreateRequestAsync(Record(clock), null);
        Assert.EndsWith("-00001", first.Id);

        // Consume the pointer (a terminal transition deletes it; the DATA folder
        // stays as the permanent audit record) — the restart scan must find it there.
        File.Delete(_vault.Resolve(pointer));

        // "Restart": a fresh store over the same vault — its sequence map is empty,
        // so the scan runs. Before the M1 fix the folder branch dead-parsed the
        // 5-char name and re-allocated 00001 → overwrote the audit record.
        var store2 = new RequestVaultStore(_vault);
        var second = await store2.AllocateIdAsync("General", clock, CancellationToken.None);
        Assert.NotEqual(first.Id, second);
        Assert.EndsWith("-00002", second);

        // n3 companion: the fixed-daily 00000 pin never inflates the general max.
        Directory.CreateDirectory(_vault.Resolve("requests/General/Data/2026/12/25/00000"));
        var store3 = new RequestVaultStore(_vault);
        var third = await store3.AllocateIdAsync("General", clock, CancellationToken.None);
        Assert.EndsWith("-00002", third); // still 00002 — 00000 stays out of the max
    }

    [Fact]
    public async Task CreateProposedRequest_RejectsForeignFixedSequences()
    {
        var store = new RequestVaultStore(_vault);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.CreateProposedRequestAsync(
                Record(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero)),
                null,
                [new ProposeActionInput("NoAction", "x")],
                model: null,
                proposalMarkdown: null,
                fixedSequence: 5,
                CancellationToken.None));
    }
}