using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Vision;

/// <summary>
/// The local vision path (§6.3: vision ALWAYS runs through a local llama-server —
/// VisionPsy2 behind the ModelManager, §6.6). One OpenAI-compatible call per request:
/// <c>POST {endpoint}/v1/chat/completions</c> with an OpenAI content-parts array
/// (text prompt + base64 data-URL image — the Phase-0 spike measured exactly this
/// shape: <c>file://</c> URLs are rejected by llama.cpp, data URLs work),
/// <c>temperature 0</c>, <c>response_format json_object</c> for classification.
///
/// Lifecycle: the model server is spawned lazily on the FIRST call via
/// <see cref="IModelManager.EnsureServerAsync"/> (resident afterwards, §6.6/§8) — the
/// app runs fully on <see cref="MockVisionProvider"/> until vision is enabled (§13).
/// The per-run API key of the local server (§9) is attached per request from the
/// resolved endpoint and never persisted or logged.
///
/// HTTP layer is injectable (<see cref="HttpMessageHandler"/>), so the provider is
/// fully unit-testable without a live server (OpenAiCompatProvider pattern).
/// </summary>
public sealed class LocalVisionProvider : IVisionProvider
{
    /// <summary>Spike-measured generation budget for the JSON classification (§8: 1–4 s CPU inference).</summary>
    private const int ClassificationMaxTokens = 512;

    /// <summary>Text extraction can run longer than the JSON schema — still bounded.</summary>
    private const int ExtractionMaxTokens = 2048;

    private const int ErrorBodyLimit = 2000;

    private readonly VisionOptions _options;
    private readonly IModelManager _modelManager;
    private readonly HttpClient _http;
    private readonly ILogger _log;

    public LocalVisionProvider(
        VisionOptions options,
        IModelManager modelManager,
        HttpMessageHandler? handler = null,
        ILogger? logger = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _modelManager = modelManager ?? throw new ArgumentNullException(nameof(modelManager));
        _http = new HttpClient(handler ?? new SocketsHttpHandler(), disposeHandler: true);
        _http.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
        _log = logger ?? NullLogger.Instance;
    }

    /// <summary>True when chat images are answered by this provider (<c>vision:useLocalVisionOnly</c>).
    /// Background-only mode (<c>vision:backgroundEnabled</c> without useLocalVisionOnly) is false:
    /// worklog/idle classify locally, chat images ride to the LLM provider instead.</summary>
    public bool HandlesChatImages => _options.UseLocalVisionOnly;

    /// <summary>Configured → available. The server itself spawns lazily on first use.</summary>
    public bool IsAvailable => true;

    public async Task<VisionClassification> ClassifyAsync(ImageInput image, CancellationToken ct = default)
    {
        var prepared = ImagePreprocessor.Prepare(image, _options.MaxLongEdge);
        var endpoint = await EnsureEndpointAsync(ct).ConfigureAwait(false);

        var content = await PostAsync(
            endpoint,
            prepared,
            VisionPrompts.ClassificationPrompt,
            jsonMode: true,
            ClassificationMaxTokens,
            ct).ConfigureAwait(false);

        var classification = VisionResponseParser.ParseClassification(content);
        _log.LogInformation("Vision classification: activity={Activity} confidence={Confidence}",
            classification.Activity, classification.Confidence);
        return classification;
    }

    public async Task<string> ExtractTextAsync(ImageInput image, CancellationToken ct = default)
    {
        var prepared = ImagePreprocessor.Prepare(image, _options.MaxLongEdge);
        var endpoint = await EnsureEndpointAsync(ct).ConfigureAwait(false);

        var content = await PostAsync(
            endpoint,
            prepared,
            VisionPrompts.ExtractionPrompt,
            jsonMode: false,
            ExtractionMaxTokens,
            ct).ConfigureAwait(false);

        return VisionResponseParser.ParseExtraction(content);
    }

    // -- internals -------------------------------------------------------------------

    private async Task<LocalModelEndpoint> EnsureEndpointAsync(CancellationToken ct)
    {
        LocalModelEndpoint endpoint;
        try
        {
            endpoint = await _modelManager.EnsureServerAsync(_options.ModelId, ct: ct).ConfigureAwait(false);
        }
        catch (ModelNotFoundException ex)
        {
            throw new VisionException(
                $"vision model '{_options.ModelId}' is not in the model catalog — set vision:modelId to one of: " +
                $"{string.Join(", ", _modelManager.KnownModelIds)}", ex);
        }

        // §9 defense in depth: the ModelManager only ever binds loopback, but a
        // misconfigured endpoint must never receive screenshot bytes.
        if (!IsLoopback(endpoint.BaseUrl))
            throw new VisionException($"vision endpoint must be loopback-only, got '{endpoint.BaseUrl}'");

        return endpoint;
    }

    private async Task<string> PostAsync(
        LocalModelEndpoint endpoint,
        PreparedImage image,
        string prompt,
        bool jsonMode,
        int maxTokens,
        CancellationToken ct)
    {
        var url = endpoint.BaseUrl.TrimEnd('/') + "/v1/chat/completions";

        var body = new JsonObject
        {
            ["model"] = _options.ModelId,
            ["stream"] = false,
            ["temperature"] = 0,
            ["max_tokens"] = maxTokens,
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "text", ["text"] = prompt },
                        new JsonObject
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new JsonObject
                            {
                                ["url"] = $"data:{image.MimeType};base64,{Convert.ToBase64String(image.Bytes)}",
                            },
                        },
                    },
                },
            },
        };
        if (jsonMode)
            body["response_format"] = new JsonObject { ["type"] = "json_object" };

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        // Per-run API key of the local server — in memory only, per request (§9).
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {endpoint.ApiKey}");

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string snippet;
            try { snippet = Truncate(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)); }
            catch { snippet = "<unreadable>"; }
            throw new VisionException($"vision endpoint returned {(int)response.StatusCode}: {snippet}");
        }

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new VisionException($"vision endpoint returned malformed JSON: {ex.Message}", ex);
        }

        var content = root?["choices"]?[0]?["message"]?["content"];
        if (content is not JsonValue contentValue || !contentValue.TryGetValue<string>(out var text))
            throw new VisionException("vision endpoint returned no message content");

        return text;
    }

    private static bool IsLoopback(string baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) &&
        (uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("::1", StringComparison.OrdinalIgnoreCase));

    private static string Truncate(string s) =>
        s.Length <= ErrorBodyLimit ? s : string.Concat(s.AsSpan(0, ErrorBodyLimit), "…");
}
