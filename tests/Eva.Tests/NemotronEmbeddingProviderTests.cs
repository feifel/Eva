using System.Net;
using System.Text;
using System.Text.Json;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Embeddings;
using Eva.Backend.Services.Models;

namespace Eva.Tests;

/// <summary>
/// <see cref="NemotronEmbeddingProvider"/> against a FAKE HTTP layer + fake model
/// manager — no live server, no models (§13: testable without one). Covers the request
/// shape (§6.7 prefixes applied EXACTLY ONCE, by the provider), dimension validation,
/// defensive renormalization and the honest error paths (server down, malformed
/// response, timeout).
/// </summary>
public sealed class NemotronEmbeddingProviderTests
{
    private const string Endpoint = "http://127.0.0.1:39317/";
    private const string ApiKey = "test-key-123";

    private static NemotronEmbeddingProvider CreateProvider(
        HttpMessageHandler handler, IModelManager? manager = null) =>
        new(new EmbeddingOptions { Enabled = true, Provider = "nemotron", TimeoutSeconds = 5 },
            manager ?? FixedManager(), handler);

    private static IModelManager FixedManager() =>
        new StubModelManager(new LocalModelEndpoint(ModelCatalog.NemotronEmbed1BId, Endpoint, ApiKey, 4242));

    /// <summary>A valid OpenAI-shaped embeddings response with the given dimension.</summary>
    private static HttpResponseMessage EmbeddingsResponse(int dimensions, double scale = 1.0)
    {
        var values = Enumerable.Range(0, dimensions).Select(i => (i + 1) * 0.001 * scale);
        var json = JsonSerializer.Serialize(new
        {
            @object = "list",
            model = ModelCatalog.NemotronEmbed1BId,
            data = new[]
            {
                new
                {
                    @object = "embedding",
                    index = 0,
                    embedding = values,
                },
            },
        });
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return response;
    }

    // -- request shape + prefixes ----------------------------------------------------------------------

    [Fact]
    public async Task EmbedAsync_PostsOpenAiShape_WithPassagePrefix_AppliedOnce()
    {
        var handler = new FakeHandler(_ => EmbeddingsResponse(EmbeddingVectors.ContractDimensions));
        var provider = CreateProvider(handler);

        await provider.EmbedAsync(new EmbeddingRequest("wiki document text", EmbeddingKind.Passage));

        var request = handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("http://127.0.0.1:39317/v1/embeddings", request.RequestUri!.ToString());
        Assert.Equal($"Bearer {ApiKey}", request.Headers.Authorization?.ToString());

        using var doc = JsonDocument.Parse(handler.Bodies.Single());
        var body = doc.RootElement;
        Assert.Equal(ModelCatalog.NemotronEmbed1BId, body.GetProperty("model").GetString());
        var input = body.GetProperty("input");
        Assert.Equal(JsonValueKind.Array, input.ValueKind);
        Assert.Single(input.EnumerateArray());
        // THE prefix rule (§6.7): the provider prepends "passage: " — callers pass raw text.
        Assert.Equal("passage: wiki document text", input[0].GetString());
    }

    [Fact]
    public async Task EmbedAsync_QueryKind_UsesQueryPrefix()
    {
        var handler = new FakeHandler(_ => EmbeddingsResponse(EmbeddingVectors.ContractDimensions));
        var provider = CreateProvider(handler);

        await provider.EmbedAsync(new EmbeddingRequest("search terms", EmbeddingKind.Query));

        using var doc = JsonDocument.Parse(handler.Bodies.Single());
        Assert.Equal("query: search terms", doc.RootElement.GetProperty("input")[0].GetString());
    }

    [Fact]
    public void PrefixFor_Kinds_MapsToThe67Prefixes()
    {
        Assert.Equal("query: ", NemotronEmbeddingProvider.PrefixFor(EmbeddingKind.Query));
        Assert.Equal("passage: ", NemotronEmbeddingProvider.PrefixFor(EmbeddingKind.Passage));
    }

