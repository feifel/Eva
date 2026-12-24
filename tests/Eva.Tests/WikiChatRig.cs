using Eva.Backend.Abstractions;
using Eva.Backend.Services.Chat;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Templates;
using Eva.Backend.Services.Vision;
using Eva.Backend.Services.Wiki;

namespace Eva.Tests;

/// <summary>
/// Records every LLM request and answers with configurable text — the seam the
/// wiki-draft/context tests inspect (what the provider actually received).
/// </summary>
internal sealed class RecordingLlmProvider : ILlmProvider
{
    public List<LlmRequest> Requests { get; } = [];
    public string CompleteResponse { get; set; } = "{}";
    public Exception? CompleteFault { get; set; }

    /// <summary>When set, CompleteAsync awaits this delay first (bounded-timeout tests
    /// pass a short WikiDraftService timeout and expect the fallback).</summary>
    public TimeSpan CompleteDelay { get; set; } = TimeSpan.Zero;

    public LlmProviderInfo Info { get; } =
        new("recording", "Recording LLM", ["rec-1"], SupportsStreaming: true, SupportsVision: false, IsLocal: true);

    public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
    {
        Requests.Add(request);
        if (CompleteDelay > TimeSpan.Zero)
            return Task.Run(async () =>
            {
                await Task.Delay(CompleteDelay, ct);
                return new LlmResponse(CompleteResponse, Info.Id, Info.Models[0], "stop", DateTimeOffset.UtcNow);
            }, ct);
        if (CompleteFault is not null)
            throw CompleteFault;
        return Task.FromResult(new LlmResponse(CompleteResponse, Info.Id, Info.Models[0], "stop", DateTimeOffset.UtcNow));
    }

    public async IAsyncEnumerable<LlmChunk> StreamAsync(
        LlmRequest request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        Requests.Add(request);
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        yield return new LlmChunk("mock answer", IsFinal: true, FinishReason: "stop");
    }
}

/// <summary>
/// Chat + wiki integration rig: real ConversationStore/TemplateStore/WikiService over
/// a temp vault + cache, with a ChatService that has the wiki seams wired (production
/// DI shape). Tests drive real turns through <see cref="ChatService.StreamTurnAsync"/>.
/// </summary>
internal sealed class WikiChatRig : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), $"eva-wiki-chat-{Guid.NewGuid():N}");
    public EvaCache Cache { get; }
    public VaultStore Vault { get; }
    public WikiRepository WikiRepository { get; }
    public WikiVaultService WikiVaultService { get; }
    public WikiService WikiService { get; }
    public EvaEventHub Hub { get; } = new();
    public ConversationStore Conversations { get; }
    public TemplateStore Templates { get; }

    // Request pipeline (Phase 10D-2a) — the template-3 draft flow lands as a
    // born-proposed WikiDraft request; the chat tests need the real pipeline.
    public RequestVaultStore RequestStore { get; }
    public RequestRepository RequestRepository { get; }
    public RequestPipelineService Requests { get; }

    public WikiChatRig()
    {
        Directory.CreateDirectory(Root);
        Cache = new EvaCache(Path.Combine(Root, "cache.db"));
        Cache.InitializeAsync().GetAwaiter().GetResult();
        Vault = new VaultStore(Root, hashes: new SqliteRecordHashStore(Cache));
        Vault.EnsureRepositoryAsync().GetAwaiter().GetResult();

        WikiRepository = new WikiRepository(Cache);
        WikiVaultService = new WikiVaultService(Vault, WikiRepository);
        WikiService = new WikiService(WikiVaultService, WikiRepository, Hub);

        RequestStore = new RequestVaultStore(Vault);
        RequestRepository = new RequestRepository(Cache);
        Requests = new RequestPipelineService(RequestStore, RequestRepository, Hub,
            new RequestOptions());

        Conversations = new ConversationStore(new ConversationRepository(Cache), Vault);
        Templates = new TemplateStore(new TemplateRepository(Cache), Vault);
    }

    public ChatService CreateChatService(ILlmProvider provider, WikiDraftService? wikiDraft = null) =>
        new(provider, Conversations, Templates, Hub, new MockVisionProvider(available: false),
            wiki: WikiService, wikiDraft: wikiDraft);

    /// <summary>A template with target "chat" whose body consumes {wiki_context} —
    /// the render-path probe (the real "wiki-entry" template has target "wiki" and
    /// takes the draft path instead).</summary>
    public async Task<string> CreateContextProbeTemplateAsync(string body = "Context: {wiki_context}\nPrompt: {prompt}")
    {
        var template = new Template("ctx-probe", "Context probe", body, null, "chat", 90, true);
        await Templates.CreateAsync(template);
        return template.Id;
    }

    public async Task<WikiEntry> SeedContextEntryAsync(string title, string body)
    {
        var entry = await WikiService.CreateAsync(new WikiCreateInput(title, body, [], WikiSource.Manual));
        var updated = await WikiService.SetContextAsync(entry.Id, true);
        return updated!;
    }

    public async Task<List<ChatStreamEvent>> RunTurnAsync(
        ILlmProvider provider, string? templateId, string text,
        IReadOnlyList<ChatAttachment>? attachments = null, WikiDraftService? wikiDraft = null)
    {
        var events = new List<ChatStreamEvent>();
        await foreach (var evt in CreateChatService(provider, wikiDraft)
                           .StreamTurnAsync(new ChatTurn(text, TemplateId: templateId, Attachments: attachments)))
            events.Add(evt);
        return events;
    }

    public Task<List<ChatStreamEvent>> RunTemplateTurnAsync(
        ILlmProvider provider, string templateId, string text, WikiDraftService? wikiDraft = null) =>
        RunTurnAsync(provider, templateId, text, wikiDraft: wikiDraft);

    public Task<List<ChatStreamEvent>> RunPlainTurnAsync(ILlmProvider provider, string text) =>
        RunTurnAsync(provider, null, text);

    public void Dispose()
    {
        EvaCache.GcTryDelete(Path.Combine(Root, "cache.db"));
        TestDirectory.Delete(Root);
        Hub.Shutdown();
    }
}
