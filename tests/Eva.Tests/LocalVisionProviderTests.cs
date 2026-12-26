using System.Net;
using System.Text;
using System.Text.Json;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Models;
using Eva.Backend.Services.Vision;
using SkiaSharp;

namespace Eva.Tests;

/// <summary>
/// <see cref="LocalVisionProvider"/> against a fake model manager + fake HTTP layer —
/// no live llama-server, no models (§13 MockProvider discipline). Covers the §6.1
/// classification happy path (typed result incl. fenced JSON and case normalization),
/// malformed-output error mapping, HTTP error mapping, extraction
/// passthrough, and the exact request shape (data-URL image, response_format, Bearer
/// key, /v1/chat/completions) — plus the downscale-before-encode guarantee.
/// </summary>
public sealed class LocalVisionProviderTests
{
    private const string EndpointUrl = "http://127.0.0.1:9";
    private const string ApiKey = "local-run-key";

    private static readonly LocalModelEndpoint Endpoint =
        new(ModelCatalog.VisionPsy2_850MId, EndpointUrl, ApiKey, ProcessId: 4242);

    private static VisionOptions Options() => new()
    {
        UseLocalVisionOnly = true,
        ModelId = ModelCatalog.VisionPsy2_850MId,
        TimeoutSeconds = 5,
    };

    private static LocalVisionProvider CreateProvider(FakeHandler handler, FakeModelManager? manager = null) =>
        new(Options(), manager ?? new FakeModelManager(Endpoint), handler);

    /// <summary>A tiny valid PNG (1×1) — preprocessing must pass it through untouched.</summary>
    private static readonly ImageInput TinyPng = new(Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="),
        "image/png");

