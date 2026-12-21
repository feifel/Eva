using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Chat;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Vision;

namespace Eva.Tests;

/// <summary>
/// Chat pipeline unit tests (ChatService) against the real ConversationStore/vault on
/// temporary directories and a fake ILlmProvider — no models, no host (§13). Covers the
/// event sequence, persist-once-completion semantics, cancellation, provider faults and
/// template rendering.
/// </summary>
public sealed class ChatServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eva-chat-test-{Guid.NewGuid():N}");
    private readonly string? _dbPath;
    private readonly VaultStore _vault;
    private readonly EvaCache _cache;
    private readonly ConversationStore _store;
    private readonly TemplateStore _templates;
    private readonly EvaEventHub _hub;

    public ChatServiceTests()
    {
        Directory.CreateDirectory(_root);
        _vault = new VaultStore(_root, hashes: new InMemoryRecordHashStore());
        _vault.EnsureRepositoryAsync().GetAwaiter().GetResult();

        _dbPath = Path.Combine(Path.GetTempPath(), $"eva-chat-cache-{Guid.NewGuid():N}.db");
        _cache = new EvaCache(_dbPath);
        _cache.InitializeAsync().GetAwaiter().GetResult();

        _store = new ConversationStore(new ConversationRepository(_cache), _vault);
        _templates = new TemplateStore(new TemplateRepository(_cache), _vault);
        _hub = new EvaEventHub();
    }

    public void Dispose()
    {
        EvaCache.GcTryDelete(_dbPath!);
        try { Directory.Delete(_root, true); } catch (IOException) { }
        _cache.Dispose();
    }

    private ChatService CreateService(ILlmProvider provider, IVisionProvider? vision = null) =>
        new(provider, _store, _templates, _hub, vision ?? new MockVisionProvider(available: false));

    // -- happy path --------------------------------------------------------------------

    [Fact]
    public async Task StreamTurn_EmitsConversationThenTokensThenDone()
    {
        var provider = new FakeProvider();
        provider.StreamImpl = (_, _) => Chunks("Hello", " mock", " world");

        var events = await CollectAsync(CreateService(provider), new ChatTurn("hi there"));

        Assert.Equal("conversation", events[0].Kind);
        Assert.NotNull(events[0].ConversationId);
        Assert.Equal(["Hello", " mock", " world"],
            events.Where(e => e.Kind == "token").Select(e => e.Text));
        var done = events.Single(e => e.Kind == "done");
        Assert.NotEmpty(done.MessageId!);
        Assert.DoesNotContain(events, e => e.Kind == "error");
    }

    [Fact]
    public async Task StreamTurn_PersistsUserAndAssistantToVaultAndFts()
    {
        var provider = new FakeProvider();
        var events = await CollectAsync(CreateService(provider), new ChatTurn("pineapple question"));
        var conversationId = events[0].ConversationId!;

        // Vault file holds both messages in order.
        var vaultJson = await _vault.ReadRecordAsync(ConversationStore.VaultPath(conversationId));
        using var doc = JsonDocument.Parse(vaultJson!);
        var messages = doc.RootElement.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(2, messages.Count);
        Assert.Equal("user", messages[0].GetProperty("role").GetString());
        Assert.Equal("pineapple question", messages[0].GetProperty("content").GetString());
        Assert.Equal("assistant", messages[1].GetProperty("role").GetString());

        // Cache mirrors it and FTS finds it.
        var hits = await _store.SearchMessagesAsync("pineapple", 10);
        Assert.NotEmpty(hits);
        Assert.All(hits, h => Assert.Equal(conversationId, h.ConversationId));

        // The turn was committed to Git (bounded batch closed by the assistant message).
        Assert.Empty(await _vault.Git.StatusPorcelainAsync());
    }

    [Fact]
    public async Task StreamTurn_PublishesConversationUpdatedOnHub()
    {
        var channel = _hub.Subscribe();
        var provider = new FakeProvider();
        await CollectAsync(CreateService(provider), new ChatTurn("ping"));

        Assert.True(channel.Reader.TryRead(out var json));
        using var evt = JsonDocument.Parse(json!);
        Assert.Equal("conversation-updated", evt.RootElement.GetProperty("type").GetString());
        Assert.NotNull(evt.RootElement.GetProperty("payload").GetProperty("conversationId").GetString());
    }

    [Fact]
    public async Task StreamTurn_ContinuesConversationWithHistory()
    {
        var provider = new FakeProvider();
        provider.StreamImpl = (_, _) => Chunks("answer one");

        var first = await CollectAsync(CreateService(provider), new ChatTurn("first turn"));
        var conversationId = first[0].ConversationId!;

        await CollectAsync(CreateService(provider), new ChatTurn("second turn", ConversationId: conversationId));

        // Second request carries the first turn as history (user + assistant) + the new user message.
        var secondRequest = provider.Requests[^1];
        Assert.Equal(3, secondRequest.Messages.Count);
        Assert.Equal("first turn", secondRequest.Messages[0].Content);
        Assert.Equal("user", secondRequest.Messages[0].Role);
        Assert.Contains("answer one", secondRequest.Messages[1].Content);
        Assert.Equal("assistant", secondRequest.Messages[1].Role);
        Assert.Equal("second turn", secondRequest.Messages[2].Content);
        Assert.Equal("user", secondRequest.Messages[2].Role);

        // Same conversation file grew to 4 messages.
        var record = await _store.GetRecordAsync(conversationId);
        Assert.Equal(4, record!.Messages.Count);
    }

    // -- cancellation ------------------------------------------------------------------

    [Fact]
    public async Task StreamTurn_CancellationMidStream_PropagatesAndPersistsNoAssistant()
    {
        var provider = new FakeProvider();
        provider.StreamImpl = (_, ct) => OneTokenThenBlock(ct);

        using var cts = new CancellationTokenSource();
        var service = CreateService(provider);
        var enumerator = service.StreamTurnAsync(new ChatTurn("doomed turn")).GetAsyncEnumerator(cts.Token);

        // Consume up to the first token, then cancel.
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal("conversation", enumerator.Current.Kind);
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal("token", enumerator.Current.Kind);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => enumerator.MoveNextAsync().AsTask());

        // Nothing beyond the user message was persisted; no done event ever appeared.
        var conversationId = (await _store.ListAsync()).Single().Id;
        var record = await _store.GetRecordAsync(conversationId);
        Assert.Single(record!.Messages);
        Assert.Equal("user", record.Messages[0].Role);
        Assert.Empty(await _store.SearchMessagesAsync("partial", 10));
    }

    [Fact]
    public async Task StreamTurn_ConsumerDisposesIteratorMidStream_ProviderEnumeratorDisposed()
    {
        // M1 regression: when the consumer (SSE writer / client disconnect) disposes the
        // ChatService iterator mid-stream, the finally must dispose the provider
        // enumerator too — otherwise its HTTP response/connection dangles until GC.
        var tracking = new TrackingChunkStream();
        var provider = new FakeProvider();
        provider.StreamImpl = (_, _) => tracking;

        var service = CreateService(provider);
        var enumerator = service.StreamTurnAsync(new ChatTurn("dispose me")).GetAsyncEnumerator();

        Assert.True(await enumerator.MoveNextAsync()); // conversation frame
        Assert.True(await enumerator.MoveNextAsync()); // first token frame
        Assert.False(tracking.Disposed);

        await enumerator.DisposeAsync(); // consumer gives up mid-stream

        Assert.True(tracking.Disposed);
    }

    // -- provider faults -----------------------------------------------------------------

    [Fact]
    public async Task StreamTurn_ProviderFault_YieldsErrorFrameAndPersistsNothingOfTheAnswer()
    {
        var provider = new FakeProvider();
        provider.StreamImpl = (_, _) => FaultingChunks();

        var events = await CollectAsync(CreateService(provider), new ChatTurn("boom turn"));

        var error = events.Single(e => e.Kind == "error");
        Assert.Contains("upstream exploded", error.Error);
        Assert.DoesNotContain(events, e => e.Kind == "done");

        // User message is durable (real user action) but no assistant answer was written.
        var conversationId = (await _store.ListAsync()).Single().Id;
        var record = await _store.GetRecordAsync(conversationId);
        Assert.Single(record!.Messages);
        Assert.Equal("user", record.Messages[0].Role);
    }

    private static async IAsyncEnumerable<LlmChunk> OneTokenThenBlock(
        [EnumeratorCancellation] CancellationToken ct)
    {
        yield return new LlmChunk("partial ", IsFinal: false);
        await Task.Delay(Timeout.InfiniteTimeSpan, ct); // only ends via cancellation
        yield return new LlmChunk("never", IsFinal: false);
    }

    private static async IAsyncEnumerable<LlmChunk> FaultingChunks()
    {
        yield return new LlmChunk("before", IsFinal: false);
        await Task.Yield();
        throw new InvalidOperationException("upstream exploded");
    }

    // -- template rendering + attachments -------------------------------------------------

    [Fact]
    public async Task StreamTurn_AppliesTemplateRenderingToTheLlmRequest()
    {
        await _templates.CreateAsync(new Template(
            "t-translate", "Translate", "Translate this: {text} (asked: {prompt})",
            null, "chat", 1, true), CancellationToken.None);

        var provider = new FakeProvider();
        await CollectAsync(CreateService(provider), new ChatTurn(
            "guten Morgen",
            TemplateId: "t-translate",
            Attachments: [new ChatAttachment("text", Text: "good morning")]));

        var request = provider.Requests.Single();
        var userMessage = request.Messages.Single(m => m.Role == "user");
        Assert.Equal("Translate this: good morning (asked: guten Morgen)", userMessage.Content);
    }

    [Fact]
    public async Task StreamTurn_ImageAttachmentRidesInRamOnly()
    {
        var provider = new FakeProvider();
        await CollectAsync(CreateService(provider), new ChatTurn(
            "what is this?",
            Attachments: [new ChatAttachment("image", ImageBytes: [9, 8, 7], MimeType: "image/png")]));

        // The image reached the provider…
        var request = provider.Requests.Single();
        var image = request.Attachments!.Single();
        Assert.Equal("image", image.Kind);
        Assert.Equal([9, 8, 7], image.ImageBytes);

        // …but only metadata was persisted (§6.1/§9: screenshots are never persisted).
        var conversationId = (await _store.ListAsync()).Single().Id;
        var record = await _store.GetRecordAsync(conversationId);
        var attachmentJson = record!.Messages[0].AttachmentJson!;
        Assert.DoesNotContain("OQg3", attachmentJson); // base64 of [9,8,7]
        using var doc = JsonDocument.Parse(attachmentJson);
        var entry = doc.RootElement[0];
        Assert.Equal("image", entry.GetProperty("kind").GetString());
        Assert.Equal(3, entry.GetProperty("sizeBytes").GetInt32());
    }

    [Fact]
    public async Task StreamTurn_TextAttachmentIsPersistedAsMessageAttachment()
    {
        var provider = new FakeProvider();
        await CollectAsync(CreateService(provider), new ChatTurn(
            "summarize",
            Attachments: [new ChatAttachment("text", Text: "the clipboard content")]));

        var conversationId = (await _store.ListAsync()).Single().Id;
        var record = await _store.GetRecordAsync(conversationId);
        Assert.Contains("the clipboard content", record!.Messages[0].AttachmentJson);

        // Without a template, the attached text rides along in the LLM prompt.
        var request = provider.Requests.Single();
        Assert.Contains("the clipboard content", request.Messages.Single(m => m.Role == "user").Content);
    }

    // -- validation ----------------------------------------------------------------------

    [Fact]
    public async Task StreamTurn_UnknownConversation_Throws()
    {
        var service = CreateService(new FakeProvider());
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            CollectAsync(service, new ChatTurn("hi", ConversationId: "nope")));
    }

    [Fact]
    public async Task StreamTurn_UnknownTemplate_Throws()
    {
        var service = CreateService(new FakeProvider());
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            CollectAsync(service, new ChatTurn("hi", TemplateId: "nope")));
    }

    // -- helpers ---------------------------------------------------------------------------

    private static async Task<List<ChatStreamEvent>> CollectAsync(ChatService service, ChatTurn turn)
    {
        var events = new List<ChatStreamEvent>();
        await foreach (var evt in service.StreamTurnAsync(turn))
            events.Add(evt);
        return events;
    }

    private static async IAsyncEnumerable<LlmChunk> Chunks(params string[] pieces)
    {
        for (var i = 0; i < pieces.Length; i++)
        {
            await Task.Yield();
            yield return new LlmChunk(pieces[i], IsFinal: i == pieces.Length - 1,
                FinishReason: i == pieces.Length - 1 ? "stop" : null);
        }
    }

    private sealed class FakeProvider : ILlmProvider
    {
        public List<LlmRequest> Requests { get; } = [];
        public Func<LlmRequest, CancellationToken, IAsyncEnumerable<LlmChunk>>? StreamImpl { get; set; }

        public LlmProviderInfo Info { get; } =
            new("fake", "Fake LLM", ["fake-1"], SupportsStreaming: true, SupportsVision: false, IsLocal: true);

        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default) =>
            Task.FromResult(new LlmResponse("fake answer", Info.Id, "fake-1", "stop", DateTimeOffset.UtcNow));

        // Non-iterator on purpose: ChatService takes the returned enumerable's
        // GetAsyncEnumerator DIRECTLY, so tests can observe disposal of the very
        // enumerable StreamImpl handed over (M1 regression: consumer aborts mid-stream).
        public IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return StreamImpl is not null
                ? StreamImpl(request, ct)
                : Chunks("fake", " answer");
        }
    }

    /// <summary>An enumerable whose enumerator records <see cref="DisposeAsync"/> — lets a
    /// test prove the consumer-side iterator disposal reaches the provider enumerator.</summary>
    private sealed class TrackingChunkStream : IAsyncEnumerable<LlmChunk>
    {
        public bool Disposed { get; private set; }

        public IAsyncEnumerator<LlmChunk> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
            new Impl(this);

        private sealed class Impl(TrackingChunkStream owner) : IAsyncEnumerator<LlmChunk>
        {
            private int _index;

            public LlmChunk Current => new($"tok{_index}", IsFinal: false);

            public ValueTask DisposeAsync()
            {
                owner.Disposed = true;
                return ValueTask.CompletedTask;
            }

            public ValueTask<bool> MoveNextAsync() => ValueTask.FromResult(++_index <= 2);
        }
    }
}
