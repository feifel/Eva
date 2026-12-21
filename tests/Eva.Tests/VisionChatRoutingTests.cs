using System.Runtime.CompilerServices;
using System.Text.Json;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Chat;
using Eva.Backend.Services.Llm;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Templates;
using Eva.Backend.Services.Vision;

namespace Eva.Tests;

/// <summary>
/// Chat routing matrix for the Phase-3 vision path (§5.3 templates 6/8, §6.3) —
/// hermetic (fake vision provider + fake LLM provider, real ConversationStore/vault on
/// temporary directories, no models, §13):
/// template 6 answers directly with the VLM Markdown + `source=screenshot` provenance;
/// template 8 feeds the extraction into the LLM proposal pass; vision disabled degrades
/// to the plain LLM path; plain image turns keep riding as RAM-only content parts.
/// </summary>
public sealed class VisionChatRoutingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"eva-vision-chat-{Guid.NewGuid():N}");
    private readonly string? _dbPath;
    private readonly VaultStore _vault;
    private readonly EvaCache _cache;
    private readonly ConversationStore _store;
    private readonly TemplateStore _templates;
    private readonly EvaEventHub _hub;

    public VisionChatRoutingTests()
    {
        Directory.CreateDirectory(_root);
        _vault = new VaultStore(_root, hashes: new InMemoryRecordHashStore());
        _vault.EnsureRepositoryAsync().GetAwaiter().GetResult();

        _dbPath = Path.Combine(Path.GetTempPath(), $"eva-vision-cache-{Guid.NewGuid():N}.db");
        _cache = new EvaCache(_dbPath);
        _cache.InitializeAsync().GetAwaiter().GetResult();

        _store = new ConversationStore(new ConversationRepository(_cache), _vault);
        _templates = new TemplateStore(new TemplateRepository(_cache), _vault);
        // Seed the §5.3 defaults so "extract-text"/"screenshot-todo" exist (as in the real host).
        _templates.SeedDefaultsAsync().GetAwaiter().GetResult();
        _hub = new EvaEventHub();
    }

    public void Dispose()
    {
        EvaCache.GcTryDelete(_dbPath!);
        try { Directory.Delete(_root, true); } catch (IOException) { }
        _cache.Dispose();
    }

    private ChatService CreateService(ILlmProvider provider, IVisionProvider vision) =>
        new(provider, _store, _templates, _hub, vision);

    /// <summary>1×1 transparent PNG — the routing tests never look at the pixels.</summary>
    private static readonly byte[] TinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private const string ExtractedMarkdown = "# Release notes\n\n- Fixed the widget flyout\n- Added vision routing";

    // -- template 6: Extract the text from the Screenshot ----------------------------------

    [Fact]
    public async Task Template6_WithImage_VisionAvailable_VlmAnswerIsTheChatAnswer()
    {
        var provider = new FakeProvider();
        var vision = new FakeVisionProvider();
        var events = await CollectAsync(CreateService(provider, vision), new ChatTurn(
            "please", TemplateId: TemplateIds.ExtractText,
            Attachments: [new ChatAttachment("image", ImageBytes: TinyPng, MimeType: "image/png")]));

        Assert.Equal(1, vision.ExtractCalls);
        Assert.Empty(provider.Requests); // no chat-LLM call — the VLM answers directly

        // The extraction is the answer: one token frame with the Markdown, then done.
        var token = Assert.Single(events, e => e.Kind == "token");
        Assert.Equal(ExtractedMarkdown, token.Text);
        var done = Assert.Single(events, e => e.Kind == "done");
        Assert.Equal("screenshot", done.Source); // provenance marker (§5.3 template 6)
        Assert.DoesNotContain(events, e => e.Kind == "error");

        // Persisted once complete — and image bytes stay RAM-only (metadata in the vault).
        var conversationId = done.ConversationId!;
        var record = await _store.GetRecordAsync(conversationId);
        Assert.Equal(2, record!.Messages.Count);
        Assert.Equal(ExtractedMarkdown, record.Messages[1].Content);
        var attachmentJson = record.Messages[0].AttachmentJson!;
        Assert.DoesNotContain(Convert.ToBase64String(TinyPng), attachmentJson);
        using var attachmentDoc = JsonDocument.Parse(attachmentJson);
        Assert.Equal("image", attachmentDoc.RootElement[0].GetProperty("kind").GetString());
        Assert.Equal(TinyPng.Length, attachmentDoc.RootElement[0].GetProperty("sizeBytes").GetInt32());
    }

    [Fact]
    public async Task Template6_WithImage_VisionDisabled_FallsBackToLlmPath()
    {
        var provider = new FakeProvider();
        provider.StreamImpl = (_, _) => Chunks("fallback answer");
        var vision = new FakeVisionProvider { IsAvailable = false };

        var events = await CollectAsync(CreateService(provider, vision), new ChatTurn(
            "please", TemplateId: TemplateIds.ExtractText,
            Attachments: [new ChatAttachment("image", ImageBytes: TinyPng, MimeType: "image/png")]));

        Assert.Equal(0, vision.ExtractCalls); // nothing spawned, no vision call (§13)
        var request = provider.Requests.Single(); // graceful degradation to the plain LLM path
        Assert.Single(request.Attachments ?? []); // the image still rides RAM-only to the LLM
        var done = Assert.Single(events, e => e.Kind == "done");
        Assert.Null(done.Source);
        Assert.Contains(events, e => e.Kind == "token" && e.Text == "fallback answer");
    }

    [Fact]
    public async Task Template6_WithImage_VisionFaults_ErrorFrameNothingPersistedAsAssistant()
    {
        var provider = new FakeProvider();
        var vision = new FakeVisionProvider { ExtractError = new VisionException("vision endpoint returned 500") };

        var events = await CollectAsync(CreateService(provider, vision), new ChatTurn(
            "please", TemplateId: TemplateIds.ExtractText,
            Attachments: [new ChatAttachment("image", ImageBytes: TinyPng, MimeType: "image/png")]));

        var error = Assert.Single(events, e => e.Kind == "error");
        Assert.Contains("500", error.Error);
        Assert.Empty(provider.Requests);
        Assert.DoesNotContain(events, e => e.Kind == "done");

        // The user message stays durable (real user action); no assistant answer.
        var conversationId = events[0].ConversationId!;
        var record = await _store.GetRecordAsync(conversationId);
        Assert.Single(record!.Messages);
        Assert.Equal("user", record.Messages[0].Role);
    }

    [Fact]
    public async Task Template6_WithoutImage_NormalPathEvenWhenVisionAvailable()
    {
        var provider = new FakeProvider();
        provider.StreamImpl = (_, _) => Chunks("no image here");
        var vision = new FakeVisionProvider();

        var events = await CollectAsync(CreateService(provider, vision), new ChatTurn(
            "extract please", TemplateId: TemplateIds.ExtractText));

        Assert.Equal(0, vision.ExtractCalls);
        Assert.Single(provider.Requests); // rendered template → LLM
        Assert.Null(Assert.Single(events, e => e.Kind == "done").Source);
    }

    // -- template 8: Add this screenshot to my Todo List ------------------------------------

    [Fact]
    public async Task Template8_WithImage_VisionAvailable_ExtractionFeedsLlmProposal()
    {
        var provider = new FakeProvider();
        provider.StreamImpl = (_, _) => Chunks("**Todo:** Fix the widget", " **Next action:** ship it");
        var vision = new FakeVisionProvider();

        var events = await CollectAsync(CreateService(provider, vision), new ChatTurn(
            "add this", TemplateId: TemplateIds.ScreenshotTodo,
            Attachments: [new ChatAttachment("image", ImageBytes: TinyPng, MimeType: "image/png")]));

        Assert.Equal(1, vision.ExtractCalls);

        // The LLM proposal pass received the extraction (and the user's note), NOT the raw image.
        var request = provider.Requests.Single();
        var userMessage = request.Messages.Single(m => m.Role == "user");
        Assert.Contains(ExtractedMarkdown, userMessage.Content);
        Assert.Contains("add this", userMessage.Content);
        Assert.Contains("**Todo:**", userMessage.Content); // proposal instructions present
        Assert.Empty(request.Attachments ?? []); // image already consumed by the VLM

        var done = Assert.Single(events, e => e.Kind == "done");
        Assert.Equal("screenshot", done.Source);
        Assert.Contains(events, e => e.Kind == "token" && e.Text!.Contains("**Todo:** Fix the widget"));

        // Phase-3 scope: chat-only — no todo was persisted anywhere (§14: TODO tab is Phase 5).
        var conversationId = done.ConversationId!;
        var record = await _store.GetRecordAsync(conversationId);
        Assert.Equal(2, record!.Messages.Count);
        Assert.Contains("**Next action:** ship it", record.Messages[1].Content);
    }

    [Fact]
    public async Task Template8_WithoutImage_NormalPathEvenWhenVisionAvailable()
    {
        var provider = new FakeProvider();
        var vision = new FakeVisionProvider();

        await CollectAsync(CreateService(provider, vision), new ChatTurn(
            "add todo", TemplateId: TemplateIds.ScreenshotTodo));

        Assert.Equal(0, vision.ExtractCalls);
        Assert.Single(provider.Requests);
    }

    // -- plain image turns (no vision template) ----------------------------------------------

    [Fact]
    public async Task PlainImageTurn_ImageRidesToLlmAsContentPart_VisionUntouched()
    {
        var provider = new FakeProvider();
        var vision = new FakeVisionProvider(); // available, but not a vision template turn

        await CollectAsync(CreateService(provider, vision), new ChatTurn(
            "what is this?",
            Attachments: [new ChatAttachment("image", ImageBytes: TinyPng, MimeType: "image/png")]));

        Assert.Equal(0, vision.ExtractCalls);
        Assert.Equal(0, vision.ClassifyCalls);
        var request = provider.Requests.Single();
        var image = Assert.Single(request.Attachments ?? []);
        Assert.Equal(TinyPng, image.ImageBytes); // RAM-only transport to the LLM provider
    }

    [Fact]
    public async Task MockLlmProvider_WithImage_NoCrash_DeterministicEcho()
    {
        // §13: the default provider stack (MockLlmProvider + vision disabled) must run
        // with image attachments without any model.
        var service = CreateService(new MockLlmProvider(), new MockVisionProvider(available: false));

        var events = await CollectAsync(service, new ChatTurn(
            "hello",
            Attachments: [new ChatAttachment("image", ImageBytes: TinyPng, MimeType: "image/png")]));

        Assert.DoesNotContain(events, e => e.Kind == "error");
        Assert.Contains(events, e => e.Kind == "token" && e.Text!.StartsWith("mock:"));
        Assert.Null(Assert.Single(events, e => e.Kind == "done").Source);
    }

    // -- helpers -------------------------------------------------------------------------------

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

        public IAsyncEnumerable<LlmChunk> StreamAsync(LlmRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return StreamImpl is not null
                ? StreamImpl(request, ct)
                : Chunks("fake", " answer");
        }
    }

    private sealed class FakeVisionProvider : IVisionProvider
    {
        public bool IsAvailable { get; set; } = true;

        public string ExtractResult { get; set; } = ExtractedMarkdown;
        public Exception? ExtractError { get; set; }

        public int ClassifyCalls { get; private set; }
        public int ExtractCalls { get; private set; }
        public List<ImageInput> ExtractedImages { get; } = [];

        public Task<VisionClassification> ClassifyAsync(ImageInput image, CancellationToken ct = default)
        {
            ClassifyCalls++;
            return Task.FromResult(new VisionClassification(null, null, "other", 0.5, "fake classification"));
        }

        public Task<string> ExtractTextAsync(ImageInput image, CancellationToken ct = default)
        {
            ExtractCalls++;
            ExtractedImages.Add(image);
            return ExtractError is not null
                ? Task.FromException<string>(ExtractError)
                : Task.FromResult(ExtractResult);
        }
    }
}
