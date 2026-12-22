using Eva.Backend.Abstractions;
using Eva.Backend.Services.Embeddings;
using Eva.Backend.Services.Models;
using Microsoft.Extensions.Configuration;

namespace Eva.Tests;

/// <summary>
/// §13 MockProvider discipline for embeddings: the deterministic mock provider's
/// properties (bit-stable vectors, prefix separation, norm, similarity ordering), the
/// vector BLOB codec, the options binding and the provider factory (default OFF ⇒
/// nothing — no provider, no model, nothing spawns).
/// </summary>
public sealed class EmbeddingProvidersTests
{
    // -- mock provider properties ------------------------------------------------------------------

    [Fact]
    public void Mock_SameTextAndKind_ProducesBitIdenticalVectors_AcrossInstances()
    {
        var a = new MockEmbeddingProvider();
        var b = new MockEmbeddingProvider();

        var first = a.Embed("Vault architecture notes", EmbeddingKind.Passage);
        var second = b.Embed("Vault architecture notes", EmbeddingKind.Passage);

        Assert.Equal(first, second); // bit-stable: same bytes, same order, forever
        Assert.Equal(EmbeddingVectors.ContractDimensions, first.Length);
    }

    [Fact]
    public async Task Mock_EmbedAsync_MatchesSyncEmbed()
    {
        var provider = new MockEmbeddingProvider();
        var result = await provider.EmbedAsync(new EmbeddingRequest("hello world", EmbeddingKind.Query));
        Assert.Equal(provider.Embed("hello world", EmbeddingKind.Query), result.Vector);
        Assert.Equal(MockEmbeddingProvider.MockModelId, result.ModelId);
    }

    [Fact]
    public void Mock_QueryAndPassagePrefixes_ProduceDifferentVectors()
    {
        var provider = new MockEmbeddingProvider();
        var query = provider.Embed("karate chops", EmbeddingKind.Query);
        var passage = provider.Embed("karate chops", EmbeddingKind.Passage);
        Assert.NotEqual(query, passage); // "query: X" ≠ "passage: X" (§6.7 prefixes)
    }

    [Fact]
    public void Mock_VectorsAreL2Normalized()
    {
        var provider = new MockEmbeddingProvider();
        foreach (var text in new[] { "a", "the quick brown fox", "Nemotron embeddings", "x y z 123" })
        {
            var vector = provider.Embed(text, EmbeddingKind.Passage);
            Assert.True(Math.Abs(EmbeddingVectors.Norm(vector) - 1.0) < 1e-5,
                $"‖v‖₂ should be ≈1 for '{text}', got {EmbeddingVectors.Norm(vector)}");
        }
    }

    [Fact]
    public void Mock_SimilarTexts_HigherCosineThanDissimilar()
    {
        var provider = new MockEmbeddingProvider();
        var anchor = provider.Embed("the cat sat on the warm mat", EmbeddingKind.Passage);
        var similar = provider.Embed("a cat sat on a mat", EmbeddingKind.Passage);
        var dissimilar = provider.Embed("quantum chromodynamics flux tubes", EmbeddingKind.Passage);

        var cosSimilar = EmbeddingVectors.Cosine(anchor, similar);
        var cosDissimilar = EmbeddingVectors.Cosine(anchor, dissimilar);

        Assert.True(cosSimilar > cosDissimilar,
            $"expected cos(similar)={cosSimilar:F4} > cos(dissimilar)={cosDissimilar:F4}");
        Assert.InRange(cosSimilar, 0.0, 1.0);
    }

    [Fact]
    public void Mock_EmptyText_YieldsZeroVector_CosineIsZeroNotNaN()
    {
        var provider = new MockEmbeddingProvider();
        var vector = provider.Embed("", EmbeddingKind.Passage);
        Assert.All(vector, v => Assert.Equal(0f, v));
        Assert.Equal(0, EmbeddingVectors.Cosine(vector, provider.Embed("content", EmbeddingKind.Passage)));
    }

    [Fact]
    public void Mock_Info_IsMockIdentity_NeverTheNemotronIdentity()
    {
        var info = new MockEmbeddingProvider().Info;
        Assert.Equal("mock-embedding-2048", info.ModelId);
        Assert.Equal(EmbeddingVectors.ContractDimensions, info.Dimensions);
        Assert.NotEqual(ModelCatalog.NemotronEmbed1BId, info.ModelId);
        Assert.NotEqual(ModelCatalog.NemotronEmbed1BGgufSha256, info.GgufSha256);
    }

    // -- vector codec ------------------------------------------------------------------------------

    [Fact]
    public void Vectors_BlobRoundTrip_IsExact()
    {
        var provider = new MockEmbeddingProvider();
        var vector = provider.Embed("round trip", EmbeddingKind.Query);
        var blob = EmbeddingVectors.ToBlob(vector);
        Assert.Equal(vector.Length * sizeof(float), blob.Length);
        Assert.Equal(vector, EmbeddingVectors.FromBlob(blob));
    }

    [Fact]
    public void Vectors_FromBlob_RejectsCorruptLength()
    {
        Assert.Throws<InvalidDataException>(() => EmbeddingVectors.FromBlob([1, 2, 3])); // not a float multiple
    }

