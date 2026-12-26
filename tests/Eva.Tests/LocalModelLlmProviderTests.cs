using System.Net;
using System.Text;
using System.Text.Json;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Llm;
using Eva.Backend.Services.Models;
using Microsoft.Extensions.Configuration;

namespace Eva.Tests;

/// <summary>
/// <see cref="LocalModelLlmProvider"/> against a fake model manager + fake HTTP layer —
/// no live llama-server, no models (§13). Covers per-request endpoint/key resolution
/// (ModelManager-owned loopback endpoint + per-run API key, §6.6/§9), loopback guard,
/// model-catalog error, image content-parts, streaming and the factory selection.
/// </summary>
public sealed class LocalModelLlmProviderTests
{
    private const string ModelId = ModelCatalog.Gemma4E4BItId;

    private static LocalModelLlmOptions Options() => new()
    {
        ModelId = ModelId,
        Timeout = TimeSpan.FromSeconds(5),
    };

    private static HttpResponseMessage Sse(string content)
    {
        var body = $"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{content}\"}}}}]}}\n\n" +
                   "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
                   "data: [DONE]\n\n";
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Content = new StringContent(body, Encoding.UTF8, "text/event-stream");
        return response;
    }

    [Fact]
    public async Task StreamAsync_ResolvesEndpoint_AndSendsModelAndBearerKey()
    {
        var handler = new CapturingHandler(_ => Sse("Hallo"));
        var manager = new FakeModelManager();
        manager.Endpoints.Enqueue(new LocalModelEndpoint(ModelId, "http://127.0.0.1:9", "run-key-1", 100));
        var provider = new LocalModelLlmProvider(manager, Options(), handler);

        var chunks = new List<LlmChunk>();
        await foreach (var chunk in provider.StreamAsync(new LlmRequest([new LlmMessage("user", "hi")])))
            chunks.Add(chunk);

        Assert.Equal("local-model", provider.Info.Id);
        Assert.True(provider.Info.IsLocal);
        Assert.True(provider.Info.SupportsStreaming);
        Assert.True(provider.Info.SupportsVision);
        Assert.Equal(ModelId, provider.Info.Models.Single());

        Assert.Contains(chunks, c => c.Text == "Hallo");
        Assert.Equal("stop", chunks[^1].FinishReason);
        Assert.Equal(1, manager.EnsureCalls);

        var request = handler.Requests.Single();
        Assert.Equal("http://127.0.0.1:9/chat/completions", request.RequestUri!.ToString());
        Assert.Equal("Bearer run-key-1", request.Headers.Authorization?.ToString());
        using var body = JsonDocument.Parse(handler.Bodies.Single());
        Assert.Equal(ModelId, body.RootElement.GetProperty("model").GetString());
        Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
    }

    [Fact]
    public async Task EndpointAndKey_AreResolvedPerRequest_NoStaleDefaultHeader()
    {
        // Simulates a server restart: the ModelManager hands out a new port + key.
        var handler = new CapturingHandler(_ => Sse("ok"));
        var manager = new FakeModelManager();
        manager.Endpoints.Enqueue(new LocalModelEndpoint(ModelId, "http://127.0.0.1:9", "run-key-1", 100));
        manager.Endpoints.Enqueue(new LocalModelEndpoint(ModelId, "http://127.0.0.1:10", "run-key-2", 200));
        var provider = new LocalModelLlmProvider(manager, Options(), handler);

        await foreach (var _ in provider.StreamAsync(new LlmRequest([new LlmMessage("user", "one")]))) { }
        await foreach (var _ in provider.StreamAsync(new LlmRequest([new LlmMessage("user", "two")]))) { }

        Assert.Equal(2, manager.EnsureCalls);
        Assert.Equal("http://127.0.0.1:9/chat/completions", handler.Requests[0].RequestUri!.ToString());
        Assert.Equal("Bearer run-key-1", handler.Requests[0].Headers.Authorization?.ToString());
        Assert.Equal("http://127.0.0.1:10/chat/completions", handler.Requests[1].RequestUri!.ToString());
        Assert.Equal("Bearer run-key-2", handler.Requests[1].Headers.Authorization?.ToString());
    }

