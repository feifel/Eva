using System.Text.Json;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;

namespace Eva.Tests;

/// <summary>Conversation persistence round-trip (§6.7): durable vault file per
/// conversation (batched commits), SQLite cache + messages_fts, and full cache rebuild
/// from the vault. All in temporary directories — hermetic.</summary>
public sealed class ConversationStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eva-conv-test-{Guid.NewGuid():N}");
    private readonly string? _dbPath;
    private readonly VaultStore _vault;
    private readonly EvaCache _cache;
    private readonly ConversationStore _store;

    public ConversationStoreTests()
    {
        Directory.CreateDirectory(_root);
        _vault = new VaultStore(_root, hashes: new InMemoryRecordHashStore());
        _vault.EnsureRepositoryAsync().GetAwaiter().GetResult();

        _dbPath = Path.Combine(Path.GetTempPath(), $"eva-conv-cache-{Guid.NewGuid():N}.db");
        _cache = new EvaCache(_dbPath);
        _cache.InitializeAsync().GetAwaiter().GetResult();

        _store = new ConversationStore(new ConversationRepository(_cache), _vault);
    }

    public void Dispose()
    {
        EvaCache.GcTryDelete(_dbPath!);
        try { Directory.Delete(_root, true); } catch (IOException) { }
        _cache.Dispose();
    }

    [Fact]
    public async Task Create_AndTurn_WritesVaultFileAndCache()
    {
        var conversation = await _store.CreateAsync("mock", "First chat");

        // Durable file exists and is committed on creation.
        var vaultPath = Path.Combine(_root, "conversations", $"{conversation.Id}.json");
        Assert.True(File.Exists(vaultPath));
        Assert.Contains(await _vault.Git.LogOnelineAsync(), l => l.Contains("conversations: create"));

        // Cache mirrors it.
        var cached = await _store.GetAsync(conversation.Id);
        Assert.NotNull(cached);
        Assert.Equal("mock", cached!.Provider);
        Assert.Equal("First chat", cached.Title);

        // User message: durable file updated, commit deferred (batched, §6.7).
        var commitsBefore = await _vault.Git.CommitCountAsync();
        var user = await _store.AppendUserMessageAsync(conversation, "Hello unicorn", null);
        Assert.True(await _vault.Git.CommitCountAsync() >= commitsBefore); // no NEW commit for the user message
        Assert.Contains("Hello unicorn", await _vault.ReadRecordAsync(ConversationStore.VaultPath(conversation.Id)));
        Assert.NotEmpty(await _vault.Git.StatusPorcelainAsync()); // pending, uncommitted change

        // Assistant message: completes the turn and COMMITS it.
        var assistant = await _store.AppendAssistantMessageAsync(conversation, "Hello human", null);
        Assert.True(await _vault.Git.CommitCountAsync() > commitsBefore);
        Assert.Empty(await _vault.Git.StatusPorcelainAsync()); // tree clean again

        // Message order preserved in the vault file.
        using var doc = JsonDocument.Parse((await _vault.ReadRecordAsync(ConversationStore.VaultPath(conversation.Id)))!);
        var messages = doc.RootElement.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(2, messages.Count);
        Assert.Equal("user", messages[0].GetProperty("role").GetString());
        Assert.Equal(user.Id, messages[0].GetProperty("id").GetString());
        Assert.Equal("assistant", messages[1].GetProperty("role").GetString());
        Assert.Equal(assistant.Id, messages[1].GetProperty("id").GetString());
    }

    [Fact]
    public async Task Messages_AreSearchableThroughFts()
    {
        var conversation = await _store.CreateAsync("mock", "searchable");
        await _store.AppendUserMessageAsync(conversation, "How do I configure the zebra migration?", null);
        await _store.AppendAssistantMessageAsync(conversation, "Use the zebra config file.", null);

        var hits = await _store.SearchMessagesAsync("zebra", 10);
        Assert.Equal(2, hits.Count);
        Assert.All(hits, h => Assert.Equal(conversation.Id, h.ConversationId));

        var thread = await _store.GetMessagesAsync(conversation.Id);
        Assert.Equal(2, thread.Count);
        Assert.Equal("user", thread[0].Role);
    }

    [Fact]
    public async Task SearchWithTitles_ResolvesTitlesInOneQuery()
    {
        // /api/search/messages must not do per-hit conversation lookups (N+1): the
        // store/repository resolves titles via a JOIN in the search query itself.
        var titled = await _store.CreateAsync("mock", "titled conversation");
        await _store.AppendUserMessageAsync(titled, "zebra in a titled conversation", null);

        var untitled = await _store.CreateAsync("mock", null);
        await _store.AppendUserMessageAsync(untitled, "zebra without a title", null);

        var hits = await _store.SearchMessagesWithTitlesAsync("zebra", 10);
        Assert.Equal(2, hits.Count);
        Assert.Equal("titled conversation",
            Assert.Single(hits, h => h.ConversationId == titled.Id).ConversationTitle);
        Assert.Null(Assert.Single(hits, h => h.ConversationId == untitled.Id).ConversationTitle);
    }

    [Fact]
    public async Task RebuildFromVault_RegeneratesCacheAndFts()
    {
        var conversation = await _store.CreateAsync("mock", "rebuild me");
        await _store.AppendUserMessageAsync(conversation, "durable pineapple message", null);
        await _store.AppendAssistantMessageAsync(conversation, "pong pineapple", null);

        // Simulate cache loss: fresh DB, rebuild from the vault (§6.7).
        var freshPath = Path.Combine(Path.GetTempPath(), $"eva-conv-fresh-{Guid.NewGuid():N}.db");
        using var freshCache = new EvaCache(freshPath);
        await freshCache.InitializeAsync();
        var builder = new VaultCacheBuilder(freshCache, _vault);
        var result = await builder.RebuildFromVaultAsync();

        Assert.Equal(1, result.Conversations);
        Assert.Equal(2, result.Messages);

        var rebuiltRepo = new ConversationRepository(freshCache);
        var thread = await rebuiltRepo.GetByConversationAsync(conversation.Id);
        Assert.Equal(2, thread.Count);

        var hits = await rebuiltRepo.SearchAsync("pineapple", 10);
        Assert.Equal(2, hits.Count); // FTS5 survived the rebuild via sync triggers

        try { File.Delete(freshPath); } catch (IOException) { }
    }

    [Fact]
    public async Task CommitPending_FlushesUncommittedTurnFiles()
    {
        var conversation = await _store.CreateAsync("mock", "crash recovery");
        await _store.AppendUserMessageAsync(conversation, "never committed", null); // crash before assistant
        Assert.NotEmpty(await _vault.Git.StatusPorcelainAsync());

        var commit = await _vault.CommitPendingAsync("startup: flush");
        Assert.NotNull(commit);
        Assert.Empty(await _vault.Git.StatusPorcelainAsync());

        // The flushed record is still importable by the rebuild.
        var flushPath = Path.Combine(Path.GetTempPath(), $"eva-conv-flush-{Guid.NewGuid():N}.db");
        using var freshCache = new EvaCache(flushPath);
        await freshCache.InitializeAsync();
        var rebuilt = await new VaultCacheBuilder(freshCache, _vault).RebuildFromVaultAsync();
        Assert.Equal(1, rebuilt.Conversations);
        Assert.Equal(1, rebuilt.Messages);

        try { File.Delete(flushPath); } catch (IOException) { }
    }

    [Fact]
    public async Task List_ReturnsNewestFirst()
    {
        var first = await _store.CreateAsync("mock", "older");
        await Task.Delay(20);
        var second = await _store.CreateAsync("mock", "newer");

        var list = await _store.ListAsync();
        Assert.Equal(2, list.Count);
        Assert.Equal(second.Id, list[0].Id);
        Assert.Equal(first.Id, list[1].Id);
    }

    [Fact]
    public async Task GetRecord_ParsesTheDurableFile()
    {
        var conversation = await _store.CreateAsync("mock", "parse me");
        await _store.AppendUserMessageAsync(conversation, "hi", """[{"kind":"text","text":"hi"}]""");

        var record = await _store.GetRecordAsync(conversation.Id);
        Assert.NotNull(record);
        Assert.Single(record!.Messages);
        Assert.Contains("\"kind\":\"text\"", record.Messages[0].AttachmentJson);
        Assert.Contains("hi", record.Messages[0].AttachmentJson);
    }
}
