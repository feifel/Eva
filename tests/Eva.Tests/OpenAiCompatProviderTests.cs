using System.Net;
using System.Text.Json;
using System.Text;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Llm;

namespace Eva.Tests;

/// <summary>
/// <see cref="OpenAiCompatProvider"/> against a fake HTTP layer — no live server, no
/// models (§13: MockProvider-first; the provider itself must be testable without one).
/// </summary>
public sealed class OpenAiCompatProviderTests
{
    private static OpenAiCompatOptions Options(
        HttpMessageHandler? handler = null, string? apiKey = null, string model = "test-model") =>
        new(
            BaseUrl: "http://127.0.0.1:9/chat/v1",
            ApiKey: apiKey,
            Model: model,
            Timeout: TimeSpan.FromSeconds(5));

    /// <summary>Provider wired to the fake HTTP layer (the handler is a ctor argument,
    /// NOT part of the options record).</summary>
    private static OpenAiCompatProvider CreateProvider(
        HttpMessageHandler? handler = null, string? apiKey = null, string model = "test-model") =>
        new(Options(handler, apiKey, model), handler);

    private const string SseBody = "" +
        ": keep-alive comment\n" +
        "\n" +
        "data: {\"choices\":[{\"delta\":{\"content\":\"Hello\"}}]}\n" +
        "\n" +
        "data: {\"choices\":[{\"delta\":{\"content\":\" world\"}}]}\n" +
        "\n" +
        "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n" +
        "\n" +
        "data: [DONE]\n" +
        "\n";

    [Fact]
    public async Task StreamAsync_YieldsTokenChunksThenFinalFrame()
    {
        var handler = new FakeHandler(_ => Sse(HttpMethod.Get, SseBody));
        var provider = CreateProvider(handler);

        var request = new LlmRequest([new LlmMessage("user", "hi")]);
        var chunks = new List<LlmChunk>();
        await foreach (var chunk in provider.StreamAsync(request))
            chunks.Add(chunk);

        Assert.Equal(["Hello", " world"], chunks.Where(c => c.Text is not null).Select(c => c.Text));
        var final = chunks.Single(c => c.IsFinal);
        Assert.Equal("stop", final.FinishReason);
        Assert.Null(final.Text);
    }

    [Fact]
    public async Task StreamAsync_SendsOpenAiRequestShape()
    {
        var handler = new FakeHandler(_ => Sse(HttpMethod.Get, SseBody));
        var provider = CreateProvider(handler, apiKey: "secret-1");

        await foreach (var _ in provider.StreamAsync(new LlmRequest(
            [new LlmMessage("system", "be nice"), new LlmMessage("user", "hello")],
            MaxTokens: 128,
            Temperature: 0.5)))
        { /* drain */ }

        var request = handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("http://127.0.0.1:9/chat/v1/chat/completions", request.RequestUri!.ToString());
        Assert.Equal("Bearer secret-1", request.Headers.Authorization?.ToString());

        using var body = System.Text.Json.JsonDocument.Parse(handler.Bodies.Single());
        var root = body.RootElement;
        Assert.Equal("test-model", root.GetProperty("model").GetString());
        Assert.True(root.GetProperty("stream").GetBoolean());
        Assert.Equal(128, root.GetProperty("max_tokens").GetInt32());
        Assert.Equal(0.5, root.GetProperty("temperature").GetDouble());

        var messages = root.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("hello", messages[1].GetProperty("content").GetString());
    }

    [Fact]
    public async Task StreamAsync_EnableThinking_KwargFollowsOptions()
    {
        // The factory binds `llm:openaiCompat:enableThinking` into the options —
        // this pins the other half: the kwarg rides the request body ONLY when the
        // option is set (true/false sent; absent/null → no chat_template_kwargs).
        foreach (var enableThinking in new bool?[] { true, false })
        {
            var handler = new FakeHandler(_ => Sse(HttpMethod.Get, SseBody));
            var provider = new OpenAiCompatProvider(
                Options() with { EnableThinking = enableThinking }, handler);

            await foreach (var _ in provider.StreamAsync(new LlmRequest([new LlmMessage("user", "hi")])))
            { /* drain */ }

            using var body = System.Text.Json.JsonDocument.Parse(handler.Bodies.Single());
            var kwargs = body.RootElement.GetProperty("chat_template_kwargs");
            Assert.Equal(enableThinking, kwargs.GetProperty("enable_thinking").GetBoolean());
        }
    }

