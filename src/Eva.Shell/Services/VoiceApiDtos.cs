using System.Text.Json.Serialization;

namespace Eva.Shell.Services;

// Contract mirrors of the voice REST API (Phase 3 Unit B1/B2) — the shell consumes
// exactly the same surface a future Blazor Talk UI would: POST /api/voice/record/start,
// POST /api/voice/record/stop, GET /api/voice/state, POST /api/voice/speak. Kept as
// local records on purpose: Eva.Shell must not reference Eva.Backend (thin client).

/// <summary>POST /api/voice/record/start — recording armed (cap is backend-owned, §5.2).</summary>
public sealed record VoiceRecordStartDto(bool Recording, int MaxDurationSeconds, bool SidecarRunning);

/// <summary>GET /api/voice/state — recording indicator data (§5.4 spirit): the backend is
/// the single source of truth for elapsed time and the 120 s watchdog (§5.2).</summary>
public sealed record VoiceStateDto(
    bool Recording,
    bool SidecarRunning,
    double ElapsedSeconds,
    float PeakLevel,
    string DefaultVoice,
    string DefaultLanguage);

/// <summary>
/// POST /api/voice/record/stop — STT result. Wire name of the duration is <c>duration_s</c>
/// (the backend record carries the sidecar contract's JsonPropertyName — the response
/// serializes with that attribute, VoiceApiTests pins the shape).
/// </summary>
public sealed record VoiceTranscriptDto(
    string Text,
    string Language,
    [property: JsonPropertyName("duration_s")] double DurationSeconds);

/// <summary>POST /api/voice/speak with play=true — spoken via the sidecar's player.</summary>
public sealed record VoiceSpeakResultDto(
    bool Spoken,
    string Voice,
    string Language,
    int SampleRateHz,
    double? DurationSeconds);

/// <summary>
/// Non-success answer from a voice endpoint. The backend's uniform error body is
/// <c>{"error": "message"}</c>; the documented sidecar shape <c>{"error": {"message", "type"}}</c>
/// is tolerated too. <see cref="StatusCode"/> drives the widget's branches
/// (409 = already/not recording → sync state, 503 = sidecar/player problem → clear message).
/// </summary>
public sealed class VoiceApiException : Exception
{
    public VoiceApiException(int statusCode, string message) : base(message) => StatusCode = statusCode;

    public int StatusCode { get; }
}
