using Eva.Backend.Abstractions;
using Eva.Backend.Services.Embeddings;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Wiki;

namespace Eva.Tests;

/// <summary>
/// Hermetic wiki test rig: temp vault + SQLite cache + event hub + controllable clock.
/// Mirrors <see cref="TodoTestRig"/> so persistence tests exercise the production code
/// paths (git-backed vault, real repositories, real cache) — no processes, no models.
/// Embeddings (Phase 6 Unit 2): pass an <see cref="IEmbeddingProvider"/> to wire the
/// full embed lifecycle (write path + identity + hybrid search); null = disabled.
/// </summary>
internal sealed class WikiTestRig : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), $"eva-wiki-test-{Guid.NewGuid():N}");
    public EvaCache Cache { get; }
    public VaultStore Vault { get; }
    public WikiRepository Repository { get; }
    public SettingsRepository Settings { get; }
    public EvaEventHub Hub { get; } = new();
    public WikiVaultService VaultService { get; }
    public WikiEmbeddingService? Embeddings { get; }
    public WikiService Service { get; }

    // Request pipeline (Phase 10D-2a) — the template-3 draft flow now lands as a
    // born-proposed WikiDraft request; the rig needs the real pipeline for that.
    public RequestVaultStore RequestStore { get; }
    public RequestRepository RequestRepository { get; }
    public RequestPipelineService Requests { get; }

    /// <summary>Controlled clock — the rig's "now" (defaults to real UTC now).</summary>
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

    public WikiTestRig(IEmbeddingProvider? embeddingProvider = null, EmbeddingOptions? embeddingOptions = null)
    {
        Directory.CreateDirectory(Root);
        Cache = new EvaCache(Path.Combine(Root, "cache.db"));
        Cache.InitializeAsync().GetAwaiter().GetResult();
        Vault = new VaultStore(Root, hashes: new SqliteRecordHashStore(Cache));
        Vault.EnsureRepositoryAsync().GetAwaiter().GetResult();
        Repository = new WikiRepository(Cache);
        Settings = new SettingsRepository(Cache);

        VaultService = new WikiVaultService(Vault, Repository);
        Embeddings = embeddingProvider is null
            ? null
            : new WikiEmbeddingService(
                Repository, Settings, embeddingProvider,
                embeddingOptions ?? new EmbeddingOptions { Enabled = true });
        Service = new WikiService(VaultService, Repository, Hub, clock: () => Now, embeddings: Embeddings);

        RequestStore = new RequestVaultStore(Vault);
        RequestRepository = new RequestRepository(Cache);
        Requests = new RequestPipelineService(RequestStore, RequestRepository, Hub,
            new RequestOptions(), clock: () => Now);
    }

    /// <summary>Rig with the deterministic mock embedding provider wired in (§13 —
    /// no model, no process).</summary>
    public static WikiTestRig WithMockEmbeddings(EmbeddingOptions? options = null) =>
        new(new MockEmbeddingProvider(), options ?? new EmbeddingOptions { Enabled = true });

    /// <summary>
    /// Writes a PENDING inbox proposal directly into the vault WITHOUT a cache row —
    /// exactly what the Phase-5 <c>wiki.create_entry</c> handler produces. The review
    /// service must still see it (bounded vault scan self-heal).
    /// </summary>
    public async Task<string> SeedInboxFileAsync(
        string title,
        string? body = null,
        string source = "chat",
        IReadOnlyList<string>? tags = null,
        string? id = null,
        string? sourceContext = null,
        double? confidence = null)
    {
        var proposalId = id ?? Guid.NewGuid().ToString("N");
        var now = Now;
        var relativePath = WikiInboxFile.BuildPath(proposalId, title, now, Root);
        var content = WikiInboxFile.Serialize(
            id, title, tags ?? [], source, body ?? "proposal body", now,
            updated: now, sourceContext: sourceContext, confidence: confidence);
        await Vault.WriteRecordAsync(relativePath, content, $"wiki: inbox proposal {proposalId}");
        return proposalId;
    }

    /// <summary>Creates an ACCEPTED entry through the service (manual source).</summary>
    public async Task<WikiEntry> SeedEntryAsync(
        string title,
        string? body = null,
        IReadOnlyList<string>? tags = null,
        bool context = false)
    {
        var entry = await Service.CreateAsync(new WikiCreateInput(title, body, tags, WikiSource.Manual));
        if (context)
        {
            var updated = await Service.SetContextAsync(entry.Id, true);
            Assert.NotNull(updated);
            entry = updated!;
        }
        return entry;
    }

    /// <summary>Subscribes a hub channel and collects wiki-updated events for
    /// <paramref name="after"/> milliseconds (event-driven delivery proof).</summary>
    public Task<List<ServerEvent>> CollectWikiEventsAsync(Func<Task> action, int collectMs = 250) =>
        CollectEventsAsync(action, "wiki-updated", collectMs);

    /// <summary>Subscribes a hub channel and collects ONE event type for
    /// <paramref name="after"/> milliseconds (event-driven delivery proof — the
    /// request-pipeline tests collect <c>request-updated</c> the same way).</summary>
    public async Task<List<ServerEvent>> CollectEventsAsync(
        Func<Task> action, string eventType, int collectMs = 250)
    {
        var channel = Hub.Subscribe();
        var events = new List<ServerEvent>();
        try
        {
            await action();
            using var cts = new CancellationTokenSource(collectMs);
            while (!cts.Token.IsCancellationRequested)
            {
                if (channel.Reader.TryRead(out var json))
                {
                    var evt = System.Text.Json.JsonSerializer.Deserialize<ServerEvent>(json,
                        new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
                    if (evt is not null && evt.Type == eventType)
                        events.Add(evt);
                }
                else
                {
                    await Task.Delay(10);
                }
            }
        }
        finally
        {
            Hub.Unsubscribe(channel);
        }
        return events;
    }

    public void Dispose()
    {
        EvaCache.GcTryDelete(Path.Combine(Root, "cache.db"));
        TestDirectory.Delete(Root);
        Hub.Shutdown();
    }
}
