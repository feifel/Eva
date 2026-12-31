using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Eva.Shell.Services;

// Contract mirrors of the Talk voice API (§5.2 mic flow / §6.5 sidecar contract, Wave 10) —
// the shell consumes exactly the same surface as the Blazor UI (VoiceEndpoints.cs). Kept as
// local records on purpose: Eva.Shell must not reference Eva.Backend (thin client).

/// <summary>POST /api/voice/record/start — live flag + the §5.2 recording cap (seconds).</summary>
public sealed record VoiceRecordStartDto(bool Recording, int MaxDurationSeconds, bool SidecarRunning);

/// <summary>GET /api/voice/state — 🎤 indicator data (elapsed comes from the backend,
/// never a local stopwatch — thin-client discipline, same rule as ● record).</summary>
public sealed record VoiceStateDto(
    bool Recording,
    bool SidecarRunning,
    double ElapsedSeconds,
    double PeakLevel,
    string DefaultVoice,
    string DefaultLanguage,
    string LiveCommitted = "",
    string LiveDraft = "",
    long LiveVersion = 0);

/// <summary>STT transcript (§6.5 contract): <c>{text, language, duration_s}</c> plus the
/// backend-level <c>silent</c> honesty flag (2026-12-25): true when the BACKEND measured
/// the capture as silence before calling the sidecar — an empty <see cref="Text"/> then
/// means "nothing was captured" (check the microphone), NOT "STT heard nothing". Absent
/// in responses from older backends → defaults to false (old "no speech" semantics).</summary>
public sealed record VoiceTranscriptDto(
    string Text,
    string Language,
    [property: JsonPropertyName("duration_s")] double DurationSeconds,
    bool Silent = false);

/// <summary>
/// §5.2 Wave-10 voice surface: 🎤 Talk (record → STT → transcript into the prompt) and
/// ▾ "Speech to text" (on-demand STT of an audio attachment). Non-success answers throw
/// <see cref="ApiException"/> with the backend's message (409 = mic-owner conflict).
/// </summary>
public interface IVoiceApiClient
{
    /// <summary>POST /api/voice/record/start — 409 while another mic owner is live.</summary>
    Task<VoiceRecordStartDto> StartRecordingAsync(CancellationToken ct = default);

    /// <summary>POST /api/voice/record/stop — finalize → STT transcript (lazy sidecar).</summary>
    Task<VoiceTranscriptDto> StopRecordingAsync(CancellationToken ct = default);

    /// <summary>GET /api/voice/state — 🎤 recording indicator data.</summary>
    Task<VoiceStateDto> GetStateAsync(CancellationToken ct = default);

    /// <summary>
    /// PUT /api/settings <c>{"voiceLanguage":"en"|"de"}</c> — the ONE shared voice
    /// language for STT and TTS (2026-12-31); takes effect immediately, no restart.
    /// </summary>
    Task SetVoiceLanguageAsync(string language, CancellationToken ct = default);

    /// <summary>PUT /api/settings <c>{"voiceName":"nina"|"omar"|...}</c> — the TTS voice
    /// (blank = back to the default, nina). Immediate, no restart.</summary>
    Task SetVoiceNameAsync(string voice, CancellationToken ct = default);

    /// <summary>
    /// POST /api/attachments/{id}/transcribe — on-demand STT of one AUDIO attachment
    /// (Wave 10 ▾ "Speech to text"). RAM-only: the backend feeds the store bytes to the
    /// sidecar and never persists the audio (§6.1).
    /// </summary>
    Task<VoiceTranscriptDto> TranscribeAttachmentAsync(string attachmentId, CancellationToken ct = default);
}

/// <inheritdoc />
public sealed class VoiceApiClient(HttpClient http) : IVoiceApiClient
{
    public async Task<VoiceRecordStartDto> StartRecordingAsync(CancellationToken ct = default)
    {
        using var response = await http.PostAsync("/api/voice/record/start", content: null, ct);
        return await ApiErrors.ReadAsync<VoiceRecordStartDto>(response, ct);
    }

    public async Task<VoiceTranscriptDto> StopRecordingAsync(CancellationToken ct = default)
    {
        using var response = await http.PostAsync("/api/voice/record/stop", content: null, ct);
        return await ApiErrors.ReadAsync<VoiceTranscriptDto>(response, ct);
    }

    public async Task<VoiceStateDto> GetStateAsync(CancellationToken ct = default)
    {
        using var response = await http.GetAsync("/api/voice/state", ct);
        return await ApiErrors.ReadAsync<VoiceStateDto>(response, ct);
    }

    public async Task SetVoiceLanguageAsync(string language, CancellationToken ct = default)
    {
        using var response = await http.PutAsJsonAsync("/api/settings",
            new Dictionary<string, string> { ["voiceLanguage"] = language }, ApiErrors.Json, ct);
        await ApiErrors.EnsureSuccessAsync(response, ct);
    }

    public async Task SetVoiceNameAsync(string voice, CancellationToken ct = default)
    {
        using var response = await http.PutAsJsonAsync("/api/settings",
            new Dictionary<string, string> { ["voiceName"] = voice }, ApiErrors.Json, ct);
        await ApiErrors.EnsureSuccessAsync(response, ct);
    }

    public async Task<VoiceTranscriptDto> TranscribeAttachmentAsync(
        string attachmentId, CancellationToken ct = default)
    {
        using var response = await http.PostAsync(
            $"/api/attachments/{Uri.EscapeDataString(attachmentId)}/transcribe", content: null, ct);
        return await ApiErrors.ReadAsync<VoiceTranscriptDto>(response, ct);
    }
}
