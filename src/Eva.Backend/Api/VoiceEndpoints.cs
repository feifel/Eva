using Eva.Backend.Abstractions;
using Eva.Backend.Services.Processes;
using Eva.Backend.Services.Voice;
using Eva.Backend.Services.Worklog;
using Microsoft.AspNetCore.Mvc;

namespace Eva.Backend.Api;

/// <summary>
/// Voice REST endpoints (§6.5 sidecar contract, thin-client only — widget and Blazor
/// call these; audio never leaves the machine and is never persisted, §6.1/§9).
/// Mapped under /api by <see cref="ApiEndpoints.MapEvaApi"/>.
///
/// Error mapping: sidecar 4xx → 400 (message passed through), sidecar 5xx/unreachable
/// → 502, sidecar process problems → 503, "already/not recording" → 409.
/// </summary>
public static class VoiceEndpoints
{
    public static IEndpointRouteBuilder MapVoiceEndpoints(this RouteGroupBuilder api)
    {
        // -- Talk flow (§5.2): record → STT → transcript -----------------------------

        api.MapPost("/voice/record/start", async (
            [FromBody] VoiceRecordStartRequestDto? dto,
            VoiceService voice,
            WorklogInteractionLogger? interaction,
            CancellationToken ct) =>
        {
            try
            {
                // m10 (§6.5 "configurable"): optional per-recording STT language;
                // null/absent body → the configured default.
                await voice.StartRecordingAsync(dto?.Language, ct);

                // §6.1 Wave 3a (review m6): starting a Talk recording is a user
                // interaction — fire-and-forget, TEXT-FREE label (audio/transcripts
                // stay RAM-only per §6.1/§9).
                if (interaction is not null)
                    await interaction.LogAsync(WorklogEntryRecord.KindInteraction,
                        "voice: started recording");

                return Results.Json(new VoiceRecordStartDto(true,
                    (int)VoiceSidecarOptions.RecordCap.TotalSeconds, voice.SidecarRunning));
            }
            catch (ArgumentException ex)
            {
                return Error(StatusCodes.Status400BadRequest, ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return Error(StatusCodes.Status409Conflict, ex.Message);
            }
            catch (ManagedProcessException ex)
            {
                return ServiceUnavailable(ex);
            }
            catch (AudioCaptureException ex)
            {
                return Error(StatusCodes.Status503ServiceUnavailable, ex.Message, "service_unavailable_error");
            }
        });

        api.MapPost("/voice/record/stop", async (
            VoiceService voice,
            WorklogInteractionLogger? interaction,
            CancellationToken ct) =>
        {
            try
            {
                // Lazy sidecar start happens here on first use (§6.5). STT may take a
                // few seconds (model load) — the client timeout is generous by design.
                var transcript = await voice.StopRecordingAsync(ct);

                // §6.1 Wave 3a (review m6): the Talk flow completed — interaction
                // entry with a TEXT-FREE label (the transcript never leaves RAM; §6.1).
                if (interaction is not null)
                    await interaction.LogAsync(WorklogEntryRecord.KindInteraction,
                        "voice: talk transcript produced");

                return Results.Json(transcript); // {text, language, duration_s}
            }
            catch (AudioCaptureException ex)
            {
                return Error(StatusCodes.Status503ServiceUnavailable, ex.Message, "service_unavailable_error");
            }
            catch (InvalidOperationException ex)
            {
                return Error(StatusCodes.Status409Conflict, ex.Message);
            }
            catch (VoiceSidecarException ex) when (ex.StatusCode is >= 400 and < 500)
            {
                return Error(StatusCodes.Status400BadRequest, ex.Message);
            }
            catch (VoiceSidecarException ex) when (ex.StatusCode == 503)
            {
                // Service-level unavailability (e.g. no playback tool for Read-aloud).
                return ServiceUnavailable(ex);
            }
            catch (VoiceSidecarException)
            {
                return BadGateway();
            }
            catch (ManagedProcessException ex)
            {
                return ServiceUnavailable(ex);
            }
        });

        api.MapPost("/voice/transcribe", async (
            [FromForm] VoiceTranscribeForm form,
            VoiceService voice,
            WorklogInteractionLogger? interaction,
            CancellationToken ct) =>
        {
            if (form.File is null || form.File.Length == 0)
                return Error(StatusCodes.Status400BadRequest, "missing 'file' form field (WAV audio)");
            if (form.File.Length > VoiceSidecarOptions.MaxTranscribeUploadBytes)
                return Error(StatusCodes.Status413PayloadTooLarge,
                    $"audio exceeds the {VoiceSidecarOptions.MaxTranscribeUploadBytes / (1024 * 1024)} MB limit");
            try
            {
                VoiceService.ValidateLanguage(form.Language);
            }
            catch (ArgumentException ex)
            {
                return Error(StatusCodes.Status400BadRequest, ex.Message);
            }

            using var buffer = new MemoryStream();
            await form.File.CopyToAsync(buffer, ct);

            try
            {
                // The client resolves the base URL through the sidecar host, which
                // lazy-starts the process on first use (§6.5).
                // Wave 1 addendum (2026-12-25): no language in the form → the
                // STT default (auto detection), NOT the shared TTS default.
                var transcript = await voice.TranscribeAsync(buffer.GetBuffer().AsMemory(0, (int)buffer.Length),
                    voice.ResolveSttLanguage(form.Language), ct);

                // §6.1 Wave 3a (review m6): an uploaded-audio transcription is a user
                // interaction — TEXT-FREE label (transcript content stays out of the
                // worklog JSONL; §6.1 privacy).
                if (interaction is not null)
                    await interaction.LogAsync(WorklogEntryRecord.KindInteraction,
                        "voice: uploaded audio transcribed");

                return Results.Json(transcript);
            }
            catch (VoiceSidecarException ex) when (ex.StatusCode is >= 400 and < 500)
            {
                return Error(StatusCodes.Status400BadRequest, ex.Message);
            }
            catch (VoiceSidecarException ex) when (ex.StatusCode == 503)
            {
                // Service-level unavailability (e.g. no playback tool for Read-aloud).
                return ServiceUnavailable(ex);
            }
            catch (VoiceSidecarException)
            {
                return BadGateway();
            }
            catch (ManagedProcessException ex)
            {
                return ServiceUnavailable(ex);
            }
        })
        // §9: the form-data body would otherwise require an antiforgery token
        // (UseAntiforgery + Blazor's form protection). This is a loopback-only REST
        // endpoint — foreign origins are already rejected by LocalOriginMiddleware
        // (incl. the DNS-rebinding guard), so the token adds nothing here; native
        // clients (widget, tests, curl) must be able to upload.
        .DisableAntiforgery();

        // -- state for UI indicators (§5.1 recording dot / §5.4) -----------------------

        api.MapGet("/voice/state", (VoiceService voice) =>
            Results.Json(new VoiceStateDto(
                voice.IsRecording,
                voice.SidecarRunning,
                voice.Elapsed.TotalSeconds,
                voice.PeakLevel,
                voice.DefaultVoice,
                voice.DefaultLanguage,
                // 2026-12-31 live STT: committed (final) + draft (replaced on every
                // update) text of the running recording; empty when batch-only.
                voice.LiveText.Committed,
                voice.LiveText.Draft,
                voice.LiveText.Version)));

        // -- Read-aloud (§5.3 template 1): TTS → playback ------------------------------

        api.MapPost("/voice/speak", async (
            [FromBody] VoiceSpeakRequestDto dto,
            VoiceService voice,
            HttpContext context,
            CancellationToken ct) =>
        {
            try
            {
                VoiceService.ValidateSpeakInput(dto.Input, dto.Voice, dto.Language, dto.Speed);
            }
            catch (ArgumentException ex)
            {
                return Error(StatusCodes.Status400BadRequest, ex.Message);
            }

            var play = dto.Play ?? true;
            try
            {
                // §6.5 streaming TTS (CR 2026-12-25): stream=true → sentence-pipelined
                // synthesis + playback (first audio before full synthesis).
                var outcome = (dto.Stream ?? false)
                    ? await voice.SpeakStreamAsync(dto.Input, dto.Voice, dto.Language,
                        dto.Speed, play, ct)
                    : await voice.SpeakAsync(dto.Input, dto.Voice, dto.Language,
                        dto.Speed, play, ct);

                if (!play)
                {
                    // WAV passthrough — tests and the later browser path (§5.5).
                    context.Response.ContentType = "audio/wav";
                    context.Response.Headers["X-Sample-Rate"] = outcome.SampleRateHz.ToString();
                    context.Response.Headers["X-Voice"] = outcome.Voice;
                    context.Response.Headers["X-Language"] = outcome.Language;
                    await context.Response.Body.WriteAsync(outcome.Wav!, ct);
                    return Results.Empty;
                }

                return Results.Json(new VoiceSpeakResultDto(true, outcome.Voice, outcome.Language,
                    outcome.SampleRateHz, outcome.DurationSeconds));
            }
            catch (VoiceSidecarException ex) when (ex.StatusCode is >= 400 and < 500)
            {
                return Error(StatusCodes.Status400BadRequest, ex.Message);
            }
            catch (VoiceSidecarException ex) when (ex.StatusCode == 503)
            {
                // Service-level unavailability (e.g. no playback tool for Read-aloud).
                return ServiceUnavailable(ex);
            }
            catch (VoiceSidecarException)
            {
                return BadGateway();
            }
            catch (ManagedProcessException ex)
            {
                return ServiceUnavailable(ex);
            }
        });

        return api;
    }

    /// <summary>
    /// QA-MINOR-1 (review round): the §6.5/sidecar error contract is an OBJECT —
    /// <c>{"error": {"message": ..., "type": ...}}</c> — never a bare string, so every
    /// client parses ONE error model (the sidecar itself emits exactly this shape;
    /// Eva.Shell tolerates both). Type vocabulary matches the sidecar's:
    /// <c>invalid_request_error</c> for 4xx, <c>service_unavailable_error</c> for 5xx.
    /// </summary>
    private static IResult Error(int statusCode, string message, string type = "invalid_request_error") =>
        Results.Json(new { error = new { message, type } }, statusCode: statusCode);

    private static IResult BadGateway() =>
        Error(StatusCodes.Status502BadGateway, "voice sidecar failed", "service_unavailable_error");

    private static IResult ServiceUnavailable(Exception ex) =>
        Error(StatusCodes.Status503ServiceUnavailable,
            $"voice sidecar unavailable: {ex.Message}", "service_unavailable_error");
}

/// <summary>multipart body of POST /api/voice/transcribe.</summary>
public sealed class VoiceTranscribeForm
{
    /// <summary>WAV audio (RAM-only — never persisted, §6.1/§9).</summary>
    public IFormFile? File { get; init; }

    /// <summary>ISO language code; default <c>en</c> (§10).</summary>
    public string? Language { get; init; }
}