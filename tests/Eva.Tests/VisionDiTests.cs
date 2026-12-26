using Eva.Backend.Abstractions;
using Eva.Backend.Services.Models;
using Eva.Backend.Services.Vision;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Eva.Tests;

/// <summary>
/// Vision DI/config resolution (§13 MockProvider discipline): the app must resolve a
/// working <see cref="IVisionProvider"/> with ZERO models — default config yields the
/// non-available <see cref="MockVisionProvider"/> (nothing ever spawns),
/// `vision:useLocalVisionOnly` yields the lazy <see cref="LocalVisionProvider"/> through
/// the same factory call Program.cs makes, the legacy `vision:enabled` key still works
/// as a fallback, and <see cref="VisionOptions.Bind"/> parses every config key.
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
            ["vision:useLocalVisionOnly"] = "true",
            ["vision:modelId"] = "  custom-vlm  ",
            ["vision:maxLongEdge"] = "512",
            ["vision:timeoutSeconds"] = "42",
            ["vision:minConfidence"] = "0.35",
        }).Build();

        var options = VisionOptions.Bind(configuration);

        Assert.True(options.UseLocalVisionOnly);
        Assert.Equal("custom-vlm", options.ModelId);
        Assert.Equal(512, options.MaxLongEdge);
        Assert.Equal(42, options.TimeoutSeconds);
        Assert.Equal(0.35, options.MinConfidence);
    }

    [Fact]
    public void VisionOptionsBind_EmptySection_ProductDefaults()
    {
        var options = VisionOptions.Bind(new ConfigurationBuilder().Build());

        Assert.False(options.UseLocalVisionOnly); // §13: zero models unless explicitly configured
        Assert.Equal(ModelCatalog.VisionPsy2_850MId, options.ModelId);
        Assert.Equal(VisionOptions.DefaultMaxLongEdge, options.MaxLongEdge);
        Assert.Equal(0, options.MaxLongEdge); // native: screenshots are never downscaled (§16)
        Assert.Equal(VisionOptions.DefaultTimeoutSeconds, options.TimeoutSeconds);
        Assert.False(options.BackgroundEnabled); // background-only vision stays off by default
    }

    [Fact]
    public void VisionOptionsBind_ParsesBackgroundEnabled()
    {
        var options = VisionOptions.Bind(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["vision:backgroundEnabled"] = "true" }).Build());

        Assert.True(options.BackgroundEnabled);
        Assert.False(options.UseLocalVisionOnly); // chat images still go to the configured LLM
    }

    [Fact]
    public void VisionOptionsBind_LegacyEnabledKey_StillWorks_AsFallback()
    {
        // 2026-12-26 rename: `vision:enabled` → `vision:useLocalVisionOnly`. An old
        // config.json must keep working; the new key wins when both are present.
        var legacy = VisionOptions.Bind(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["vision:enabled"] = "true" }).Build());
        Assert.True(legacy.UseLocalVisionOnly);

        var both = VisionOptions.Bind(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["vision:enabled"] = "true",
                ["vision:useLocalVisionOnly"] = "false",
            }).Build());
        Assert.False(both.UseLocalVisionOnly);
    }

    [Fact]
    public void VisionOptionsBind_NativeEdge_SurvivesZerosAndNegatives()
    {
        // maxLongEdge 0 = native (the default); negatives fall back to native instead
        // of crashing the pipeline.
        var zero = VisionOptions.Bind(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["vision:maxLongEdge"] = "0" }).Build());
        Assert.Equal(0, zero.MaxLongEdge);

        var negative = VisionOptions.Bind(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["vision:maxLongEdge"] = "-1" }).Build());
        Assert.Equal(0, negative.MaxLongEdge);
    }

    [Fact]
    public void VisionOptionsBind_ClampsAndIgnoresGarbage()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["vision:maxLongEdge"] = "999999",   // clamped to MaxMaxLongEdge
            ["vision:timeoutSeconds"] = "-5",    // ignored (must be > 0)
            ["vision:minConfidence"] = "2",      // ignored (must be in [0,1])
            ["vision:useLocalVisionOnly"] = "maybe", // ignored (unparseable)
        }).Build();

        var options = VisionOptions.Bind(configuration);

        Assert.Equal(VisionOptions.MaxMaxLongEdge, options.MaxLongEdge);
        Assert.Equal(VisionOptions.DefaultTimeoutSeconds, options.TimeoutSeconds);
        Assert.Equal(0, options.MinConfidence);
        Assert.False(options.UseLocalVisionOnly);
    }

    [Fact]
    public void Factory_Disabled_MockUnavailable_Enabled_LazyLocal()
    {
        var manager = new IdleModelManager();

        var disabled = VisionProviderFactory.Create(new VisionOptions { UseLocalVisionOnly = false }, manager);
        var disabledMock = Assert.IsType<MockVisionProvider>(disabled);
        Assert.False(disabledMock.IsAvailable);

        var enabled = VisionProviderFactory.Create(new VisionOptions { UseLocalVisionOnly = true }, manager);
        Assert.IsType<LocalVisionProvider>(enabled);
        Assert.True(enabled.IsAvailable);
        Assert.True(enabled.HandlesChatImages); // chat images answered by the local VLM
        Assert.Equal(0, manager.EnsureCalls); // lazy: the factory never spawns (§6.6/§13)
    }

    [Fact]
    public void Factory_BackgroundOnly_IsLocalAvailable_ButDoesNotHandleChatImages()
    {
        var manager = new IdleModelManager();

        var background = VisionProviderFactory.Create(
            new VisionOptions { UseLocalVisionOnly = false, BackgroundEnabled = true }, manager);

        var local = Assert.IsType<LocalVisionProvider>(background);
        Assert.True(local.IsAvailable);           // worklog stage-1 + idle capture classify locally
        Assert.False(local.HandlesChatImages);    // chat images ride to the vision-capable LLM
        Assert.Equal(0, manager.EnsureCalls);     // still lazy (§6.6/§13)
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
