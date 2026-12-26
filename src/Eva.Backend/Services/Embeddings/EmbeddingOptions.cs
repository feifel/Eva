using Eva.Backend.Services.Models;
using Microsoft.Extensions.Configuration;

namespace Eva.Backend.Services.Embeddings;

/// <summary>Raised when an embedding call fails (server down, malformed response,
/// dimension mismatch, timeout). Callers that must never fail a user mutation
/// (the write path) catch it and degrade honestly — §6.7/§13.</summary>
public sealed class EmbeddingException(string message, Exception? inner = null)
    : Exception(message, inner);

/// <summary>
/// Wiki embedding configuration (§6.9 layering: appsettings defaults &lt; user
/// config.json &lt; env <c>wiki__embeddings__*</c>). DEFAULT OFF — matches the
/// <c>vision:useLocalVisionOnly=false</c> precedent (§13: the app runs without models; the
/// production default is decided in Phase 7).
/// </summary>
public sealed record EmbeddingOptions
{
    /// <summary>Master switch (<c>wiki:embeddings:enabled</c>). False → the provider
    /// factory returns null, no rebuild pass runs, search stays <c>searchMode:"fts"</c>.</summary>
    public bool Enabled { get; init; }

    /// <summary>Provider selection (<c>wiki:embeddings:provider</c>): "mock" (default —
    /// deterministic vectors, no model) or "nemotron" (the §6.7 real model via a
    /// dedicated llama-server).</summary>
    public string Provider { get; init; } = "mock";

    /// <summary>Model id for the nemotron provider (catalog id; §6.7 contract).</summary>
    public string ModelId { get; init; } = ModelCatalog.NemotronEmbed1BId;

    /// <summary>
    /// Truncation rule of the §6.7 document string (title+tags+body): first
    /// <c>maxDocumentChars</c> characters. The embedding server runs <c>-c 2048</c>;
    /// 4000 chars ≈ ≤ ~1500 tokens for Latin-script text (worst-case scripts can
    /// overflow — documented limitation, the server-side behavior is verified in the
    /// Phase-6 real-model run).
    /// </summary>
    public int MaxDocumentChars { get; init; } = 4000;

    /// <summary>
    /// Bound of the embed call on the USER-MUTATION path (create/edit/approve) — the
    /// Phase-5 bounded-inline-LLM pattern: a user mutation never waits longer than this;
    /// on timeout the mutation stays green, the vector stays unset ('none'/0) and the
    /// rebuild pass retries.
    /// </summary>
    public int WriteTimeoutSeconds { get; init; } = 15;

    /// <summary>Transport bound of the nemotron provider's HTTP call (and of the
    /// rebuild pass's per-entry embed — no tighter wrapper there).</summary>
    public int TimeoutSeconds { get; init; } = 60;

    /// <summary>Rebuild pass period (<c>wiki:embeddings:tickSeconds</c>).</summary>
    public int TickSeconds { get; init; } = 60;

    /// <summary>Initial delay before the first rebuild tick — never competes with
    /// startup reconciliation/rebuild for the write lock.</summary>
    public int StartDelaySeconds { get; init; } = 10;

    /// <summary>Bounded batch per rebuild tick (keeps a pass short; the next tick
    /// continues where the previous stopped).</summary>
    public int MaxEntriesPerTick { get; init; } = 50;

    public static EmbeddingOptions Bind(IConfiguration configuration)
    {
        var options = new EmbeddingOptions();
        var section = configuration.GetSection("wiki:embeddings");

        if (bool.TryParse(section["enabled"], out var enabled))
            options = options with { Enabled = enabled };

        var provider = section["provider"]?.Trim().ToLowerInvariant();
        if (provider is "mock" or "nemotron")
            options = options with { Provider = provider };

        var modelId = section["modelId"]?.Trim();
        if (!string.IsNullOrEmpty(modelId))
            options = options with { ModelId = modelId };

        if (int.TryParse(section["maxDocumentChars"], out var maxDocChars) && maxDocChars > 0)
            options = options with { MaxDocumentChars = maxDocChars };

        if (int.TryParse(section["writeTimeoutSeconds"], out var writeTimeout) && writeTimeout > 0)
            options = options with { WriteTimeoutSeconds = writeTimeout };

        if (int.TryParse(section["timeoutSeconds"], out var timeout) && timeout > 0)
            options = options with { TimeoutSeconds = timeout };

        if (int.TryParse(section["tickSeconds"], out var tick) && tick > 0)
            options = options with { TickSeconds = tick };

        if (int.TryParse(section["startDelaySeconds"], out var startDelay) && startDelay >= 0)
            options = options with { StartDelaySeconds = startDelay };

        if (int.TryParse(section["maxEntriesPerTick"], out var batch) && batch > 0)
            options = options with { MaxEntriesPerTick = batch };

        return options;
    }
}