    private static HttpResponseMessage ChatCompletion(string content)
    {
        var body = JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { content }, finish_reason = "stop" } },
        });
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
    }

    // -- classification -------------------------------------------------------------------

    [Fact]
    public async Task Classify_CannedVlmJson_MapsToTypedReader()
    {
        var handler = new FakeHandler(_ => ChatCompletion(
            """{"project":"Eva","task":null,"activity":"coding","confidence":0.8,"summary":"An editor is open."}"""));
        var provider = CreateProvider(handler);

        var result = await provider.ClassifyAsync(TinyPng);

        Assert.Equal("Eva", result.Project);
        Assert.Null(result.Task);
        Assert.Equal("coding", result.Activity);
        Assert.Equal(0.8, result.Confidence);
        Assert.Equal("An editor is open.", result.Summary);
        Assert.True(provider.IsAvailable);
    }

    [Fact]
    public async Task Classify_FencedJson_NormalizesActivity()
    {
        var handler = new FakeHandler(_ => ChatCompletion(
            "```json\n{\"project\":null,\"task\":null,\"activity\":\"BROWSING\",\"confidence\":0.3,\"summary\":\"News site.\"}\n```"));
        var provider = CreateProvider(handler);

        var result = await provider.ClassifyAsync(TinyPng);

        Assert.Equal("browsing", result.Activity);
        Assert.Equal(0.3, result.Confidence);
    }

    [Theory]
    [InlineData("the model rambled instead of JSON")]
    [InlineData("{\"activity\":\"dancing\",\"confidence\":0.5,\"summary\":\"x\"}")]
    [InlineData("{\"activity\":\"coding\",\"confidence\":0.5}")]
    public async Task Classify_MalformedOutput_ThrowsClearVisionException(string content)
    {
        var handler = new FakeHandler(_ => ChatCompletion(content));
        var provider = CreateProvider(handler);

        var ex = await Assert.ThrowsAsync<VisionException>(() => provider.ClassifyAsync(TinyPng));
        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
    }

    [Fact]
    public async Task Classify_HttpError_MapsToVisionExceptionWithStatus()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("llama-server exploded"),
        });
        var provider = CreateProvider(handler);

        var ex = await Assert.ThrowsAsync<VisionException>(() => provider.ClassifyAsync(TinyPng));
        Assert.Contains("502", ex.Message);
    }

    [Fact]
    public async Task Classify_NoContentInResponse_ThrowsVisionException()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"choices":[{"message":{}}]}""", Encoding.UTF8, "application/json"),
        });
        var provider = CreateProvider(handler);

        await Assert.ThrowsAsync<VisionException>(() => provider.ClassifyAsync(TinyPng));
    }

    [Fact]
    public async Task Classify_SendsOpenAiVisionRequestShape()
    {
        var handler = new FakeHandler(_ => ChatCompletion(
            """{"activity":"other","confidence":0.1,"summary":"x"}"""));
        var provider = CreateProvider(handler);

        await provider.ClassifyAsync(TinyPng);

        var request = handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"{EndpointUrl}/v1/chat/completions", request.RequestUri!.ToString());
        Assert.Equal($"Bearer {ApiKey}", request.Headers.Authorization?.ToString());

        using var body = JsonDocument.Parse(handler.Bodies.Single());
        var root = body.RootElement;
        Assert.Equal(ModelCatalog.VisionPsy2_850MId, root.GetProperty("model").GetString());
        Assert.False(root.GetProperty("stream").GetBoolean());
        Assert.Equal(0, root.GetProperty("temperature").GetDouble());
        Assert.Equal(512, root.GetProperty("max_tokens").GetInt32());
        Assert.Equal("json_object", root.GetProperty("response_format").GetProperty("type").GetString());

        var content = root.GetProperty("messages")[0].GetProperty("content");
        Assert.Equal(JsonValueKind.Array, content.ValueKind); // text + image_url parts
        var parts = content.EnumerateArray().ToList();
        Assert.Equal("text", parts[0].GetProperty("type").GetString());
        Assert.Equal(VisionPrompts.ClassificationPrompt, parts[0].GetProperty("text").GetString());
        Assert.Equal("image_url", parts[1].GetProperty("type").GetString());
        var url = parts[1].GetProperty("image_url").GetProperty("url").GetString()!;
        Assert.StartsWith("data:image/png;base64,", url);
        Assert.Equal(Convert.ToBase64String(TinyPng.Bytes), url["data:image/png;base64,".Length..]);
    }

    [Fact]
    public async Task Classify_NativeDefault_SendsBytesUntouched()
    {
        // §16 (2026-12-26): the default is NATIVE — a raw 2000 px screenshot must
        // reach the endpoint byte-identical, never downscaled.
        var oversized = GeneratePng(2000, 500);
        var handler = new FakeHandler(_ => ChatCompletion(
            """{"activity":"other","confidence":0.1,"summary":"x"}"""));
        var provider = CreateProvider(handler);

        await provider.ClassifyAsync(new ImageInput(oversized, "image/png"));

        using var body = JsonDocument.Parse(handler.Bodies.Single());
        var url = body.RootElement.GetProperty("messages")[0].GetProperty("content")
            .EnumerateArray().Single(p => p.GetProperty("type").GetString() == "image_url")
            .GetProperty("image_url").GetProperty("url").GetString()!;
        var decoded = Convert.FromBase64String(url["data:image/png;base64,".Length..]);
        Assert.Equal(oversized, decoded); // byte-identical — no decode, no re-encode
    }

    [Fact]
    public async Task Classify_ExplicitMaxLongEdge_DownscalesBeforeEncoding()
    {
        // Opt-in downscale (vision:maxLongEdge > 0): the bytes that reach the endpoint
        // must be ≤ the configured long edge.
        var oversized = GeneratePng(2000, 500);
        var handler = new FakeHandler(_ => ChatCompletion(
            """{"activity":"other","confidence":0.1,"summary":"x"}"""));
        var provider = new LocalVisionProvider(
            Options() with { MaxLongEdge = 1024 }, new FakeModelManager(Endpoint), handler);

        await provider.ClassifyAsync(new ImageInput(oversized, "image/png"));

        using var body = JsonDocument.Parse(handler.Bodies.Single());
        var url = body.RootElement.GetProperty("messages")[0].GetProperty("content")
            .EnumerateArray().Single(p => p.GetProperty("type").GetString() == "image_url")
            .GetProperty("image_url").GetProperty("url").GetString()!;
        var decoded = Convert.FromBase64String(url["data:image/png;base64,".Length..]);
        using var bitmap = SKBitmap.Decode(decoded)!;
        Assert.True(Math.Max(bitmap.Width, bitmap.Height) <= 1024);
        Assert.Equal(1024, bitmap.Width);
    }

    // -- extraction ----------------------------------------------------------

    [Fact]
    public async Task ExtractText_MarkdownPassthrough()
    {
        var handler = new FakeHandler(_ => ChatCompletion("# Title\n\n- item one\n- item two"));
        var provider = CreateProvider(handler);

        var markdown = await provider.ExtractTextAsync(TinyPng);

        Assert.Equal("# Title\n\n- item one\n- item two", markdown);
    }

    [Fact]
    public async Task ExtractText_SendsTextModeRequestShape()
    {
        var handler = new FakeHandler(_ => ChatCompletion("extracted"));
        var provider = CreateProvider(handler);

        await provider.ExtractTextAsync(TinyPng);

        using var body = JsonDocument.Parse(handler.Bodies.Single());
        var root = body.RootElement;
        Assert.False(root.TryGetProperty("response_format", out _)); // no JSON mode for extraction
        Assert.Equal(2048, root.GetProperty("max_tokens").GetInt32());
        var parts = root.GetProperty("messages")[0].GetProperty("content").EnumerateArray().ToList();
        Assert.Equal(VisionPrompts.ExtractionPrompt, parts[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task ExtractText_EmptyAnswer_ThrowsVisionException()
    {
        var handler = new FakeHandler(_ => ChatCompletion("   "));
        var provider = CreateProvider(handler);

        await Assert.ThrowsAsync<VisionException>(() => provider.ExtractTextAsync(TinyPng));
    }

    // -- lifecycle / security -------------------------------------------------------------

    [Fact]
    public async Task EnsureServer_IsLazy_AndCalledPerUse()
    {
        var manager = new FakeModelManager(Endpoint);
        var handler = new FakeHandler(_ => ChatCompletion(
            """{"activity":"other","confidence":0.1,"summary":"x"}"""));
        var provider = new LocalVisionProvider(Options(), manager, handler);

        Assert.Equal(0, manager.EnsureCalls); // nothing spawned before the first call (§13)
        await provider.ClassifyAsync(TinyPng);
        Assert.Equal(1, manager.EnsureCalls);
        await provider.ExtractTextAsync(TinyPng);
        Assert.Equal(2, manager.EnsureCalls);
    }

    [Fact]
    public async Task UnknownModel_MapsToVisionExceptionWithCatalogHint()
    {
        var manager = new FakeModelManager(Endpoint, failure: new ModelNotFoundException("nope", ["visionpsy2-850m"]));
        var provider = CreateProvider(new FakeHandler(_ => ChatCompletion("x")), manager);

        var ex = await Assert.ThrowsAsync<VisionException>(() => provider.ClassifyAsync(TinyPng));
        Assert.Contains("vision:modelId", ex.Message);
    }

    [Fact]
    public async Task NonLoopbackEndpoint_Refused()
    {
        // §9 defense in depth: screenshot bytes never leave loopback, even on a
        // misconfigured endpoint.
        var manager = new FakeModelManager(
            new LocalModelEndpoint(ModelCatalog.VisionPsy2_850MId, "http://evil.example", ApiKey, 1));
        var provider = CreateProvider(new FakeHandler(_ => ChatCompletion("x")), manager);

        var ex = await Assert.ThrowsAsync<VisionException>(() => provider.ClassifyAsync(TinyPng));
        Assert.Contains("loopback", ex.Message);
    }

    // -- fakes ------------------------------------------------------------------------------

    private static byte[] GeneratePng(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private sealed class FakeModelManager(LocalModelEndpoint endpoint, Exception? failure = null) : IModelManager
    {
        public int EnsureCalls { get; private set; }

        public IReadOnlyList<string> KnownModelIds { get; } = [ModelCatalog.VisionPsy2_850MId];

        public ILocalModelServer GetServer(string modelId) =>
            throw new NotSupportedException("LocalVisionProvider must use EnsureServerAsync");

        public Task<LocalModelEndpoint> EnsureServerAsync(
            string modelId, IProgress<long>? progress = null, CancellationToken ct = default)
        {
            EnsureCalls++;
            return failure is not null ? Task.FromException<LocalModelEndpoint>(failure) : Task.FromResult(endpoint);
        }

        public Task StopServerAsync(string modelId, CancellationToken ct = default) => Task.CompletedTask;

        public bool IsServerRunning(string modelId) => true;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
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
}