    [Fact]
    public async Task StreamAsync_EnableThinkingNull_NoKwarg()
    {
        var handler = new FakeHandler(_ => Sse(HttpMethod.Get, SseBody));
        var provider = CreateProvider(handler); // Options() leaves EnableThinking null

        await foreach (var _ in provider.StreamAsync(new LlmRequest([new LlmMessage("user", "hi")])))
        { /* drain */ }

        using var body = System.Text.Json.JsonDocument.Parse(handler.Bodies.Single());
        Assert.False(body.RootElement.TryGetProperty("chat_template_kwargs", out _));
    }

    [Fact]
    public async Task StreamAsync_ImageAttachment_BecomesContentParts()
    {
        var handler = new FakeHandler(_ => Sse(HttpMethod.Get, SseBody));
        var provider = CreateProvider(handler);

        var request = new LlmRequest(
            [new LlmMessage("user", "what is this?")],
            Attachments: [new LlmAttachment("image", ImageBytes: [1, 2, 3], MimeType: "image/png")]);
        await foreach (var _ in provider.StreamAsync(request)) { /* drain */ }

        using var body = System.Text.Json.JsonDocument.Parse(handler.Bodies.Single());
        var content = body.RootElement.GetProperty("messages")[0].GetProperty("content");
        Assert.Equal(JsonValueKind.Array, content.ValueKind);
        var parts = content.EnumerateArray().ToList();
        // Gemma 4 input-order convention: image before text.
        Assert.Equal("image_url", parts[0].GetProperty("type").GetString());
        Assert.StartsWith("data:image/png;base64,", parts[0].GetProperty("image_url").GetProperty("url").GetString());
        Assert.Equal("text", parts[1].GetProperty("type").GetString());
        Assert.Equal("what is this?", parts[1].GetProperty("text").GetString());
    }

    [Fact]
    public async Task StreamAsync_ImageAttachment_WithHistory_ImageFirstOnlyOnLastUserTurn()
    {
        // Regression (2026-12-26): a text-only history followed by a screenshot turn
        // must attach the image to the new user turn only, with the image part before
        // the text part (Gemma 4 was trained image-first; text-first made it deny the
        // screenshot / call itself a text-only model).
        var handler = new FakeHandler(_ => Sse(HttpMethod.Get, SseBody));
        var provider = CreateProvider(handler);

        var request = new LlmRequest(
            [
                new LlmMessage("user", "Hallo was für ein LLM bist du?"),
                new LlmMessage("assistant", "Ich bin Gemma 4."),
                new LlmMessage("user", "Was siehst du auf dem Screenshot?"),
            ],
            Attachments:
            [
                new LlmAttachment("image", ImageBytes: [1, 2, 3], MimeType: "image/png"),
                new LlmAttachment("image", ImageBytes: [4, 5], MimeType: "image/png"),
            ]);
        await foreach (var _ in provider.StreamAsync(request)) { /* drain */ }

        using var body = System.Text.Json.JsonDocument.Parse(handler.Bodies.Single());
        var messages = body.RootElement.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(3, messages.Count);
        Assert.Equal("Hallo was für ein LLM bist du?",
            messages[0].GetProperty("content").GetString());
        Assert.Equal("Ich bin Gemma 4.", messages[1].GetProperty("content").GetString());

        var parts = messages[2].GetProperty("content").EnumerateArray().ToList();
        string[] expectedTypes = ["image_url", "image_url", "text"];
        Assert.Equal(expectedTypes, parts.Select(p => p.GetProperty("type").GetString()!).ToArray());
        Assert.StartsWith("data:image/png;base64,AQID",
            parts[0].GetProperty("image_url").GetProperty("url").GetString());
        Assert.StartsWith("data:image/png;base64,BAU=",
            parts[1].GetProperty("image_url").GetProperty("url").GetString());
        Assert.Equal("Was siehst du auf dem Screenshot?", parts[2].GetProperty("text").GetString());
    }

