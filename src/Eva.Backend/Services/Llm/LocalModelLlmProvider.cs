using Eva.Backend.Abstractions;
using Eva.Backend.Services.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Llm;

/// <summary>
/// Configuration for the local-model LLM provider — the <c>llm:localModel</c> section
/// of config.json. Selected with <c>llm:provider=local-model</c>: the chat LLM runs as
/// a model served by the ModelManager's own llama-server (§6.6), endpoint + per-run API
/// key resolved per request. All keys optional:
/// <list type="bullet">
///   <item><c>llm:localModel:modelId</c> — catalog id (default
///     <see cref="ModelCatalog.Gemma4E4BItId"/>).</item>
///   <item><c>llm:localModel:temperature</c> / <c>maxTokens</c> / <c>topP</c> /
///     <c>topK</c> — sampling forwarded on requests when set (request-level values
///     win; Gemma 4 E4B-it model card: temperature=1.0, top_p=0.95, top_k=64).</item>
///   <item><c>llm:localModel:timeoutSeconds</c> — per-request HTTP timeout (default
///     300 s: first call materializes + spawns the model; inference runs locally).</item>
///   <item><c>llm:localModel:enableThinking</c> — forwarded as
///     <c>chat_template_kwargs.enable_thinking</c> (default false: Gemma 4 otherwise
///     emits its answer only after hidden reasoning tokens in
///     <c>reasoning_content</c>, which Eva does not display).</item>
/// </list>
/// </summary>
public sealed record LocalModelLlmOptions
{
    public const double DefaultTimeoutSeconds = 300;

    public string ModelId { get; init; } = ModelCatalog.Gemma4E4BItId;
    public double? Temperature { get; init; }
    public int? MaxTokens { get; init; }
    public double? TopP { get; init; }
    public int? TopK { get; init; }
    public bool EnableThinking { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(DefaultTimeoutSeconds);

    public static LocalModelLlmOptions Bind(IConfiguration configuration)
    {
        var options = new LocalModelLlmOptions();
        var section = configuration.GetSection("llm:localModel");

        var modelId = section["modelId"];
        if (!string.IsNullOrWhiteSpace(modelId))
            options = options with { ModelId = modelId.Trim() };

        if (double.TryParse(section["temperature"],
                System.Globalization.CultureInfo.InvariantCulture, out var temperature))
            options = options with { Temperature = temperature };

        if (int.TryParse(section["maxTokens"], out var maxTokens) && maxTokens > 0)
            options = options with { MaxTokens = maxTokens };

        if (double.TryParse(section["topP"],
                System.Globalization.CultureInfo.InvariantCulture, out var topP) && topP > 0 && topP <= 1)
            options = options with { TopP = topP };

        if (int.TryParse(section["topK"], out var topK) && topK > 0)
            options = options with { TopK = topK };

        if (bool.TryParse(section["enableThinking"], out var enableThinking))
            options = options with { EnableThinking = enableThinking };

        if (double.TryParse(section["timeoutSeconds"],
                System.Globalization.CultureInfo.InvariantCulture, out var timeoutSeconds) &&
            timeoutSeconds > 0)
            options = options with { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };

        return options;
    }
}

/// <summary>
/// Local chat LLM served by the ModelManager's own llama-server (§6.6): every request
/// resolves the current loopback endpoint + in-memory per-run API key from
/// <see cref="IModelManager"/> (lazy materialize/download + spawn on the first call,
/// resident afterwards), guards loopback-only (§9), and delegates the OpenAI-compatible
/// chat completion incl. SSE streaming and image content-parts to
/// <see cref="OpenAiCompatProvider"/>. Replaces the external openai-compat endpoint for
/// the Gemma 4 E4B-it local model.
/// </summary>
public sealed class LocalModelLlmProvider : ILlmProvider
{
    private readonly IModelManager _modelManager;
    private readonly string _modelId;
    private readonly OpenAiCompatProvider _inner;

    public LocalModelLlmProvider(
        IModelManager modelManager,
        LocalModelLlmOptions options,
        HttpMessageHandler? handler = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(modelManager);
        ArgumentNullException.ThrowIfNull(options);

        _modelManager = modelManager;
        _modelId = string.IsNullOrWhiteSpace(options.ModelId) ? ModelCatalog.Gemma4E4BItId : options.ModelId.Trim();
        var log = logger ?? NullLogger.Instance;
        log.LogInformation(
            "LLM provider: local-model → model '{ModelId}' (lazy spawn on first use, §6.6)", _modelId);

        _inner = OpenAiCompatProvider.CreateWithEndpointResolver(
            ResolveEndpointAsync,
            _modelId,
            providerId: ProviderId,
            displayName: "Local model (llama-server)",
            temperature: options.Temperature,
            maxTokens: options.MaxTokens,
            timeout: options.Timeout,
            topP: options.TopP,
            topK: options.TopK,
            enableThinking: options.EnableThinking,
            handler: handler);
    }

    public const string ProviderId = "local-model";

    public LlmProviderInfo Info => _inner.Info;

    public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default) =>
        _inner.CompleteAsync(request, ct);

    public IAsyncEnumerable<LlmChunk> StreamAsync(LlmRequest request, CancellationToken ct = default) =>
        _inner.StreamAsync(request, ct);

    private async Task<OpenAiCompatEndpoint> ResolveEndpointAsync(CancellationToken ct)
    {
        LocalModelEndpoint endpoint;
        try
        {
            endpoint = await _modelManager.EnsureServerAsync(_modelId, ct: ct).ConfigureAwait(false);
        }
        catch (ModelNotFoundException ex)
        {
            throw new InvalidOperationException(
                $"llm:localModel:modelId '{_modelId}' is not in the model catalog — set it to one of: " +
                $"{string.Join(", ", _modelManager.KnownModelIds)}", ex);
        }

        // §9 defense in depth: the ModelManager only ever binds loopback, but a
        // misconfigured endpoint must never receive chat content (incl. images).
        if (!IsLoopback(endpoint.BaseUrl))
            throw new InvalidOperationException($"local model endpoint must be loopback-only, got '{endpoint.BaseUrl}'");

        return new OpenAiCompatEndpoint(endpoint.BaseUrl, endpoint.ApiKey);
    }

    private static bool IsLoopback(string baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) &&
        (uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("::1", StringComparison.OrdinalIgnoreCase));
}
