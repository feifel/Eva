using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Eva.Backend.Abstractions;
using Eva.Backend.Api;
using Eva.Backend.Services.Llm;
using ChatWebSearchAccess = Eva.Web.Services.ChatWebSearchAccess;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Tests;

/// <summary>
/// End-to-end chat API through the real host (shared <see cref="EvaApiFactory"/>,
/// MockProvider default — no models, §13): SSE streaming lifecycle, conversation
/// listing/history, FTS search and attachment handling (Wave 2b: the template render
/// endpoint is REMOVED with the template system).
/// </summary>
[Collection("eva-api")]
public sealed class ChatApiTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private readonly EvaApiFactory _factory;
    private readonly HttpClient _client;

    public ChatApiTests(EvaApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task ChatStream_EndToEnd_StreamsPersistsAndSearches()
    {
        var unique = $"zebraquark{Guid.NewGuid():N}"[..24];
        var frames = await PostChatStreamAsync(new ChatRequestDto($"Explain {unique} to me"));

        // Lifecycle: conversation frame first, tokens, done last — no error.
        Assert.Equal("chat-conversation", frames[0].Type);
        var conversationId = frames[0].Payload!.ConversationId;
        Assert.NotNull(conversationId);
        Assert.Contains(frames, f => f.Type == "chat-token" && !string.IsNullOrEmpty(f.Payload!.Text));
        Assert.DoesNotContain(frames, f => f.Type == "chat-error");
        var done = frames.Single(f => f.Type == "chat-done");
        Assert.NotEmpty(done.Payload!.MessageId!);
        Assert.Equal(conversationId, done.Payload.ConversationId);

        // Conversation appears in the sidebar list…
        var conversations = await _client.GetFromJsonAsync<List<ConversationDto>>("/api/conversations");
        Assert.NotNull(conversations);
        var listed = conversations!.Single(c => c.Id == conversationId);
        Assert.Equal("mock", listed.Provider); // MockProvider is the default (§13)

        // …with the full thread: user + assistant, in order.
        var detail = await _client.GetFromJsonAsync<ConversationDetailDto>($"/api/conversations/{conversationId}");
        Assert.NotNull(detail);
        Assert.Equal(2, detail!.Messages.Count);
        Assert.Equal("user", detail.Messages[0].Role);
        Assert.Contains(unique, detail.Messages[0].Content);
        Assert.Equal("assistant", detail.Messages[1].Role);
        Assert.NotEmpty(detail.Messages[1].Content);

        // …and the turn is full-text searchable (messages_fts), with the conversation
        // title resolved by the search JOIN (no N+1 per hit).
        var hits = await _client.GetFromJsonAsync<List<MessageSearchDto>>($"/api/search/messages?q={unique}");
        Assert.NotNull(hits);
        var hit = Assert.Single(hits!, h => h.ConversationId == conversationId && h.Role == "user");
        Assert.False(string.IsNullOrEmpty(hit.ConversationTitle));
    }

    [Fact]
    public async Task WebSearch_DefaultCapabilityIsFalse_AndOptInDoesNotFallBackToMock()
    {
        using var status = await _client.GetFromJsonAsync<JsonDocument>("/api/llm/status");
        Assert.False(status!.RootElement.GetProperty("supportsWebSearch").GetBoolean());
        using var response = await PostAuthorizedSearchAsync(_factory.Services, _client, new ChatRequestDto("test", WebSearch: true));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("selected chat provider", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task WebSearch_MapsOptInPerTurn_AndRejectsNonTextIntentsEvenWhenSupported()
    {
        var recorder = new SearchCapableProvider();
        await using var host = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(
            services => services.AddSingleton<ILlmProvider>(recorder)));
        using var client = host.CreateClient();
        using var status = await client.GetFromJsonAsync<JsonDocument>("/api/llm/status");
        Assert.True(status!.RootElement.GetProperty("supportsWebSearch").GetBoolean());

        using var denied = await client.PostAsJsonAsync("/api/chat/stream", new ChatRequestDto("public facts", WebSearch: true));
        using var draft = await PostAuthorizedSearchAsync(host.Services, client, new ChatRequestDto("public facts", DraftWiki: true, WebSearch: true));
        using var image = await PostAuthorizedSearchAsync(host.Services, client, new ChatRequestDto("inspect", WebSearch: true,
            Attachments: [new ChatAttachmentDto("image", ImageBase64: "AA==", MimeType: "image/png")]));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, draft.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, image.StatusCode);
        Assert.Empty(recorder.Turns);

        using var search = await PostAuthorizedSearchAsync(host.Services, client, new ChatRequestDto("public facts", WebSearch: true));
        using var plain = await client.PostAsJsonAsync("/api/chat/stream", new { text = "hello" });
        foreach (var response in new[] { search, plain })
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("chat-done", await response.Content.ReadAsStringAsync());
        }
        Assert.Equal([true, false], recorder.Turns.Select(t => t.WebSearch));
    }

    [WindowsFact]
    public async Task WebSearch_UnqualifiedCliIsHiddenAndRejectedBeforeChatStarts()
    {
        var options = new GitHubCopilotOptions(ClientId: "test-client", WebSearchEnabled: true,
            CliPath: Path.Combine(Environment.SystemDirectory, "where.exe"));
        var secrets = new MemorySecretStore();
        secrets.Write(SecretNames.GitHubCopilotTokens, """{"AccessToken":"synthetic-token"}""");
        using var auth = new GitHubAuthService(options, secrets);
        var root = Directory.CreateTempSubdirectory("eva-search-unqualified-").FullName;
        try
        {
            await using var runtime = new SdkCopilotRuntime(options, root, NullLogger.Instance, CopilotRuntimeProfile.GitHubSearch);
            var provider = new GitHubCopilotProvider(options, auth, runtime, runtime);
            await using var host = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(
                services => services.AddSingleton<ILlmProvider>(provider)));
            using var client = host.CreateClient();
            using var status = await client.GetFromJsonAsync<JsonDocument>("/api/llm/status");
            Assert.False(status!.RootElement.GetProperty("supportsWebSearch").GetBoolean());

            using var response = await PostAuthorizedSearchAsync(host.Services, client, new ChatRequestDto("test", WebSearch: true));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
            Assert.DoesNotContain("chat-conversation", await response.Content.ReadAsStringAsync());
        }
        finally
        {
            TestDirectory.Delete(root);
        }
    }

    [Fact]
    public async Task WebFetch_DefaultCapabilityIsFalse_AndUnsupportedDoesNotFallBackToMock()
    {
        const string url = "https://example.com/news";
        using var status = await _client.GetFromJsonAsync<JsonDocument>("/api/llm/status");
        Assert.False(status!.RootElement.GetProperty("supportsWebFetch").GetBoolean());
        using var response = await PostAuthorizedSearchAsync(_factory.Services, _client,
            new ChatRequestDto($"Read {url}", WebFetchUrl: url));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("selected chat provider", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task WebFetch_GatesExactCurrentMessageAndDoesNotLeakToNextTurn()
    {
        const string url = "https://example.com/news?q=eva";
        var text = $"Read {url}";
        var recorder = new SearchCapableProvider();
        await using var host = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(
            services => services.AddSingleton<ILlmProvider>(recorder)));
        using var client = host.CreateClient();
        using var status = await client.GetFromJsonAsync<JsonDocument>("/api/llm/status");
        Assert.True(status!.RootElement.GetProperty("supportsWebFetch").GetBoolean());
        var request = new ChatRequestDto(text, WebFetchUrl: url);
        using var denied = await client.PostAsJsonAsync("/api/chat/stream", request);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        foreach (var bad in new[]
        {
            request with { Text = "Read the last page again" },
            request with { Text = $"{text} or https://example.org/other" },
            request with { WebFetchUrl = "https://example.com/news" },
            request with { WebSearch = true },
            request with { DraftWiki = true },
            request with { AttachmentIds = ["synthetic-attachment"] },
            request with { Text = "Read http://127.0.0.1/", WebFetchUrl = "http://127.0.0.1/" },
        })
        {
            using var response = await PostAuthorizedSearchAsync(host.Services, client, bad);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        }
        Assert.Empty(recorder.Turns);

        using var fetched = await PostAuthorizedSearchAsync(host.Services, client, request);
        Assert.Equal(HttpStatusCode.OK, fetched.StatusCode);
        Assert.Contains("chat-done", await fetched.Content.ReadAsStringAsync());

        using var plain = await client.PostAsJsonAsync("/api/chat/stream", new { text });
        Assert.Equal(HttpStatusCode.OK, plain.StatusCode);
        Assert.Contains("chat-done", await plain.Content.ReadAsStringAsync());
        Assert.Equal([url, null], recorder.Turns.Select(t => t.WebFetchUrl));
        Assert.All(recorder.Turns, t => Assert.False(t.WebSearch));
    }

    [Fact]
    public async Task WebFetch_OuterDeadlineCancelsBlockedSseWrite()
    {
        const string url = "https://example.com/news";
        var recorder = new SearchCapableProvider();
        await using var host = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(
            services => services.AddSingleton<ILlmProvider>(recorder)));
        using var client = host.CreateClient();
        var chat = host.Services.GetRequiredService<Eva.Backend.Services.Chat.ChatService>();
        using var body = new BlockedSseBody();
        using var caller = new CancellationTokenSource();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller.Token);
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Response.Body = body;

        var streaming = ApiEndpoints.StreamChatAsync(context,
            new Eva.Backend.Services.Chat.ChatTurn($"Read {url}", WebFetchUrl: url), chat, caller.Token,
            startFetchDeadline: _ => deadline);
        try
        {
            var writeToken = await body.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await deadline.CancelAsync();
            await streaming.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(writeToken.IsCancellationRequested);
            Assert.False(caller.IsCancellationRequested);
            Assert.Empty(recorder.Turns); // Backpressure on the conversation frame precedes model invocation.
        }
        finally { caller.Cancel(); }
    }

    private sealed class BlockedSseBody : MemoryStream
    {
        public TaskCompletionSource<CancellationToken> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task FlushAsync(CancellationToken cancellationToken) => BlockAsync(cancellationToken);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(BlockAsync(cancellationToken));

        private Task BlockAsync(CancellationToken ct)
        {
            Entered.TrySetResult(ct);
            return Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
    }

    private static async Task<HttpResponseMessage> PostAuthorizedSearchAsync(IServiceProvider services, HttpClient client, ChatRequestDto dto)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat/stream") { Content = JsonContent.Create(dto) };
        services.GetRequiredService<ChatWebSearchAccess>().Authorize(request);
        return await client.SendAsync(request);
    }

    private sealed class SearchCapableProvider : ILlmProvider, IChatWebSearchCapability, IChatWebFetchCapability
    {
        public bool SupportsWebSearch => true;
        public bool SupportsWebFetch => true;
        public LlmProviderInfo Info { get; } = new("test", "test", ["test"], true, false, true);
        public List<LlmRequest> Turns { get; } = [];

        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default) =>
            Task.FromResult(new LlmResponse("answer", "test", "test", "stop", DateTimeOffset.UtcNow));

        public async IAsyncEnumerable<LlmChunk> StreamAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Turns.Add(request);
            await Task.Yield();
            yield return new LlmChunk("answer", false);
            yield return new LlmChunk(null, true, "stop");
        }
    }

    [Fact]
    public async Task ChatStream_MalformedImageBase64_IsBadRequest()
    {
        // Guarded Convert.FromBase64String → clean 400 BEFORE the SSE stream starts,
        // never a bare 500.
        var response = await _client.PostAsJsonAsync("/api/chat/stream", new ChatRequestDto(
            "look at this",
            Attachments: [new ChatAttachmentDto("image", ImageBase64: "!!!not-base64!!!", MimeType: "image/png")]));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<Dictionary<string, string>>();
        Assert.NotNull(body);
        Assert.Contains("base64", body!["error"], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ChatStream_OversizedImageAttachment_IsPayloadTooLarge()
    {
        // Decoded image cap (§ApiEndpoints.MaxImageAttachmentBytes, 10 MB) → 413, not OOM.
        var oversized = Convert.ToBase64String(new byte[ApiEndpoints.MaxImageAttachmentBytes + 1]);
        var response = await _client.PostAsJsonAsync("/api/chat/stream", new ChatRequestDto(
            "big image",
            Attachments: [new ChatAttachmentDto("image", ImageBase64: oversized, MimeType: "image/png")]));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task ChatStream_ContinuesExistingConversation()
    {
        var first = await PostChatStreamAsync(new ChatRequestDto("hello one"));
        var conversationId = first[0].Payload!.ConversationId;

        var second = await PostChatStreamAsync(new ChatRequestDto("hello two", ConversationId: conversationId));
        Assert.Equal("chat-conversation", second[0].Type);
        Assert.Equal(conversationId, second[0].Payload!.ConversationId);

        var detail = await _client.GetFromJsonAsync<ConversationDetailDto>($"/api/conversations/{conversationId}");
        Assert.NotNull(detail);
        Assert.Equal(4, detail!.Messages.Count); // two turns × (user + assistant)
    }

    [Fact]
    public async Task ChatStream_PreflightErrors()
    {
        // Empty text → 400.
        var empty = await _client.PostAsJsonAsync("/api/chat/stream", new ChatRequestDto(""));
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);

        // Unknown conversation → 404 (before the stream starts).
        var unknownConv = await _client.PostAsJsonAsync("/api/chat/stream",
            new ChatRequestDto("hi", ConversationId: "does-not-exist"));
        Assert.Equal(HttpStatusCode.NotFound, unknownConv.StatusCode);
    }

    [Fact]
    public async Task ChatStream_ImageTurn_VisionDisabled_FallsBackToMockLlm()
    {
        // §13 MockProvider discipline through the real API: vision disabled (repo
        // default) → an image turn degrades to the plain LLM path; the done frame
        // carries no source marker. (Wave 2b: no template id needed — ANY image
        // turn takes the vision path when vision:useLocalVisionOnly.)
        var frames = await PostChatStreamAsync(new ChatRequestDto(
            "extract please",
            Attachments: [new ChatAttachmentDto("image", ImageBase64: TinyPngBase64, MimeType: "image/png")]));

        Assert.Equal("chat-conversation", frames[0].Type);
        Assert.DoesNotContain(frames, f => f.Type == "chat-error");
        Assert.Contains(frames, f => f.Type == "chat-token" && f.Payload!.Text!.StartsWith("mock:"));
        var done = Assert.Single(frames, f => f.Type == "chat-done");
        Assert.Null(done.Payload!.Source);

        // The image was accepted (RAM-only) — only metadata is persisted (§6.1/§9).
        var detail = await _client.GetFromJsonAsync<ConversationDetailDto>(
            $"/api/conversations/{done.Payload.ConversationId}");
        Assert.NotNull(detail);
        Assert.Equal(2, detail!.Messages.Count);
        Assert.Contains("\"kind\":\"image\"", detail.Messages[0].AttachmentJson ?? "");
    }

    [Fact]
    public async Task ChatStream_WithTextAttachment_ReachesLlmAndCompletes()
    {
        // Wave 2b: turns carry their attachments directly (no template rendering) —
        // a text attachment rides along in the prompt and the turn completes normally.
        var frames = await PostChatStreamAsync(new ChatRequestDto(
            "good morning",
            Attachments: [new ChatAttachmentDto("text", Text: "good morning")]));

        Assert.Equal("chat-conversation", frames[0].Type);
        Assert.Contains(frames, f => f.Type == "chat-done");
        Assert.DoesNotContain(frames, f => f.Type == "chat-error");

        // The turn persisted (prompt assembly itself is unit-tested in ChatServiceTests).
        var conversationId = frames[0].Payload!.ConversationId;
        var detail = await _client.GetFromJsonAsync<ConversationDetailDto>($"/api/conversations/{conversationId}");
        Assert.Equal(2, detail!.Messages.Count);
    }

    [Fact]
    public async Task ChatStream_ClientCancel_ClosesStreamWithoutServerFault()
    {
        using var cts = new CancellationTokenSource();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat/stream")
        {
            Content = JsonContent.Create(new ChatRequestDto("cancel me please")),
        };

        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        // Cancel as soon as the response starts — the client must observe a clean
        // close (cancellation), never a server-side fault.
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await using var stream = await response.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync(cts.Token) is not null) { /* drain until cancelled */ }
        });
    }

    // (Wave 2b: TemplateRender_RendersPlaceholdersAndListsKnownOnes +
    // TemplateRender_UnknownTemplate_Is404 are REMOVED with the template system —
    // ApiSmokeTests.TemplateRoutes_AreRetired locks the 404 surface.)

    // -- helpers ---------------------------------------------------------------------------

    private async Task<List<ChatFrame>> PostChatStreamAsync(ChatRequestDto dto)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat/stream")
        {
            Content = JsonContent.Create(dto),
        };
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        return await ReadFramesAsync(response);
    }

    /// <summary>Reads `data:` SSE frames until `chat-done`/`chat-error` or end of stream.</summary>
    private static async Task<List<ChatFrame>> ReadFramesAsync(HttpResponseMessage response)
    {
        var frames = new List<ChatFrame>();
        await using var stream = await response.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream);

        string? line;
        while ((line = await reader.ReadLineAsync()) is not null)
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal))
                continue;

            var frame = JsonSerializer.Deserialize<ChatFrame>(line["data: ".Length..], WebJson);
            if (frame is null)
                continue;
            frames.Add(frame);

            if (frame.Type is "chat-done" or "chat-error")
                break;
        }
        return frames;
    }

    // SSE envelope as the server writes it (ServerEvent + chat payload).
    private sealed record ChatFrame(string Type, FramePayload? Payload);

    private sealed record FramePayload(string? ConversationId, string? MessageId, string? Text, string? Error, string? Source);

    /// <summary>1×1 transparent PNG (valid image bytes for attachment transport tests).</summary>
    private const string TinyPngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";
}
