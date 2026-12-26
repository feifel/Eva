using Eva.Backend.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Vision;

/// <summary>
/// Config-driven vision provider selection (§6.3 / §13 discipline):
/// <c>vision:useLocalVisionOnly</c> (legacy key: <c>vision:enabled</c>) false (the
/// default) → <see cref="MockVisionProvider"/> with <c>IsAvailable=false</c> — the app
/// runs with zero models and nothing ever spawns; chat images then ride to the
/// configured LLM provider instead. When true, <see cref="LocalVisionProvider"/>
/// answers EVERY chat image locally over the ModelManager's local llama-server (the
/// LLM provider never sees them; lazy spawn on first use, resident afterwards, §6.6).
/// </summary>
public static class VisionProviderFactory
{
    public static IVisionProvider Create(
        VisionOptions options,
        IModelManager modelManager,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(modelManager);

        var log = logger ?? NullLogger.Instance;

        if (!options.UseLocalVisionOnly && !options.BackgroundEnabled)
        {
            log.LogInformation("Vision provider: mock (vision disabled — no model server will spawn, §13)");
            return new MockVisionProvider(available: false);
        }

        if (!options.UseLocalVisionOnly)
        {
            log.LogInformation(
                "Vision provider: local → model '{ModelId}' for BACKGROUND classification only " +
                "(chat images ride to the configured LLM provider, vision:backgroundEnabled)",
                options.ModelId);
            return new LocalVisionProvider(options, modelManager, options.HttpHandler, log);
        }

        log.LogInformation("Vision provider: local → model '{ModelId}' (lazy spawn on first use, §6.6)",
            options.ModelId);
        return new LocalVisionProvider(options, modelManager, options.HttpHandler, log);
    }
}
