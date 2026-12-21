using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eva.Backend.Abstractions;

namespace Eva.Backend.Services.Llm;

/// <summary>
/// Configuration for <see cref="OpenAiCompatProvider"/> — any OpenAI-compatible
/// `/v1` endpoint (llama-server, Azure OpenAI, OpenRouter; §6.3). Read from the
/// `llm:openaiCompat:*` config section; the API key comes from configuration or an
/// environment variable (never plaintext in the repo, §9).
/// </summary>
public sealed record OpenAiCompatOptions(
    string BaseUrl,
    string? ApiKey = null,
    string Model = "default",
    double? Temperature = null,
    int? MaxTokens = null,
    TimeSpan? Timeout = null);

/// <summary>Raised when the endpoint answers with a non-success status.</summary>
public sealed class OpenAiCompatException(int statusCode, string body)
    : Exception($"OpenAI-compatible endpoint returned {(int)statusCode}: {body}")
{
    public int StatusCode { get; } = statusCode;
    public string Body { get; } = body;
}

/// <summary>
/// Chat completions against any OpenAI-compatible endpoint (§6.3), including SSE
/// streaming. The HTTP layer is injectable (<see cref="HttpMessageHandler"/>), so the
/// provider is fully unit-testable without a live server — dev/E2E runs stay on
/// <see cref="MockLlmProvider"/> (§13: no second local model server on the dev box).
///
/// Request/response shape: POST {BaseUrl}/chat/completions with
/// {"model", "messages", "stream", ...}; streaming answers arrive as SSE `data: {...}`
/// frames with `choices[0].delta.content`, terminated by `data: [DONE]`.
/// </summary>
public sealed class OpenAiCompatProvider : ILlmProvider
{
    private const int ErrorBodyLimit = 2000;

    private readonly OpenAiCompatOptions _options;
    private readonly HttpClient _http;

    public OpenAiCompatProvider(OpenAiCompatOptions options, HttpMessageHandler? handler = null)
    {
        if (string.IsNullOrWhiteSpace(options.BaseUrl))
            throw new ArgumentException("OpenAiCompatOptions.BaseUrl is required", nameof(options));
        if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("OpenAiCompatOptions.BaseUrl must be an absolute http(s) URL", nameof(options));

        _options = options;
        _http = new HttpClient(handler ?? new SocketsHttpHandler(), disposeHandler: true);
        if (options.Timeout is { } timeout)
            _http.Timeout = timeout;
        if (!string.IsNullOrEmpty(options.ApiKey))
            _http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", $"Bearer {options.ApiKey}");

        Info = BuildInfo();
    }

    public LlmProviderInfo Info { get; }

    private LlmProviderInfo BuildInfo()
    {
        var isLocal = Uri.TryCreate(_options.BaseUrl, UriKind.Absolute, out var uri) &&
                      (uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                       uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                       uri.Host.Equals("::1", StringComparison.OrdinalIgnoreCase));

        return new LlmProviderInfo(
            Id: "openai-compat",
            DisplayName: "OpenAI-compatible",
            Models: [string.IsNullOrWhiteSpace(_options.Model) ? "default" : _options.Model],
            SupportsStreaming: true,
            SupportsVision: true, // llama-server vision path (§6.3) — images ride as data URLs
            IsLocal: isLocal);
    }

