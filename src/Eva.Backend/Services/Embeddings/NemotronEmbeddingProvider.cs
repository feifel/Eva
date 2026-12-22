using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Embeddings;

/// <summary>
/// The REAL §6.7 embedding provider: Nemotron-3-Embed-1B (Q4_K_M) behind a DEDICATED
/// llama-server process (§6.6 "Dedicated embedding runtime" — the manifest carries
/// <c>EmbeddingOnly</c> → spawn gets <c>--embedding</c>, and a 2048-token context).
/// Spawned through the shared ModelManager: lazy on first use, health-gated,
/// 127.0.0.1-only, dynamic port, per-run API key via a 0600 key file (never argv — §9),
/// CPU-only <c>-ngl 0</c> on the Linux dev box (§8 — the GPU belongs to Strata, which
/// Eva never touches). Crash → restart on next use; graceful stop on host shutdown.
///
/// HTTP: <c>POST {endpoint}/v1/embeddings</c> with the OpenAI shape
/// <c>{"model": …, "input": [text]}</c> (verified against the pinned b13558-era
/// llama-server in the Phase-6 real-model run). The provider OWNS the §6.7 prefixes —
/// it prepends <c>query: </c>/<c>passage: </c> per <see cref="EmbeddingKind"/>; callers
/// pass raw text (exactly one place applies prefixes, and both providers agree).
///
/// Defenses: returned dimension must equal the contract (2048) or the call fails
/// honestly; a non-normalized vector is renormalized (logged) so downstream cosine stays
/// correct; every failure is an <see cref="EmbeddingException"/> — never a crash.
/// </summary>
public sealed class NemotronEmbeddingProvider : IEmbeddingProvider
{
    /// <summary>The §6.7 prefix pair — applied HERE (the provider owns the prefix;
    /// callers pass raw text — exactly one place, §6.7).</summary>
    public const string QueryPrefix = "query: ";
    public const string PassagePrefix = "passage: ";

    private const int ErrorBodyLimit = 2000;

    private readonly EmbeddingOptions _options;
    private readonly IModelManager _modelManager;
    private readonly HttpClient _http;
    private readonly ILogger _log;

