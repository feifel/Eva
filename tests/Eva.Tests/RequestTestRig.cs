using Eva.Backend.Services.Requests;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;

namespace Eva.Tests;

/// <summary>
/// Hermetic request-pipeline test rig: temp Git-backed vault + SQLite cache + event hub
/// + controllable clock. Mirrors <see cref="TodoTestRig"/>/<see cref="WikiTestRig"/> —
/// the production code paths (real vault store, real repositories, real state machine)
/// with no models, no adapters and no processes (§13 MockProvider discipline).
/// </summary>
internal sealed class RequestTestRig : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), $"eva-request-test-{Guid.NewGuid():N}");
    public EvaCache Cache { get; }
    public VaultStore Vault { get; }
    public RequestVaultStore Store { get; }
    public RequestRepository Repository { get; }
    public EvaEventHub Hub { get; } = new();
    public RequestPipelineService Service { get; }

    /// <summary>Controlled clock — the rig's "now" (defaults to a fixed local date).</summary>
    public DateTimeOffset Now { get; set; } = new(2026, 12, 24, 9, 15, 0, TimeSpan.FromHours(1));

    public RequestTestRig(
        RequestOptions? options = null,
        Func<string, CancellationToken, Task>? beforeDurableWrite = null)
    {
        Directory.CreateDirectory(Root);
        Cache = new EvaCache(Path.Combine(Root, "cache.db"));
        Cache.InitializeAsync().GetAwaiter().GetResult();
        Vault = new VaultStore(Root, hashes: new SqliteRecordHashStore(Cache));
        Vault.EnsureRepositoryAsync().GetAwaiter().GetResult();
        Store = new RequestVaultStore(Vault, beforeDurableWrite: beforeDurableWrite);
        Repository = new RequestRepository(Cache);
        Service = new RequestPipelineService(Store, Repository, Hub,
            options ?? new RequestOptions(), clock: () => Now);
    }

    /// <summary>Convenience: create a request through the service (manual intake).</summary>
    public Task<RequestRecord> CreateAsync(
        string taskType = "Mails",
        string subject = "Test request",
        string? body = null,
        string? externalId = null) =>
        Service.CreateAsync(new CreateRequestInput(taskType, subject, body, null, externalId, null));

    /// <summary>Tears the rig down: cache DB (GC-retry, WAL-aware), temp vault, hub.</summary>
    public void Dispose()
    {
        EvaCache.GcTryDelete(Path.Combine(Root, "cache.db"));
        TestDirectory.Delete(Root);
        Hub.Shutdown();
    }
}