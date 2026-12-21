using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Eva.Backend.Services.Voice;

/// <summary>STT result of the sidecar contract (§6.5): <c>{text, language, duration_s}</c>.</summary>
public sealed record TranscriptionResult(
    string Text,
    string Language,
    [property: JsonPropertyName("duration_s")] double DurationSeconds);

/// <summary>TTS result: the synthesized 24 kHz mono WAV plus the sidecar's response headers.</summary>
public sealed record SpeechResult(
    byte[] Wav,
    int SampleRateHz,
    string Voice,
    string Language);

/// <summary>
/// Raised when the sidecar answers with a non-success status. The sidecar's error
/// bodies are <c>{"error": {"message", "type"}}</c> (§6.5); the message is surfaced
/// so endpoints can map it to a clean 4xx/5xx without parsing JSON twice.
/// </summary>
public sealed class VoiceSidecarException : Exception
{
    public VoiceSidecarException(int statusCode, string message)
        : base($"voice sidecar returned {(int)statusCode}: {message}")
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}

/// <summary>
/// Typed HTTP client for the sidecar contract (§6.5):
/// <c>POST /v1/audio/transcriptions</c> (multipart), <c>POST /v1/audio/speech</c>
/// (JSON → audio/wav), <c>GET /health</c>, <c>GET /v1/models</c>.
///
/// The base URL is resolved per call through <paramref name="baseUrlResolver"/> —
/// in production that is <see cref="IVoiceSidecarHost.EnsureRunningAsync"/>, so the
/// sidecar lazy-starts on the first voice use and every call rides the current
/// dynamic port. The HTTP layer is injectable (OpenAiCompatProvider pattern), so
/// tests run against a stub handler with zero network (§13).
/// </summary>
public sealed class VoiceSidecarClient
{
    private readonly Func<CancellationToken, Task<Uri>> _baseUrlResolver;
    private readonly HttpClient _http;

    public VoiceSidecarClient(
        Func<CancellationToken, Task<Uri>> baseUrlResolver,
        HttpMessageHandler? handler = null,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(baseUrlResolver);
        _baseUrlResolver = baseUrlResolver;
        _http = new HttpClient(handler ?? new SocketsHttpHandler(), disposeHandler: true);
        _http.Timeout = timeout ?? TimeSpan.FromSeconds(600);
    }

    /// <summary>Convenience ctor for tests/fixed endpoints.</summary>
    public VoiceSidecarClient(Uri fixedBaseUrl, HttpMessageHandler? handler = null, TimeSpan? timeout = null)
        : this(_ => Task.FromResult(fixedBaseUrl), handler, timeout)
    {
    }

    /// <summary>POST /v1/audio/transcriptions — WAV in RAM, transcript out (§6.5).</summary>
    public async Task<TranscriptionResult> TranscribeAsync(
        byte[] wav, string language, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wav);
        if (wav.Length == 0)
            throw new ArgumentException("audio is empty", nameof(wav));

        var baseUrl = await _baseUrlResolver(ct).ConfigureAwait(false);
        using var content = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(wav);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        content.Add(fileContent, "file", "audio.wav");
        content.Add(new StringContent(language), "language");

        using var response = await SendAsync(HttpMethod.Post, baseUrl,
            "/v1/audio/transcriptions", content, ct).ConfigureAwait(false);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var root = document.RootElement;
        return new TranscriptionResult(
            root.GetProperty("text").GetString() ?? string.Empty,
            root.GetProperty("language").GetString() ?? language,
            root.TryGetProperty("duration_s", out var duration) ? duration.GetDouble() : 0.0);
    }

    /// <summary>POST /v1/audio/speech — text in, 24 kHz mono WAV out (§6.5).</summary>
    public async Task<SpeechResult> SpeakAsync(
        string input, string voice, string language, double speed, CancellationToken ct = default)
    {
        var baseUrl = await _baseUrlResolver(ct).ConfigureAwait(false);
        var payload = new
        {
            input,
            voice,
            language,
            // speed: validated (0.5–2.0) by caller and sidecar, forwarded for contract
            // compatibility — NOT applied by the engine (Libra-TTS has no rate
            // parameter; open question 2 from the sidecar report).
            speed,
        };

        using var response = await SendAsync(HttpMethod.Post, baseUrl, "/v1/audio/speech",
            new StringContent(JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8,
                "application/json"), ct).ConfigureAwait(false);

        var wav = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        var sampleRate = response.Headers.TryGetValues("X-Sample-Rate", out var rates)
            && int.TryParse(rates.FirstOrDefault(), out var parsed)
                ? parsed
                : 24000;
        var responseVoice = response.Headers.TryGetValues("X-Voice", out var voices)
            ? voices.FirstOrDefault() ?? voice
            : voice;
        var responseLanguage = response.Headers.TryGetValues("X-Language", out var languages)
            ? languages.FirstOrDefault() ?? language
            : language;
        return new SpeechResult(wav, sampleRate, responseVoice, responseLanguage);
    }

    /// <summary>GET /health — liveness + loaded-model state (§6.5).</summary>
    public async Task<JsonElement> GetHealthAsync(CancellationToken ct = default)
    {
        var baseUrl = await _baseUrlResolver(ct).ConfigureAwait(false);
        using var response = await SendAsync(HttpMethod.Get, baseUrl, "/health", null, ct)
            .ConfigureAwait(false);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        return document.RootElement.Clone();
    }

    /// <summary>GET /v1/models — available voices/capabilities (§6.5).</summary>
    public async Task<JsonElement> GetModelsAsync(CancellationToken ct = default)
    {
        var baseUrl = await _baseUrlResolver(ct).ConfigureAwait(false);
        using var response = await SendAsync(HttpMethod.Get, baseUrl, "/v1/models", null, ct)
            .ConfigureAwait(false);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        return document.RootElement.Clone();
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, Uri baseUrl, string path, HttpContent? content, CancellationToken ct)
    {
        var url = new Uri(baseUrl, path);
        using var request = new HttpRequestMessage(method, url);
        if (content is not null)
            request.Content = content;

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new VoiceSidecarException(502, $"sidecar unreachable at {url}: {ex.Message}");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new VoiceSidecarException(504, $"sidecar request timed out: {url}");
        }

        if (!response.IsSuccessStatusCode)
        {
            // m8 (review round): read the error message FIRST, then dispose the
            // response — a non-success HttpResponseMessage owns a connection buffer;
            // dropping it on the floor leaks sockets/memory under sustained sidecar
            // failure (the old code threw without disposing).
            var message = await ExtractErrorMessageAsync(response, ct).ConfigureAwait(false);
            var statusCode = (int)response.StatusCode;
            response.Dispose();
            throw new VoiceSidecarException(statusCode, message);
        }
        return response;
    }

    private static async Task<string> ExtractErrorMessageAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.Object &&
                error.TryGetProperty("message", out var message))
                return message.GetString() ?? body;
            return body;
        }
        catch (JsonException)
        {
            return response.ReasonPhrase ?? "no error detail";
        }
    }
}