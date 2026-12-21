using Eva.Backend.Abstractions;
using Eva.Backend.Services.Models;
using Eva.Backend.Services.Vision;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Eva.Tests;

/// <summary>
/// Vision DI/config resolution (§13 MockProvider discipline): the app must resolve a
/// working <see cref="IVisionProvider"/> with ZERO models — default config yields the
/// non-available <see cref="MockVisionProvider"/> (nothing ever spawns), `vision:enabled`
/// yields the lazy <see cref="LocalVisionProvider"/> through the same factory call
/// Program.cs makes, and <see cref="VisionOptions.Bind"/> parses every config key.
/// </summary>
[Collection("eva-api")] // shares the hermetic host fixture — proves the REAL Program.cs wiring
public sealed class VisionDiTests(EvaApiFactory factory)
{
    [Fact]
    public void DefaultConfig_ResolvesMockVisionProvider_WithZeroModels()
    {
        // The shared host runs with the repo defaults (vision disabled, mock LLM).
        var vision = factory.Services.GetRequiredService<IVisionProvider>();

        var mock = Assert.IsType<MockVisionProvider>(vision);
        Assert.False(mock.IsAvailable); // chat degrades to the plain LLM path — nothing spawns

        // The ModelManager is registered for the vision pipeline too, and stays idle:
        // no model server was spawned by mere DI resolution (§6.6 lazy contract).
        var modelManager = factory.Services.GetRequiredService<IModelManager>();
        Assert.Contains(ModelCatalog.VisionPsy2_850MId, modelManager.KnownModelIds);
    }

    [Fact]
    public void VisionOptionsBind_ParsesEveryKey()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["vision:enabled"] = "true",
            ["vision:modelId"] = "  custom-vlm  ",
            ["vision:maxLongEdge"] = "512",
            ["vision:timeoutSeconds"] = "42",
            ["vision:minConfidence"] = "0.35",
        }).Build();

        var options = VisionOptions.Bind(configuration);

        Assert.True(options.Enabled);
        Assert.Equal("custom-vlm", options.ModelId);
        Assert.Equal(512, options.MaxLongEdge);
        Assert.Equal(42, options.TimeoutSeconds);
        Assert.Equal(0.35, options.MinConfidence);
    }

    [Fact]
    public void VisionOptionsBind_EmptySection_ProductDefaults()
    {
        var options = VisionOptions.Bind(new ConfigurationBuilder().Build());

        Assert.False(options.Enabled); // §13: zero models unless explicitly configured
        Assert.Equal(ModelCatalog.VisionPsy2_850MId, options.ModelId);
        Assert.Equal(VisionOptions.DefaultMaxLongEdge, options.MaxLongEdge);
        Assert.Equal(VisionOptions.DefaultTimeoutSeconds, options.TimeoutSeconds);
    }

    [Fact]
    public void VisionOptionsBind_ClampsAndIgnoresGarbage()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["vision:maxLongEdge"] = "999999",   // clamped to MaxMaxLongEdge
            ["vision:timeoutSeconds"] = "-5",    // ignored (must be > 0)
            ["vision:minConfidence"] = "2",      // ignored (must be in [0,1])
            ["vision:enabled"] = "maybe",        // ignored (unparseable)
        }).Build();

        var options = VisionOptions.Bind(configuration);

        Assert.Equal(VisionOptions.MaxMaxLongEdge, options.MaxLongEdge);
        Assert.Equal(VisionOptions.DefaultTimeoutSeconds, options.TimeoutSeconds);
        Assert.Equal(0, options.MinConfidence);
        Assert.False(options.Enabled);
    }

    [Fact]
    public void Factory_Disabled_MockUnavailable_Enabled_LazyLocal()
    {
        var manager = new IdleModelManager();

        var disabled = VisionProviderFactory.Create(new VisionOptions { Enabled = false }, manager);
        var disabledMock = Assert.IsType<MockVisionProvider>(disabled);
        Assert.False(disabledMock.IsAvailable);

        var enabled = VisionProviderFactory.Create(new VisionOptions { Enabled = true }, manager);
        Assert.IsType<LocalVisionProvider>(enabled);
        Assert.True(enabled.IsAvailable);
        Assert.Equal(0, manager.EnsureCalls); // lazy: the factory never spawns (§6.6/§13)
    }

    /// <summary>Records that nothing ever asked for a server (lazy-spawn proof).</summary>
    private sealed class IdleModelManager : IModelManager
    {
        public int EnsureCalls { get; private set; }

        public IReadOnlyList<string> KnownModelIds { get; } = [ModelCatalog.VisionPsy2_850MId];

        public ILocalModelServer GetServer(string modelId) =>
            throw new NotSupportedException();

        public Task<LocalModelEndpoint> EnsureServerAsync(
            string modelId, IProgress<long>? progress = null, CancellationToken ct = default)
        {
            EnsureCalls++;
            return Task.FromResult(new LocalModelEndpoint(modelId, "http://127.0.0.1:1", "k", 1));
        }

        public Task StopServerAsync(string modelId, CancellationToken ct = default) => Task.CompletedTask;

        public bool IsServerRunning(string modelId) => false;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
