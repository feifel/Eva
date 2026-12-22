using Eva.Backend.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Embeddings;

/// <summary>
/// Config-driven embedding provider selection (§6.7 / §13 discipline):
/// <c>wiki:embeddings:enabled</c> false (the default) → <c>null</c> — no provider, no
/// rebuild pass, search stays <c>searchMode:"fts"</c> and NOTHING ever spawns. Enabled →
/// <see cref="MockEmbeddingProvider"/> (default — deterministic vectors, no model) or
/// <see cref="NemotronEmbeddingProvider"/> (the §6.7 real model over a dedicated
/// llama-server, lazy spawn on first use, §6.6).
/// </summary>
public static class EmbeddingProviderFactory
{
    /// <summary>Creates the selected provider, or <c>null</c> when embeddings are
    /// disabled (the caller must treat null as "inert" — no embed legs anywhere).</summary>
    public static IEmbeddingProvider? Create(
        EmbeddingOptions options,
        IModelManager? modelManager = null,
        HttpMessageHandler? handler = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var log = logger ?? NullLogger.Instance;

        if (!options.Enabled)
        {
            log.LogInformation("Wiki embeddings: disabled — search stays FTS-only, no model will spawn (§13)");
            return null;
        }

        if (options.Provider.Equals("nemotron", StringComparison.OrdinalIgnoreCase))
        {
            ArgumentNullException.ThrowIfNull(modelManager);
            log.LogInformation(
                "Wiki embeddings: nemotron → model '{ModelId}' (dedicated llama-server, lazy spawn on first use, §6.6/§6.7)",
                options.ModelId);
            return new NemotronEmbeddingProvider(options, modelManager, handler, log);
        }

        log.LogInformation("Wiki embeddings: mock provider (deterministic 2048D vectors — no models required, §13)");
        return new MockEmbeddingProvider(log);
    }
}
