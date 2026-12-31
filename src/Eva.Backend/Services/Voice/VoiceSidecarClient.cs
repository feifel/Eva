using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Eva.Backend.Services.Voice;

/// <summary>STT result of the sidecar contract (§6.5): <c>{text, language, duration_s}</c>.</summary>
/// <remarks>
/// <para>
/// The sidecar's own response never carries <c>silent</c> — the flag is a BACKEND-level
/// honesty signal (2026-12-25 live-test report): <see cref="WavSilence"/> measured the
/// capture as silence BEFORE the sidecar was called, so an empty <see cref="Text"/> means
/// "nothing was captured" (check the microphone), not "STT heard nothing in real audio".
/// Clients render the two cases differently. Default false keeps every existing
/// construction/deserialization site unchanged (additive field).
/// </para>
/// </remarks>
public sealed record TranscriptionResult(
    string Text,
    string Language,
    [property: JsonPropertyName("duration_s")] double DurationSeconds,
    [property: JsonPropertyName("silent")] bool Silent = false);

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

    /// <summary>With inner exception (m2, Wave-2 review: playback-device
    /// failures ride the same typed 503 path as sidecar failures).</summary>
    public VoiceSidecarException(int statusCode, string message, Exception inner)
        : base($"voice sidecar returned {(int)statusCode}: {message}", inner)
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
    /// <summary>
    /// m2 (review follow-up, CR 2026-12-25): cap for a single streaming WAV chunk.
    /// Chunks are single ≥ 320 ms frame blocks (tens of KB), so 64 MB per chunk is
    /// generous; a hostile or oversized <c>riffSize</c> is rejected cleanly (502)
    /// BEFORE buffering — no unbounded buffer growth, no int overflow (the chunk
    /// size is computed as <see cref="long"/>).
    /// </summary>
    internal const int MaxStreamChunkBytes = 64 * 1024 * 1024;

    private readonly Func<CancellationToken, Task<Uri>> _baseUrlResolver;
    private readonly HttpClient _http;
    private readonly Func<Uri, CancellationToken, Task<ILiveSttSocket>> _liveSocketFactory;

    public VoiceSidecarClient(
        Func<CancellationToken, Task<Uri>> baseUrlResolver,
        HttpMessageHandler? handler = null,
        TimeSpan? timeout = null,
        Func<Uri, CancellationToken, Task<ILiveSttSocket>>? liveSocketFactory = null)
    {
        ArgumentNullException.ThrowIfNull(baseUrlResolver);
        _baseUrlResolver = baseUrlResolver;
        _liveSocketFactory = liveSocketFactory
            ?? (async (uri, ct) => await WebSocketLiveSttSocket.ConnectAsync(uri, ct).ConfigureAwait(false));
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

    /// <summary>
    /// WS /v1/audio/transcriptions/stream — opens a live STT session (§6.5, 2026-12-31).
    /// The sidecar lazy-starts through the base-URL resolver; the language selects the
    /// model pack and is sent with the session (stateless sidecar). Throws
    /// <see cref="VoiceSidecarException"/>: 501 = this engine has no live streaming
    /// (caller falls back to the batch endpoint), 400 = unsupported language,
    /// 503/502 = engine/transport problems.
    /// </summary>
    public async Task<LiveSttSession> OpenLiveTranscriptionAsync(
        string language, CancellationToken ct = default)
    {
        var baseUrl = await _baseUrlResolver(ct).ConfigureAwait(false);
        var socket = await _liveSocketFactory(baseUrl, ct).ConfigureAwait(false);
        try
        {
            await socket.SendTextAsync(JsonSerializer.Serialize(new
            {
                type = "start",
                language,
                sample_rate = 16000,
            }), ct).ConfigureAwait(false);
            var json = await socket.ReceiveTextAsync(ct).ConfigureAwait(false)
                ?? throw new VoiceSidecarException(502, "sidecar closed the live STT socket during start");
            var first = LiveSttSession.Parse(json);
            if (first.Type == "ready")
                return new LiveSttSession(socket);
            throw first.Code switch
            {
                "streaming_unsupported" => new VoiceSidecarException(501, first.Message ?? "streaming unsupported"),
                "unsupported_language" or "invalid_request" => new VoiceSidecarException(400, first.Message ?? "invalid request"),
                _ => new VoiceSidecarException(503, first.Message ?? "live STT unavailable"),
            };
        }
        catch
        {
            await socket.DisposeAsync().ConfigureAwait(false);
            throw;
        }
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

    /// <summary>
    /// POST /v1/audio/speech with <c>X-Eva-Stream: 1</c> — §6.5 streaming TTS
    /// (CR 2026-12-25). The sidecar streams ONE COMPLETE WAV chunk per ≥ 320 ms
    /// frame block (24 kHz mono), chunked transfer-encoding, as soon as it is
    /// generated. This method frames the byte stream by the RIFF structure and
    /// invokes <paramref name="onChunk"/> with each block WAV, in order, as soon
    /// as it arrives — the caller starts playback of block N while the sidecar
    /// is still generating N+1.
    /// </summary>
    /// <exception cref="VoiceSidecarException">Non-success status (502) or a
    /// malformed/truncated stream.</exception>
    public async Task SpeakStreamAsync(
        string input, string voice, string language, double speed,
        Func<byte[], CancellationToken, Task> onChunk,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(onChunk);
        var baseUrl = await _baseUrlResolver(ct).ConfigureAwait(false);
        var payload = new { input, voice, language, speed };

        using var response = await SendAsync(HttpMethod.Post, baseUrl, "/v1/audio/speech",
            new StringContent(JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8,
                "application/json"), ct,
            completion: HttpCompletionOption.ResponseHeadersRead,
            configure: request => request.Headers.TryAddWithoutValidation("X-Eva-Stream", "1"))
            .ConfigureAwait(false);

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await FrameAndDispatchAsync(stream, onChunk, ct).ConfigureAwait(false);
    }

    /// <summary>Per-chunk WAV framing: the response body is a concatenation of
    /// complete canonical WAV chunks (RIFF header + PCM). Chunks may be split at
    /// ANY byte boundary by the transport, so bytes are accumulated and emitted
    /// only when a full chunk is present; trailing bytes after the last complete
    /// chunk mean a truncated/malformed stream.</summary>
    private static async Task FrameAndDispatchAsync(
        Stream stream, Func<byte[], CancellationToken, Task> onChunk, CancellationToken ct)
    {
        const int HeaderMin = 12; // "RIFF" + size + "WAVE"
        var pending = new byte[64 * 1024];
        var pendingLength = 0;
        var readBuffer = new byte[64 * 1024];

        while (true)
        {
            var read = await stream.ReadAsync(readBuffer, ct).ConfigureAwait(false);
            if (read == 0)
                break;
            if (pendingLength + read > pending.Length)
                Array.Resize(ref pending, Math.Max(pending.Length * 2, pendingLength + read));
            Buffer.BlockCopy(readBuffer, 0, pending, pendingLength, read);
            pendingLength += read;

            var offset = 0;
            while (pendingLength - offset >= HeaderMin)
            {
                if (pending[offset] != (byte)'R' || pending[offset + 1] != (byte)'I' ||
                    pending[offset + 2] != (byte)'F' || pending[offset + 3] != (byte)'F' ||
                    pending[offset + 8] != (byte)'W' || pending[offset + 9] != (byte)'A' ||
                    pending[offset + 10] != (byte)'V' || pending[offset + 11] != (byte)'E')
                    throw new VoiceSidecarException(502,
                        "voice sidecar stream is not WAV-framed (expected RIFF/WAVE chunks)");
                var riffSize = BitConverter.ToInt32(pending, offset + 4);
                if (riffSize < 36)
                    throw new VoiceSidecarException(502,
                        "voice sidecar sent a malformed WAV chunk (riff size below 36)");
                // m2 (review follow-up): the cap is checked BEFORE any buffering —
                // an oversized/hostile riffSize must fail cleanly, not grow the
                // pending buffer unboundedly. The chunk size itself is computed as
                // long: int arithmetic wraps negative for riffSize > int.MaxValue−8,
                // which previously turned into ArgumentOutOfRangeException → raw 500.
                if (riffSize > MaxStreamChunkBytes - 8)
                    throw new VoiceSidecarException(502,
                        $"voice sidecar sent a WAV chunk above the {MaxStreamChunkBytes / (1024 * 1024)} MB cap (riff size {riffSize})");
                long total = (long)riffSize + 8; // canonical: 8 (RIFF header) + riffSize
                if (pendingLength - offset < total)
                    break; // chunk incomplete — wait for more bytes
                var chunk = pending.AsSpan(offset, (int)total).ToArray();
                await onChunk(chunk, ct).ConfigureAwait(false);
                offset += (int)total; // safe: the cap check above bounds total to int range
            }

            if (offset > 0)
            {
                Buffer.BlockCopy(pending, offset, pending, 0, pendingLength - offset);
                pendingLength -= offset;
            }
        }

        if (pendingLength > 0)
            throw new VoiceSidecarException(502,
                "voice sidecar stream ended mid-sentence (truncated WAV chunk)");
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
        HttpMethod method, Uri baseUrl, string path, HttpContent? content, CancellationToken ct,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead,
        Action<HttpRequestMessage>? configure = null)
    {
        var url = new Uri(baseUrl, path);
        using var request = new HttpRequestMessage(method, url);
        if (content is not null)
            request.Content = content;
        configure?.Invoke(request);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, completion, ct).ConfigureAwait(false);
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