    public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default) =>
        RunCompleteAsync(request, ct);

    public async IAsyncEnumerable<LlmChunk> StreamAsync(
        LlmRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var body = BuildRequestBody(request, stream: true);
        using var response = await PostAsync(body, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        string? finishReason = null;
        var sawDone = false;

        while (true)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw; // cancellation propagates — the caller (SSE endpoint) owns the semantics
            }

            if (line is null)
                break; // stream ended without [DONE] — treat as complete

            line = line.Trim();
            if (line.Length == 0 || line.StartsWith(':')) // blank line / SSE comment
                continue;
            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;

            var payload = line["data:".Length..].Trim();
            if (payload == "[DONE]")
            {
                sawDone = true;
                break;
            }

            JsonNode? node;
            try { node = JsonNode.Parse(payload); }
            catch (JsonException) { continue; } // tolerate malformed keep-alive frames

            var choice = node?["choices"] as JsonArray;
            if (choice is null || choice.Count == 0)
                continue;

            var delta = choice[0]?["delta"] as JsonNode;
            // `delta.content` is normally a string; some providers stream it as a
            // content-parts ARRAY. Anything non-string is skipped (not an error) so one
            // exotic frame can't kill the whole turn.
            string? text = null;
            if (delta?["content"] is JsonValue contentValue &&
                contentValue.TryGetValue<string>(out var contentText))
            {
                text = contentText;
            }
            var reason = choice[0]?["finish_reason"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(reason))
                finishReason = reason;

            if (text is not null)
                yield return new LlmChunk(text, IsFinal: false);
        }

        // Terminal frame: downstream (ChatService) persists the assembled answer once.
        yield return new LlmChunk(null, IsFinal: true, FinishReason: finishReason ?? (sawDone ? "stop" : null));
    }

    // -- internals -----------------------------------------------------------------

    private async Task<LlmResponse> RunCompleteAsync(LlmRequest request, CancellationToken ct)
    {
        var body = BuildRequestBody(request, stream: false);
        using var response = await PostAsync(body, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        JsonNode? root;
        try { root = JsonNode.Parse(json); }
        catch (JsonException ex)
        {
            throw new OpenAiCompatException((int)response.StatusCode, $"malformed JSON: {ex.Message}");
        }
        if (root is null)
            throw new OpenAiCompatException((int)response.StatusCode, "empty body");

        var text = root["choices"]?[0]?["message"]?["content"]?.GetValue<string>() ?? string.Empty;
        var finish = root["choices"]?[0]?["finish_reason"]?.GetValue<string>();
        var model = root["model"]?.GetValue<string>() ?? _options.Model;

        return new LlmResponse(
            Text: text,
            ProviderId: Info.Id,
            ModelId: model,
            FinishReason: finish ?? "stop",
            CreatedAt: DateTimeOffset.UtcNow);
    }

    private async Task<HttpResponseMessage> PostAsync(string body, CancellationToken ct)
    {
        var url = _options.BaseUrl.TrimEnd('/') + "/chat/completions";
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Throws <see cref="OpenAiCompatException"/> carrying the (truncated) error body on a
    /// non-success status. Fully async — no sync-over-async on the caller's thread.
    /// </summary>
    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;

        string snippet;
        try { snippet = Truncate(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)); }
        catch { snippet = "<unreadable>"; }
        throw new OpenAiCompatException((int)response.StatusCode, snippet);
    }

    private string BuildRequestBody(LlmRequest request, bool stream)
    {
        var root = new JsonObject
        {
            ["model"] = string.IsNullOrWhiteSpace(_options.Model) ? "default" : _options.Model,
            ["stream"] = stream,
        };

        if ((request.Temperature ?? _options.Temperature) is { } temperature)
            root["temperature"] = temperature;
        if ((request.MaxTokens ?? _options.MaxTokens) is { } maxTokens)
            root["max_tokens"] = maxTokens;

        var lastUser = request.Messages.LastOrDefault(m => m.Role == "user");
        var messages = new JsonArray();
        foreach (var message in request.Messages)
        {
            var entry = new JsonObject { ["role"] = message.Role };
            var hasImages = ReferenceEquals(message, lastUser) &&
                            request.Attachments is { Count: > 0 } &&
                            request.Attachments.Any(a => a.ImageBytes is { Length: > 0 });
            entry["content"] = hasImages
                ? BuildContentParts(message.Content, request.Attachments!)
                : (JsonNode?)message.Content;
            messages.Add(entry);
        }
        root["messages"] = messages;

        return root.ToJsonString();
    }

    /// <summary>OpenAI content-parts array: text part + one `image_url` part per image.</summary>
    private static JsonArray BuildContentParts(string text, IReadOnlyList<LlmAttachment> attachments)
    {
        var parts = new JsonArray();
        if (!string.IsNullOrEmpty(text))
        {
            parts.Add(new JsonObject { ["type"] = "text", ["text"] = text });
        }

        foreach (var attachment in attachments)
        {
            if (attachment.ImageBytes is not { Length: > 0 } bytes)
                continue;
            var mime = string.IsNullOrEmpty(attachment.MimeType) ? "image/png" : attachment.MimeType;
            parts.Add(new JsonObject
            {
                ["type"] = "image_url",
                ["image_url"] = new JsonObject
                {
                    ["url"] = $"data:{mime};base64,{Convert.ToBase64String(bytes)}",
                },
            });
        }
        return parts;
    }

    private static string Truncate(string s) =>
        s.Length <= ErrorBodyLimit ? s : string.Concat(s.AsSpan(0, ErrorBodyLimit), "…");
}