    [Fact]
    public async Task EmbedAsync_EmptyText_FailsHonesty()
    {
        var handler = new FakeHandler(_ => EmbeddingsResponse(EmbeddingVectors.ContractDimensions));
        var provider = CreateProvider(handler);
        await Assert.ThrowsAsync<EmbeddingException>(
            () => provider.EmbedAsync(new EmbeddingRequest("   ", EmbeddingKind.Passage)));
        Assert.Empty(handler.Requests); // no request was sent
    }

    // -- dimension validation -------------------------------------------------------------------------

    [Fact]
    public async Task EmbedAsync_WrongDimension_FailsHonesty()
    {
        var handler = new FakeHandler(_ => EmbeddingsResponse(1536)); // e.g. a different model snuck in
        var provider = CreateProvider(handler);
        var ex = await Assert.ThrowsAsync<EmbeddingException>(
            () => provider.EmbedAsync(new EmbeddingRequest("text", EmbeddingKind.Passage)));
        Assert.Contains("dimension mismatch", ex.Message);
    }

    [Fact]
    public async Task EmbedAsync_NonNormalizedVector_IsRenormalizedDefensively()
    {
        // scale 3.0 → ‖v‖₂ = 3.0 ≠ 1 (a server misconfigured with --embd-normalize -1).
        var handler = new FakeHandler(_ => EmbeddingsResponse(EmbeddingVectors.ContractDimensions, scale: 3.0));
        var provider = CreateProvider(handler);

        var result = await provider.EmbedAsync(new EmbeddingRequest("text", EmbeddingKind.Passage));

        Assert.True(EmbeddingVectors.IsNormalized(result.Vector), "provider must renormalize defensively");
        Assert.Equal(ModelCatalog.NemotronEmbed1BId, result.ModelId);
    }

    [Fact]
    public async Task EmbedAsync_NormalizedVector_PassesThroughUntouched()
    {
        var handler = new FakeHandler(_ => EmbeddingsResponse(EmbeddingVectors.ContractDimensions));
        var provider = CreateProvider(handler);
        var result = await provider.EmbedAsync(new EmbeddingRequest("text", EmbeddingKind.Passage));
        Assert.True(EmbeddingVectors.IsNormalized(result.Vector));
    }

    // -- error paths (honest failure, never a crash) ------------------------------------------------------

    [Fact]
    public async Task EmbedAsync_ServerDown_FailsAsEmbeddingException()
    {
        var manager = new StubModelManager(null, failure: new HttpRequestException("connection refused"));
        var provider = CreateProvider(new FakeHandler(_ => EmbeddingsResponse(2048)), manager);

        var ex = await Assert.ThrowsAsync<EmbeddingException>(
            () => provider.EmbedAsync(new EmbeddingRequest("text", EmbeddingKind.Passage)));
        Assert.Contains("unavailable", ex.Message);
        Assert.IsType<HttpRequestException>(ex.InnerException);
    }

    [Fact]
    public async Task EmbedAsync_UnknownModelId_FailsWithCatalogHint()
    {
        var manager = new StubModelManager(null, failure: new ModelNotFoundException("nope", [ModelCatalog.NemotronEmbed1BId]));
        var provider = CreateProvider(new FakeHandler(_ => EmbeddingsResponse(2048)), manager);

        var ex = await Assert.ThrowsAsync<EmbeddingException>(
            () => provider.EmbedAsync(new EmbeddingRequest("text", EmbeddingKind.Passage)));
        Assert.Contains("not in the model catalog", ex.Message);
    }

