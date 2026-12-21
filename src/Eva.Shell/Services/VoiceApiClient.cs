using System.Net.Http.Json;
using System.Text.Json;

namespace Eva.Shell.Services;

/// <summary>
/// Thin-client voice access (§5.2 Talk, §5.3 Read-aloud): the shell owns NO recording /
/// STT / TTS logic — it triggers the backend and displays its state/results, exactly
/// like the chat client. Non-success answers throw <see cref="VoiceApiException"/>
/// carrying the status code (409/503/…) and the backend's message.
/// </summary>
public interface IVoiceApiClient
{
    /// <summary>POST /api/voice/record/start — arms microphone recording (backend cap 120 s).</summary>
    Task<VoiceRecordStartDto> StartRecordingAsync(CancellationToken ct = default);

    /// <summary>
    /// POST /api/voice/record/stop — stops capture and runs STT. The sidecar lazy-starts
    /// on the first call, so this can take seconds — the caller needs a patient path
    /// (the HTTP client timeout is generous by design).
    /// </summary>
    Task<VoiceTranscriptDto> StopRecordingAsync(CancellationToken ct = default);

    /// <summary>GET /api/voice/state — recording indicator + watchdog truth (elapsed, cap).</summary>
    Task<VoiceStateDto> GetStateAsync(CancellationToken ct = default);

    /// <summary>
    /// POST /api/voice/speak {input, play: true} — Read-aloud (§5.3). Voice/language are
    /// left null so the backend applies the sidecar defaults (data-driven, §10).
    /// </summary>
    Task<VoiceSpeakResultDto> SpeakAsync(string input, CancellationToken ct = default);
}

/// <inheritdoc />
public sealed class VoiceApiClient : IVoiceApiClient
{
    /// <summary>
    /// Recommended HttpClient timeout for voice calls (m2): record/stop runs STT and
    /// lazy-starts the sidecar — a warm run takes seconds, but a truly first run can
    /// download model weights (~GB). The budget matches the backend's own sidecar
    /// timeout (600 s, VoiceSidecarClient) so a slow first STT never aborts
    /// client-side; the UI keeps the "Transcribing…" state visible meanwhile.
    /// </summary>
    public static readonly TimeSpan RecommendedClientTimeout = TimeSpan.FromMinutes(10);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;

    public VoiceApiClient(HttpClient http) => _http = http;

    public async Task<VoiceRecordStartDto> StartRecordingAsync(CancellationToken ct = default)
    {
        using var response = await _http.PostAsync("/api/voice/record/start", content: null, ct);
        return await ReadAsync<VoiceRecordStartDto>(response, ct);
    }

    public async Task<VoiceTranscriptDto> StopRecordingAsync(CancellationToken ct = default)
    {
        using var response = await _http.PostAsync("/api/voice/record/stop", content: null, ct);
        return await ReadAsync<VoiceTranscriptDto>(response, ct);
    }

    public async Task<VoiceStateDto> GetStateAsync(CancellationToken ct = default)
    {
        using var response = await _http.GetAsync("/api/voice/state", ct);
        return await ReadAsync<VoiceStateDto>(response, ct);
    }

    public async Task<VoiceSpeakResultDto> SpeakAsync(string input, CancellationToken ct = default)
    {
        using var response = await _http.PostAsync("/api/voice/speak",
            JsonContent.Create(new { input, play = true }, options: Json), ct);
        return await ReadAsync<VoiceSpeakResultDto>(response, ct);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadFromJsonAsync<T>(Json, ct);
            return body ?? throw new VoiceApiException((int)response.StatusCode,
                "empty voice API response");
        }

        throw await ToExceptionAsync(response, ct);
    }

    /// <summary>
    /// Uniform error bodies: <c>{"error": "message"}</c> (what the voice endpoints emit)
    /// with the documented sidecar shape <c>{"error": {"message", "type"}}</c> tolerated.
    /// Falls back to the status line when the body is missing/unparseable.
    /// </summary>
    private static async Task<VoiceApiException> ToExceptionAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        var fallback = $"HTTP {status}: {response.ReasonPhrase}";

        string? detail = null;
        try
        {
            var json = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("error", out var error))
            {
                detail = error.ValueKind switch
                {
                    JsonValueKind.String => error.GetString(),
                    JsonValueKind.Object when error.TryGetProperty("message", out var message)
                        && message.ValueKind == JsonValueKind.String => message.GetString(),
                    _ => null,
                };
            }
        }
        catch (Exception)
        {
            // no body / not JSON — surface the status line
        }

        return new VoiceApiException(status,
            string.IsNullOrWhiteSpace(detail) ? fallback : detail!);
    }
}