    [Fact]
    public async Task StreamAsync_SendsSamplingParams_WhenConfigured()
    {
        var handler = new CapturingHandler(_ => Sse("ok"));
        var manager = new FakeModelManager();
        manager.Endpoints.Enqueue(new LocalModelEndpoint(ModelId, "http://127.0.0.1:9", "k", 1));
        var provider = new LocalModelLlmProvider(manager, Options() with
        {
            Temperature = 1.0,
            TopP = 0.95,
            TopK = 64,
        }, handler);

        await foreach (var _ in provider.StreamAsync(new LlmRequest([new LlmMessage("user", "hi")]))) { }

        using var body = JsonDocument.Parse(handler.Bodies.Single());
        Assert.Equal(1.0, body.RootElement.GetProperty("temperature").GetDouble());
        Assert.Equal(0.95, body.RootElement.GetProperty("top_p").GetDouble());
        Assert.Equal(64, body.RootElement.GetProperty("top_k").GetInt32());
        // Thinking is off by default (Gemma 4 otherwise emits reasoning_content first).
        Assert.False(body.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
    }

    [Fact]
    public async Task StreamAsync_IgnoresReasoningContentFrames()
    {
        // Gemma 4 thinking (when enabled): `reasoning_content` deltas must never leak
        // into the visible chat answer — only `content` frames are surfaced.
        var body = "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"secret thoughts\"}}]}\n\n" +
                   "data: {\"choices\":[{\"delta\":{\"content\":\"visible\"}}]}\n\n" +
                   "data: {\"choices\":[{\"delta\":{\"content\":\" answer\"}}]}\n\n" +
                   "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
                   "data: [DONE]\n\n";
        var handler = new CapturingHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/event-stream"),
            };
            return response;
        });
        var manager = new FakeModelManager();
        manager.Endpoints.Enqueue(new LocalModelEndpoint(ModelId, "http://127.0.0.1:9", "k", 1));
        var provider = new LocalModelLlmProvider(manager, Options() with { EnableThinking = true }, handler);

        var text = new StringBuilder();
        await foreach (var chunk in provider.StreamAsync(new LlmRequest([new LlmMessage("user", "hi")])))
            text.Append(chunk.Text);

        Assert.Equal("visible answer", text.ToString());
        Assert.DoesNotContain("secret", text.ToString());
    }

    [Fact]
    public async Task StreamAsync_ImageAttachment_BecomesContentParts()
    {
        var handler = new CapturingHandler(_ => Sse("ok"));
        var manager = new FakeModelManager();
        manager.Endpoints.Enqueue(new LocalModelEndpoint(ModelId, "http://127.0.0.1:9", "k", 1));
        var provider = new LocalModelLlmProvider(manager, Options(), handler);

        await foreach (var _ in provider.StreamAsync(new LlmRequest(
            [new LlmMessage("user", "what is this?")],
            Attachments: [new LlmAttachment("image", ImageBytes: [1, 2, 3], MimeType: "image/png")])))
        { }

        using var body = JsonDocument.Parse(handler.Bodies.Single());
        var content = body.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.Equal(JsonValueKind.Array, content.ValueKind);
        var parts = content.EnumerateArray().ToList();
        // Gemma 4 was trained image-first — the image part precedes the user text.
        Assert.Equal("image_url", parts[0].GetProperty("type").GetString());
        Assert.StartsWith("data:image/png;base64,", parts[0].GetProperty("image_url").GetProperty("url").GetString());
        Assert.Equal("text", parts[1].GetProperty("type").GetString());
        Assert.Equal("what is this?", parts[1].GetProperty("text").GetString());
    }

    [Fact]
    public async Task CompleteAsync_ParsesNonStreamingResponse()
    {
        var json = """{"model":"gemma4-e4b-it","choices":[{"message":{"content":"Antwort"},"finish_reason":"stop"}]}""";
        var handler = new CapturingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        });
        var manager = new FakeModelManager();
        manager.Endpoints.Enqueue(new LocalModelEndpoint(ModelId, "http://127.0.0.1:9", "k", 1));
        var provider = new LocalModelLlmProvider(manager, Options(), handler);

        var result = await provider.CompleteAsync(new LlmRequest([new LlmMessage("user", "hi")]));

        Assert.Equal("Antwort", result.Text);
        Assert.Equal("local-model", result.ProviderId);
        Assert.Equal(ModelId, result.ModelId);
    }

    [Fact]
    public async Task NonLoopbackEndpoint_IsRejected_BeforeAnyRequest()
    {
        var handler = new CapturingHandler(_ => Sse("ok"));
        var manager = new FakeModelManager();
        manager.Endpoints.Enqueue(new LocalModelEndpoint(ModelId, "http://192.168.1.5:8080", "k", 1));
        var provider = new LocalModelLlmProvider(manager, Options(), handler);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in provider.StreamAsync(new LlmRequest([new LlmMessage("user", "hi")]))) { }
        });
        Assert.Contains("loopback", ex.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task UnknownModelId_ShowsCatalogHint()
    {
        var handler = new CapturingHandler(_ => Sse("ok"));
        var manager = new FakeModelManager(); // empty queue → no endpoint ever returned
        var provider = new LocalModelLlmProvider(manager,
            Options() with { ModelId = "no-such-model" }, handler);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in provider.StreamAsync(new LlmRequest([new LlmMessage("user", "hi")]))) { }
        });
        Assert.Contains("no-such-model", ex.Message);
        Assert.Contains(ModelCatalog.Gemma4E4BItId, ex.Message);
    }

    [Fact]
    public void OptionsBind_ParsesAllKeys()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["llm:localModel:modelId"] = " custom-model ",
            ["llm:localModel:temperature"] = "0.4",
            ["llm:localModel:maxTokens"] = "512",
            ["llm:localModel:topP"] = "0.95",
            ["llm:localModel:topK"] = "64",
            ["llm:localModel:enableThinking"] = "true",
            ["llm:localModel:timeoutSeconds"] = "90",
        }).Build();

        var options = LocalModelLlmOptions.Bind(configuration);

        Assert.Equal("custom-model", options.ModelId);
        Assert.Equal(0.4, options.Temperature);
        Assert.Equal(512, options.MaxTokens);
        Assert.Equal(0.95, options.TopP);
        Assert.Equal(64, options.TopK);
        Assert.True(options.EnableThinking);
        Assert.Equal(TimeSpan.FromSeconds(90), options.Timeout);
    }

    [Fact]
    public void Options_Default_ThinkingDisabled()
    {
        Assert.False(new LocalModelLlmOptions().EnableThinking);
    }

    [Fact]
    public void Factory_LocalModel_WithManager_CreatesLocalProvider()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["llm:provider"] = "local-model",
            ["llm:localModel:modelId"] = ModelId,
        }).Build();

        var provider = LlmProviderFactory.Create(config, modelManager: new FakeModelManager());

        var local = Assert.IsType<LocalModelLlmProvider>(provider);
        Assert.Equal("local-model", local.Info.Id);
    }

    [Fact]
    public void Factory_LocalModel_WithoutManager_FallsBackToMock()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["llm:provider"] = "local-model",
        }).Build();

        Assert.IsType<MockLlmProvider>(LlmProviderFactory.Create(config));
    }

    [Fact]
    public void SelectProvider_Auto_PicksLocalModel_WhenLocalModelIdConfigured()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["llm:provider"] = "auto",
            ["llm:localModel:modelId"] = ModelId,
        }).Build();

        Assert.Equal("local-model", LlmProviderFactory.SelectProvider(config, secretStoreAvailable: false));
    }

    private sealed class FakeModelManager : IModelManager
    {
        public Queue<LocalModelEndpoint> Endpoints { get; } = new();
        public int EnsureCalls { get; private set; }

        public IReadOnlyList<string> KnownModelIds { get; } = [ModelId, ModelCatalog.VisionPsy2_850MId];

        public ILocalModelServer GetServer(string modelId) => throw new NotSupportedException();

        public Task<LocalModelEndpoint> EnsureServerAsync(
            string modelId, IProgress<long>? progress = null, CancellationToken ct = default)
        {
            EnsureCalls++;
            if (Endpoints.Count == 0)
                throw new ModelNotFoundException(modelId, KnownModelIds);
            return Task.FromResult(Endpoints.Dequeue());
        }

        public Task StopServerAsync(string modelId, CancellationToken ct = default) => Task.CompletedTask;

        public bool IsServerRunning(string modelId) => false;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CapturingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            return responder(request);
        }
    }
}