    [Fact]
    public async Task CompleteAsync_ParsesNonStreamingResponse()
    {
        var json = """{"model":"test-model","choices":[{"message":{"content":"Hi there"},"finish_reason":"stop"}]}""";
        var handler = new FakeHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = new StringContent(json, Encoding.UTF8, "application/json");
            return response;
        });
        var provider = CreateProvider(handler);

        var result = await provider.CompleteAsync(new LlmRequest([new LlmMessage("user", "hi")]));

        Assert.Equal("Hi there", result.Text);
        Assert.Equal("stop", result.FinishReason);
        Assert.Equal("test-model", result.ModelId);
        Assert.Equal("openai-compat", result.ProviderId);

        using var body = System.Text.Json.JsonDocument.Parse(handler.Bodies.Single());
        Assert.False(body.RootElement.GetProperty("stream").GetBoolean());
    }

    [Fact]
    public async Task NonSuccessStatus_ThrowsWithStatusAndBody()
    {
        var handler = new FakeHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.BadGateway);
            response.Content = new StringContent("upstream exploded");
            return response;
        });
        var provider = CreateProvider(handler);

        var ex = await Assert.ThrowsAsync<OpenAiCompatException>(async () =>
            await provider.CompleteAsync(new LlmRequest([new LlmMessage("user", "hi")])));

        Assert.Equal(502, ex.StatusCode);
        Assert.Contains("upstream exploded", ex.Body);
    }

    [Fact]
    public async Task StreamAsync_ContentPartsArrayDelta_IsSkippedNotFatal()
    {
        // Some providers stream `delta.content` as a content-parts array — the provider
        // must skip such frames (not throw) so one exotic frame can't kill the turn.
        var sse = "" +
            "data: {\"choices\":[{\"delta\":{\"content\":[{\"type\":\"text\",\"text\":\"Hello\"}]}}]}\n" +
            "\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\" world\"}}]}\n" +
            "\n" +
            "data: [DONE]\n" +
            "\n";
        var handler = new FakeHandler(_ => Sse(HttpMethod.Get, sse));
        var provider = CreateProvider(handler);

        var chunks = new List<LlmChunk>();
        await foreach (var chunk in provider.StreamAsync(new LlmRequest([new LlmMessage("user", "hi")])))
            chunks.Add(chunk);

        Assert.Equal([" world"], chunks.Where(c => c.Text is not null).Select(c => c.Text));
        Assert.Equal("stop", chunks.Single(c => c.IsFinal).FinishReason);
    }

    [Fact]
    public async Task StreamAsync_CancellationPropagates()
    {
        var handler = new BlockingHandler();
        var provider = CreateProvider(handler);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in provider.StreamAsync(
                new LlmRequest([new LlmMessage("user", "hi")]), cts.Token))
            { /* drain */ }
        });
    }

    [Fact]
    public void Constructor_RejectsInvalidBaseUrl()
    {
        Assert.Throws<ArgumentException>(() => new OpenAiCompatProvider(Options() with { BaseUrl = "" }));
        Assert.Throws<ArgumentException>(() => new OpenAiCompatProvider(Options() with { BaseUrl = "not-a-url" }));
        Assert.Throws<ArgumentException>(() => new OpenAiCompatProvider(Options() with { BaseUrl = "ftp://x/v1" }));
    }

    [Fact]
    public void Info_DescribesProviderAndLocality()
    {
        var local = new OpenAiCompatProvider(Options() with { BaseUrl = "http://127.0.0.1:8080/v1" });
        Assert.True(local.Info.IsLocal);
        Assert.True(local.Info.SupportsStreaming);
        Assert.True(local.Info.SupportsVision);

        var remote = new OpenAiCompatProvider(Options() with { BaseUrl = "https://openai.example/v1" });
        Assert.False(remote.Info.IsLocal);
    }

    [Fact]
    public async Task StreamAsync_WithoutDoneFrame_StillCompletesWithFinalFrame()
    {
        // Server drops the connection mid-stream: the caller still gets a terminal frame.
        var sse = "data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n\n";
        var handler = new FakeHandler(_ => Sse(HttpMethod.Get, sse));
        var provider = CreateProvider(handler);

        var chunks = new List<LlmChunk>();
        await foreach (var chunk in provider.StreamAsync(new LlmRequest([new LlmMessage("user", "hi")])))
            chunks.Add(chunk);

        Assert.Equal("partial", chunks.Single(c => c.Text is not null).Text);
        Assert.True(chunks[^1].IsFinal);
    }

    // -- fakes -------------------------------------------------------------------------

    private static HttpResponseMessage Sse(HttpMethod method, string body)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Content = new StringContent(body, Encoding.UTF8, "text/event-stream");
        return response;
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            return responder(request);
        }
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); // throws on cancel
            throw new InvalidOperationException("unreachable");
        }
    }
}