    [Fact]
    public async Task EmbedAsync_HttpError_FailsWithStatusAndSnippet()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("upstream exploded"),
        });
        var provider = CreateProvider(handler);

        var ex = await Assert.ThrowsAsync<EmbeddingException>(
            () => provider.EmbedAsync(new EmbeddingRequest("text", EmbeddingKind.Passage)));
        Assert.Contains("502", ex.Message);
        Assert.Contains("upstream exploded", ex.Message);
    }

    [Fact]
    public async Task EmbedAsync_MalformedJson_FailsHonesty()
    {
        var handler = new FakeHandler(_ => Json("{not json"));
        var provider = CreateProvider(handler);
        await Assert.ThrowsAsync<EmbeddingException>(
            () => provider.EmbedAsync(new EmbeddingRequest("text", EmbeddingKind.Passage)));
    }

    [Theory]
    [InlineData("""{"data":[]}""")]                       // no items
    [InlineData("""{"data":[{"embedding":null}]}""")]     // no vector
    [InlineData("""{"data":[{"embedding":[1,null,3]}]}""")] // non-finite member
    public async Task EmbedAsync_MalformedPayload_FailsHonesty(string json)
    {
        var handler = new FakeHandler(_ => Json(json));
        var provider = CreateProvider(handler);
        await Assert.ThrowsAsync<EmbeddingException>(
            () => provider.EmbedAsync(new EmbeddingRequest("text", EmbeddingKind.Passage)));
    }

    [Fact]
    public async Task EmbedAsync_NonLoopbackEndpoint_IsRefused()
    {
        // §9 defense in depth: wiki text must never leave the loopback, whatever the manager claims.
        var manager = new StubModelManager(
            new LocalModelEndpoint(ModelCatalog.NemotronEmbed1BId, "http://10.0.0.5:9/", ApiKey, 1));
        var provider = CreateProvider(new FakeHandler(_ => EmbeddingsResponse(2048)), manager);

        var ex = await Assert.ThrowsAsync<EmbeddingException>(
            () => provider.EmbedAsync(new EmbeddingRequest("text", EmbeddingKind.Passage)));
        Assert.Contains("loopback", ex.Message);
    }

    [Fact]
    public async Task EmbedAsync_Timeout_IsBounded()
    {
        var provider = new NemotronEmbeddingProvider(
            new EmbeddingOptions { Enabled = true, Provider = "nemotron", TimeoutSeconds = 2 },
            FixedManager(), new BlockingHandler());
        // HttpClient.Timeout (2 s here) fires → OperationCanceledException — bounded, never hangs.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.EmbedAsync(new EmbeddingRequest("text", EmbeddingKind.Passage)));
    }

    // -- identity -----------------------------------------------------------------------------------------

    [Fact]
    public void Info_IsTheFixed67ContractIdentity()
    {
        var info = CreateProvider(new FakeHandler(_ => EmbeddingsResponse(2048))).Info;
        Assert.Equal(ModelCatalog.NemotronEmbed1BId, info.ModelId);
        Assert.Equal(ModelCatalog.NemotronEmbed1BRevision, info.Revision);
        Assert.Equal(ModelCatalog.NemotronEmbed1BGgufSha256, info.GgufSha256);
        Assert.Equal(2048, info.Dimensions);
    }

    // -- fakes -------------------------------------------------------------------------------------------

    private static HttpResponseMessage Json(string body)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Content = new StringContent(body, Encoding.UTF8, "application/json");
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

    private sealed class StubModelManager(
        LocalModelEndpoint? endpoint,
        Exception? failure = null) : IModelManager
    {
        public IReadOnlyList<string> KnownModelIds => [ModelCatalog.NemotronEmbed1BId];
        public ILocalModelServer GetServer(string modelId) => throw new NotSupportedException();
        public Task<LocalModelEndpoint> EnsureServerAsync(
            string modelId, IProgress<long>? progress = null, CancellationToken ct = default) =>
            failure is not null
                ? Task.FromException<LocalModelEndpoint>(failure)
                : Task.FromResult(endpoint!);
        public Task StopServerAsync(string modelId, CancellationToken ct = default) => Task.CompletedTask;
        public bool IsServerRunning(string modelId) => endpoint is not null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