    public NemotronEmbeddingProvider(
        EmbeddingOptions options,
        IModelManager modelManager,
        HttpMessageHandler? handler = null,
        ILogger? logger = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _modelManager = modelManager ?? throw new ArgumentNullException(nameof(modelManager));
        // AllowAutoRedirect = false (§9 hardening, review nit): a 3xx from the
        // loopback server must never forward the embed body to another host.
        _http = new HttpClient(
            handler ?? new SocketsHttpHandler { AllowAutoRedirect = false },
            disposeHandler: true);
        _http.Timeout = TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds));
        _log = logger ?? NullLogger.Instance;
        Info = new EmbeddingProviderInfo(
            _options.ModelId,
            ModelCatalog.NemotronEmbed1BRevision,
            EmbeddingVectors.ContractDimensions,
            ModelCatalog.NemotronEmbed1BGgufSha256);
    }

    /// <summary>
    /// The §6.7 fixed identity: the model id (config-selectable — defaults to the
    /// catalog id; a manifest-dir override changes the ModelId component, which is
    /// enough for invalidation), the PINNED repository revision, the contract dimensions
    /// and the GGUF SHA-256. Revision/dims/SHA are the §6.7 contract constants of the
    /// supported model.
    /// </summary>
    public EmbeddingProviderInfo Info { get; }

    public async Task<EmbeddingResult> EmbedAsync(EmbeddingRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Text))
            throw new EmbeddingException("embedding input text must not be empty");

        var endpoint = await EnsureEndpointAsync(ct).ConfigureAwait(false);
        var prefixed = PrefixFor(request.Kind) + request.Text;
        var vector = await PostEmbeddingAsync(endpoint, prefixed, ct).ConfigureAwait(false);

        if (vector.Length != Info.Dimensions)
            throw new EmbeddingException(
                $"embedding dimension mismatch — expected {Info.Dimensions}, got {vector.Length} " +
                $"(model '{Info.ModelId}' at revision '{Info.Revision}')");

        // §6.7: vectors are L2-normalized. llama-server's default --embd-normalize 2
        // already does this; the check is the defensive net (a server configured
        // differently must never poison the index with non-normalized vectors).
        if (!EmbeddingVectors.IsNormalized(vector))
        {
            _log.LogWarning(
                "embedding endpoint returned a non-normalized vector (‖v‖₂={Norm:F6}) — renormalizing defensively",
                EmbeddingVectors.Norm(vector));
            vector = EmbeddingVectors.Normalize(vector);
        }

        return new EmbeddingResult(vector, Info.ModelId);
    }

    /// <summary>The §6.7 prefix for one kind — the ONE place prefixes are decided.</summary>
    public static string PrefixFor(EmbeddingKind kind) =>
        kind == EmbeddingKind.Query ? QueryPrefix : PassagePrefix;

    // -- internals -----------------------------------------------------------------------------

    private async Task<LocalModelEndpoint> EnsureEndpointAsync(CancellationToken ct)
    {
        LocalModelEndpoint endpoint;
        try
        {
            endpoint = await _modelManager
                .EnsureServerAsync(Info.ModelId, ct: ct)
                .ConfigureAwait(false);
        }
        catch (ModelNotFoundException ex)
        {
            throw new EmbeddingException(
                $"embedding model '{Info.ModelId}' is not in the model catalog — known models: " +
                $"{string.Join(", ", _modelManager.KnownModelIds)}", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Server down / spawn failed / download broken — an honest failure, never a
            // crash (the write path degrades to 'none'/0, the rebuild pass retries).
            throw new EmbeddingException($"embedding server unavailable: {ex.Message}", ex);
        }

        // §9 defense in depth: the ModelManager only ever binds loopback, but a
        // misconfigured endpoint must never receive wiki document text.
        if (!IsLoopback(endpoint.BaseUrl))
            throw new EmbeddingException($"embedding endpoint must be loopback-only, got '{endpoint.BaseUrl}'");

        return endpoint;
    }

    private async Task<float[]> PostEmbeddingAsync(LocalModelEndpoint endpoint, string text, CancellationToken ct)
    {
        var url = endpoint.BaseUrl.TrimEnd('/') + "/v1/embeddings";

        var body = new JsonObject
        {
            ["model"] = Info.ModelId,
            ["input"] = new JsonArray { text },
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        // Per-run API key of the local server — in memory only, per request (§9).
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {endpoint.ApiKey}");

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string snippet;
            try { snippet = Truncate(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)); }
            catch { snippet = "<unreadable>"; }
            throw new EmbeddingException($"embedding endpoint returned {(int)response.StatusCode}: {snippet}");
        }

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new EmbeddingException($"embedding endpoint returned malformed JSON: {ex.Message}", ex);
        }

        var data = root?["data"] as JsonArray;
        if (data is null || data.Count == 0)
            throw new EmbeddingException("embedding endpoint returned no data items");

        var embedding = data[0]?["embedding"] as JsonArray;
        if (embedding is null)
            throw new EmbeddingException("embedding endpoint returned no embedding vector");

        var vector = new float[embedding.Count];
        for (var i = 0; i < embedding.Count; i++)
        {
            if (embedding[i] is not JsonValue value || !value.TryGetValue<double>(out var d) ||
                double.IsNaN(d) || double.IsInfinity(d))
                throw new EmbeddingException($"embedding vector contains a non-finite value at index {i}");
            vector[i] = (float)d;
        }
        return vector;
    }

    private static bool IsLoopback(string baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) &&
        (uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("::1", StringComparison.OrdinalIgnoreCase));

    private static string Truncate(string s) =>
        s.Length <= ErrorBodyLimit ? s : string.Concat(s.AsSpan(0, ErrorBodyLimit), "…");
}