    [Fact]
    public void Vectors_Cosine_RejectsLengthMismatch_ZeroVectorIsZero()
    {
        Assert.Throws<ArgumentException>(() => EmbeddingVectors.Cosine([1f, 0f], [1f, 0f, 0f]));
        Assert.Equal(0, EmbeddingVectors.Cosine([0f, 0f], [1f, 1f]));
    }

    [Fact]
    public void Vectors_Normalize_IsIdempotent_OnNormalizedInput()
    {
        var provider = new MockEmbeddingProvider();
        var vector = provider.Embed("normalize me", EmbeddingKind.Query);
        var again = EmbeddingVectors.Normalize(vector);
        Assert.Equal(vector, again);
    }

    [Fact]
    public void Vectors_IsNormalized_DetectsNonNormalized()
    {
        Assert.False(EmbeddingVectors.IsNormalized([1f, 1f, 1f, 1f])); // norm = 2
        Assert.True(EmbeddingVectors.IsNormalized(EmbeddingVectors.Normalize([1f, 2f, 3f])));
    }

    // -- options binding -------------------------------------------------------------------------

    [Fact]
    public void Options_Defaults_MatchThe13Discipline()
    {
        var options = EmbeddingOptions.Bind(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        Assert.False(options.Enabled);                                  // DEFAULT OFF (§13)
        Assert.Equal("mock", options.Provider);
        Assert.Equal(ModelCatalog.NemotronEmbed1BId, options.ModelId);
        Assert.Equal(4000, options.MaxDocumentChars);
        Assert.Equal(15, options.WriteTimeoutSeconds);
        Assert.Equal(60, options.TimeoutSeconds);
        Assert.Equal(60, options.TickSeconds);
        Assert.Equal(10, options.StartDelaySeconds);
        Assert.Equal(50, options.MaxEntriesPerTick);
    }

    [Fact]
    public void Options_BindsTheWikiEmbeddingsSection()
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["wiki:embeddings:enabled"] = "true",
                ["wiki:embeddings:provider"] = "NEMOTRON",
                ["wiki:embeddings:modelId"] = "custom-embed",
                ["wiki:embeddings:maxDocumentChars"] = "1234",
                ["wiki:embeddings:writeTimeoutSeconds"] = "7",
                ["wiki:embeddings:tickSeconds"] = "5",
            })
            .Build();

        var options = EmbeddingOptions.Bind(config);
        Assert.True(options.Enabled);
        Assert.Equal("nemotron", options.Provider); // normalized to lower case
        Assert.Equal("custom-embed", options.ModelId);
        Assert.Equal(1234, options.MaxDocumentChars);
        Assert.Equal(7, options.WriteTimeoutSeconds);
        Assert.Equal(5, options.TickSeconds);
    }

    [Fact]
    public void Options_UnknownProvider_FallsBackToMock()
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["wiki:embeddings:enabled"] = "true",
                ["wiki:embeddings:provider"] = "huggingface-co",
            })
            .Build();
        Assert.Equal("mock", EmbeddingOptions.Bind(config).Provider);
    }

    // -- factory ------------------------------------------------------------------------------------

    [Fact]
    public void Factory_Disabled_ReturnsNull_NoProviderActivity()
    {
        var provider = EmbeddingProviderFactory.Create(new EmbeddingOptions()); // disabled
        Assert.Null(provider); // §13: nothing exists, nothing can spawn
    }

    [Fact]
    public void Factory_EnabledMock_ReturnsMockProvider()
    {
        var provider = EmbeddingProviderFactory.Create(
            new EmbeddingOptions { Enabled = true, Provider = "mock" });
        var mock = Assert.IsType<MockEmbeddingProvider>(provider);
        Assert.Equal("mock-embedding-2048", mock.Info.ModelId);
    }

    [Fact]
    public void Factory_EnabledNemotron_ReturnsNemotronProvider_Lazily()
    {
        var manager = new CountingModelManager();
        var provider = EmbeddingProviderFactory.Create(
            new EmbeddingOptions { Enabled = true, Provider = "nemotron" }, manager);
        var nemotron = Assert.IsType<NemotronEmbeddingProvider>(provider);
        Assert.Equal(ModelCatalog.NemotronEmbed1BId, nemotron.Info.ModelId);
        Assert.Equal(0, manager.EnsureCalls); // lazy by contract — no spawn at creation
    }

    private sealed class CountingModelManager : IModelManager
    {
        public int EnsureCalls { get; private set; }
        public IReadOnlyList<string> KnownModelIds => [ModelCatalog.NemotronEmbed1BId];
        public ILocalModelServer GetServer(string modelId) => throw new NotSupportedException();
        public Task<LocalModelEndpoint> EnsureServerAsync(string modelId, IProgress<long>? progress = null, CancellationToken ct = default)
        { EnsureCalls++; return Task.FromResult(new LocalModelEndpoint(modelId, "http://127.0.0.1:1/", "k", 1)); }
        public Task StopServerAsync(string modelId, CancellationToken ct = default) => Task.CompletedTask;
        public bool IsServerRunning(string modelId) => false;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
