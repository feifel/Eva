using System.Text;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Attachments;
using Eva.Backend.Services.Capture;
using Eva.Backend.Services.Processes;
using Eva.Backend.Services.Voice;
using Eva.Backend.Services.Worklog;
using Microsoft.AspNetCore.Mvc;

namespace Eva.Backend.Api;

/// <summary>
/// Wave 2a capture &amp; attachment API (CR 2026-12-25, §5.2/§5.4) — the surfaces the
/// Wave 4 widget redesign and Waves 3-5 actions build on:
///
///   GET    /api/attachments            metadata list (NEVER bytes)
///   GET    /api/attachments/{id}/download  user-initiated file download (200 +
///          Content-Disposition; §6.1 explicit-user-action exception to RAM-only)
///   DELETE /api/attachments/{id}       204 / 404
///   POST   /api/attachments/{id}/transcribe  on-demand STT of an audio attachment (Wave 10)
///   POST   /api/attachments/text       {text} → text attachment (cap → honest 400)
///   POST   /api/recordings/start       ● record (409 while another mic owner is active)
///   POST   /api/recordings/stop        finalize → audio attachment
///   GET    /api/recordings/state       red ● + cap + bullseye flag
///   POST   /api/capture/screenshot     📷 full-screen → image attachment
///   POST   /api/capture/screenshot-region  Partial Screenshot: region → image attachment
///   POST   /api/bullseye/start|stop    ◎ ambient rings (409 vs record)
///   GET    /api/bullseye/cache         cached ring items (id/kind/createdAt/age/size)
///   POST   /api/bullseye/pick          {id} → attachment (cache item stays)
///
/// §9: every route is loopback-only (Kestrel binds 127.0.0.1) behind the global
/// LocalOriginMiddleware — the SAME protection POST /api/capture/screen has (foreign
/// Origin → 403, non-loopback Host → 403). No secrets, no telemetry, no new user-facing
/// strings (API wave — i18n untouched).
///
/// ADDITIVE ONLY: the Phase-4/5 recording toggles, the template system and the
/// /api/capture/screen + /api/capture/region chat-attachment flow are untouched until
/// Wave 2b/3 re-point them.
/// </summary>
public static class AttachmentEndpoints
{
    public static void MapAttachmentApi(this IEndpointRouteBuilder app)
    {
        // -- attachment list (§5.2 📎) ------------------------------------------------------

        app.MapGet("/api/attachments", (AttachmentStore store) =>
            Results.Json(store.List().Select(i => i.ToDto()).ToList()));

        app.MapDelete("/api/attachments/{id}", (string id, AttachmentStore store) =>
            store.Remove(id) ? Results.NoContent() : Results.NotFound(new { error = $"attachment '{id}' not found" }));

        // ⬇ download (user request 2026-12-25): serve the RAM bytes of ONE attachment
        // as a file download. §6.1 note: the attachment list is RAM-only by default
        // (nothing persisted, consumed in-process) — a DOWNLOAD is an explicit,
        // user-initiated action on their OWN capture: the bytes leave the backend only
        // because the user asked, into a location THEY choose (the browser's save
        // dialog). This is the same discipline as "the user explicitly attaches a
        // screenshot" (§6.1) — explicit user intent, never background persistence.
        // The interaction log carries a TEXT-FREE label (no id/name/bytes).
        app.MapGet("/api/attachments/{id}/download", async (
            string id,
            AttachmentStore store,
            WorklogInteractionLogger? interaction,
            CancellationToken ct) =>
        {
            if (!store.TryGetMeta(id, out var item) || item is null)
                return Results.NotFound(new { error = $"attachment '{id}' not found" });

            if (!store.TryGetData(id, out var data) || data is null)
                return Results.NotFound(new { error = $"attachment '{id}' not found" });

            var (contentType, extension) = item.Kind switch
            {
                AttachmentKind.Audio => ("audio/wav", "wav"),
                AttachmentKind.Image => ("image/png", "png"),
                _ => ("text/plain", "txt"),
            };

            // Safe filename: the id is a GUID-"N" hex string by construction; the
            // sanitizer is defense-in-depth (same character class the attachment
            // naming rules allow — no separators, no control characters, capped).
            var safeId = SanitizeForFileName(item.Id);
            var fileName = $"eva-{item.Kind.ToString().ToLowerInvariant()}-{safeId}.{extension}";

            if (interaction is not null)
                await interaction.LogAsync(WorklogEntryRecord.KindInteraction,
                    "attachment downloaded", ct).ConfigureAwait(false);

            return Results.File(data, contentType, fileName);
        });

        // + menu "text from clipboard" (§5.2): source is clipboard — the only producer of
        // this endpoint today; Wave 3+ may add other text sources.
        app.MapPost("/api/attachments/text", (
            [FromBody] AttachmentTextRequestDto dto,
            AttachmentStore store,
            AttachmentOptions options) =>
        {
            if (string.IsNullOrWhiteSpace(dto.Text))
                return Results.BadRequest(new { error = "text is required" });

            var bytes = Encoding.UTF8.GetBytes(dto.Text);
            if (bytes.Length > options.MaxTextBytes)
                return Results.BadRequest(new { error =
                        $"text exceeds the {options.MaxTextKb} KB attachment limit" });

            var item = store.Add(AttachmentKind.Text, bytes, AttachmentSource.Clipboard);
            return Results.Json(item.ToDto(), statusCode: StatusCodes.Status201Created);
        });

        // -- ● record (§5.4: audio-only → attachment; one mic owner) --------------------------

        app.MapPost("/api/recordings/start", async (
            RecordingService recordings,
            CancellationToken ct) =>
        {
            try
            {
                await recordings.StartAsync(ct).ConfigureAwait(false);
                return Results.Json(StateOf(recordings));
            }
            catch (Exception ex)
            {
                return MapCaptureError(ex, "record");
            }
        });

        app.MapPost("/api/recordings/stop", async (
            RecordingService recordings,
            WorklogInteractionLogger? interaction,
            CancellationToken ct) =>
        {
            try
            {
                var item = await recordings.StopAsync(ct).ConfigureAwait(false);

                // §6.1 Wave 3a: stopping a recording is a user interaction.
                if (interaction is not null)
                    await interaction.LogAsync(WorklogEntryRecord.KindInteraction,
                        "recording stopped");

                return Results.Json(item.ToDto(), statusCode: StatusCodes.Status201Created);
            }
            catch (Exception ex)
            {
                return MapCaptureError(ex, "record");
            }
        });

        app.MapGet("/api/recordings/state", (RecordingService recordings, MicOwnerArbiter arbiter) =>
            Results.Json(StateOf(recordings, arbiter)));

        // -- 📷 screenshot → attachment (§5.2) -------------------------------------------------
        //
        // DECISION (documented, Wave 2a): this endpoint is a THIN WRAPPER over the same
        // capture call /api/capture/screen makes (IScreenCaptureProvider.CaptureScreenAsync
        // with the configured AllMonitors + ≤1024 px downscale), and adds the resulting
        // PNG to the NEW attachment list. It deliberately does NOT also register the shot
        // in the Phase-8 RamAttachmentStore: that store backs the CURRENT chat-attachment
        // flow (one-shot consumption by a chat turn) and stays byte-for-byte unchanged
        // until Wave 3 re-points chat at the attachment list — one capture, one new home,
        // no double bookkeeping.

        app.MapPost("/api/capture/screenshot", async (
            IScreenCaptureProvider screen,
            CaptureOptions options,
            AttachmentStore store,
            ILoggerFactory loggers,
            WorklogInteractionLogger? interaction,
            CancellationToken ct) =>
        {
            try
            {
                // User-facing capture: native screen resolution (2026-12-26, §16) — the
                // VLM paths keep their own ≤1024 bound.
                var shot = await screen.CaptureScreenAsync(options.AllMonitors,
                    maxLongEdge: CaptureOptions.NativeLongEdge, ct: ct).ConfigureAwait(false);
                loggers.CreateLogger("Eva.Capture").LogInformation(
                    "Screenshot attachment filed ({Width}x{Height}, RAM only)", shot.Width, shot.Height);
                var item = store.Add(AttachmentKind.Image, shot.PngBytes, AttachmentSource.Screenshot);

                // §6.1 Wave 3a: attaching a screenshot is a user interaction.
                if (interaction is not null)
                    await interaction.LogAsync(WorklogEntryRecord.KindInteraction,
                        "screenshot attachment filed");

                return Results.Json(new ScreenshotAttachmentDto(
                        item.Id, "image", item.CreatedAt, item.SizeBytes, "screenshot",
                        shot.Width, shot.Height),
                    statusCode: StatusCodes.Status201Created);
            }
            catch (NotSupportedException ex)
            {
                // Honest degraded state (Linux without a capture implementation): 501, never fake.
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status501NotImplemented);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                loggers.CreateLogger("Eva.Capture").LogWarning("screenshot attachment failed: {Reason}", ex.Message);
                return Results.Json(new { error = "screen capture failed" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        // -- Partial Screenshot (§5.2, widget + menu): REGION of the screen → attachment ----------
        //
        // Same discipline as the full screenshot above: the widget's region overlay sends
        // PHYSICAL virtual-desktop pixels (X/Y may be negative on multi-monitor), the crop
        // happens backend-side at native resolution (§16, 2026-12-26), and the result is
        // filed into the NEW attachment list. The region-crop bytes stay RAM-only (§6.1) —
        // no persistence, same as POST /api/capture/screenshot. Validation mirrors the
        // legacy /api/capture/region endpoint (CaptureEndpoints.IsValid); that chat-flow
        // endpoint and its RamAttachmentStore stay untouched (additive wave).

        app.MapPost("/api/capture/screenshot-region", async (
            [FromBody] ScreenshotRegionRequestDto dto,
            IScreenCaptureProvider screen,
            AttachmentStore store,
            ILoggerFactory loggers,
            WorklogInteractionLogger? interaction,
            CancellationToken ct) =>
        {
            if (!IsValidRegion(dto.X, dto.Y, dto.Width, dto.Height))
                return Results.BadRequest(new { error = "invalid region" });

            try
            {
                // User-facing capture: native screen resolution (§16) — the VLM paths
                // keep their own ≤1024 bound.
                var shot = await screen.CaptureRegionAsync(
                        new EvaRectangle(dto.X, dto.Y, dto.Width, dto.Height), ct,
                        CaptureOptions.NativeLongEdge).ConfigureAwait(false);
                loggers.CreateLogger("Eva.Capture").LogInformation(
                    "Region screenshot attachment filed ({Width}x{Height}, RAM only)", shot.Width, shot.Height);
                var item = store.Add(AttachmentKind.Image, shot.PngBytes, AttachmentSource.Screenshot);

                // §6.1 Wave 3a: filing a partial screenshot is a user interaction —
                // TEXT-FREE label (the pixels never enter the worklog JSONL).
                if (interaction is not null)
                    await interaction.LogAsync(WorklogEntryRecord.KindInteraction,
                        "partial screenshot attachment filed");

                return Results.Json(new ScreenshotAttachmentDto(
                        item.Id, "image", item.CreatedAt, item.SizeBytes, "screenshot",
                        shot.Width, shot.Height),
                    statusCode: StatusCodes.Status201Created);
            }
            catch (NotSupportedException ex)
            {
                // Honest degraded state (platform without a capture implementation): 501, never fake.
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status501NotImplemented);
            }
            catch (RegionOutsideScreenException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                loggers.CreateLogger("Eva.Capture").LogWarning("region screenshot attachment failed: {Reason}", ex.Message);
                return Results.Json(new { error = "screen capture failed" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        // -- ◎ bullseye (§5.4 ambient ring buffers) ---------------------------------------------

        app.MapPost("/api/bullseye/start", async (
            BullseyeService bullseye,
            CancellationToken ct) =>
        {
            try
            {
                await bullseye.StartAsync(ct).ConfigureAwait(false);
                return Results.Json(new { active = true });
            }
            catch (Exception ex)
            {
                return MapCaptureError(ex, "bullseye");
            }
        });

        app.MapPost("/api/bullseye/stop", async (
            BullseyeService bullseye,
            CancellationToken ct) =>
        {
            await bullseye.StopAsync(ct).ConfigureAwait(false);
            return Results.Json(new { active = false });
        });

        app.MapGet("/api/bullseye/cache", (BullseyeService bullseye) =>
            Results.Json(bullseye.Cache()));

        app.MapPost("/api/bullseye/pick", (
            [FromBody] BullseyePickRequestDto dto,
            BullseyeService bullseye) =>
        {
            if (string.IsNullOrWhiteSpace(dto.Id))
                return Results.BadRequest(new { error = "id is required" });

            try
            {
                var item = bullseye.Pick(dto.Id.Trim());
                return Results.Json(item.ToDto(), statusCode: StatusCodes.Status201Created);
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound(new { error = $"cache item '{dto.Id}' not found" });
            }
            catch (MicOwnerConflictException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status409Conflict);
            }
        });

        // -- ▾ "Speech to text" (Wave 10, §5.2) ----------------------------------------------
        // On-demand STT of ONE audio attachment: the RAM bytes go straight to the voice
        // sidecar and the transcript comes back — the audio is NEVER persisted (§6.1) and
        // the attachment list is untouched. This is the on-demand path the AttachmentResolution
        // "audio is not auto-transcribed" contract reserves; ▾ iterates the audio attachments
        // in list order and appends each transcript as a paragraph to the prompt.
        // Error BODIES are the attachment-family `{"error":"…"}` string shape (like the
        // 404/400 shapes above), NOT the voice endpoints' nested `{error:{message,type}}`
        // object — the STATUS codes follow the voice mapping: sidecar 4xx → 400,
        // 503 → 503, else 502.

        app.MapPost("/api/attachments/{id}/transcribe", async (
            string id,
            AttachmentStore store,
            VoiceService voice,
            WorklogInteractionLogger? interaction,
            CancellationToken ct) =>
        {
            if (!store.TryGetMeta(id, out var item) || item is null)
                return Results.NotFound(new { error = $"attachment '{id}' not found" });

            if (item.Kind != AttachmentKind.Audio)
                return Results.BadRequest(new { error =
                    "this attachment is not audio — record with ● or add audio first" });

            if (!store.TryGetData(id, out var data) || data is null)
                return Results.NotFound(new { error = $"attachment '{id}' not found" });

            // Review NIT-3: a 0-byte audio attachment must answer the honest 400 (the
            // /voice/transcribe precedent) — feeding empty bytes to the sidecar would
            // throw ArgumentException inside VoiceSidecarClient and surface as an
            // unhandled 500.
            if (data.Length == 0)
                return Results.BadRequest(new { error =
                    "audio attachment is empty — nothing to transcribe" });

            try
            {
                // RAM-only (§6.1): the store bytes feed the sidecar directly; nothing here
                // writes the audio (or the transcript) to disk. The gated path measures the
                // energy FIRST — a silent capture (muted mic / wrong default device) answers
                // {silent:true} instead of a misleading empty transcript (2026-12-25 fix).
                // Wave 1 addendum (2026-12-25): STT language default is auto
                // (engine detection) — the shared DefaultLanguage stays TTS-only.
                var transcript = await voice.TranscribeAudioAsync(data, voice.SttDefaultLanguage, ct)
                    .ConfigureAwait(false);

                // §6.1 Wave 3a: transcribing an attachment is a user interaction —
                // TEXT-FREE label (the transcript never enters the worklog JSONL).
                if (interaction is not null)
                    await interaction.LogAsync(WorklogEntryRecord.KindInteraction,
                        "voice: attachment transcribed");

                return Results.Json(transcript); // {text, language, duration_s}
            }
            catch (VoiceSidecarException ex) when (ex.StatusCode is >= 400 and < 500)
            {
                return Results.Json(new { error = ex.Message },
                    statusCode: StatusCodes.Status400BadRequest);
            }
            catch (VoiceSidecarException ex) when (ex.StatusCode == 503)
            {
                return Results.Json(new { error = $"voice sidecar unavailable: {ex.Message}" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            catch (VoiceSidecarException)
            {
                return Results.Json(new { error = "voice sidecar failed" },
                    statusCode: StatusCodes.Status502BadGateway);
            }
            catch (ManagedProcessException ex)
            {
                return Results.Json(new { error = $"voice sidecar unavailable: {ex.Message}" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Defense-in-depth (review 2026-12-25, optional item): the never-throw
                // discipline of MapCaptureError — an unanticipated failure must answer
                // the honest 500 shape, never a raw ASP.NET 500 page.
                return Results.Json(new { error = $"transcription failed: {ex.Message}" },
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        });
    }

    /// <summary>
    /// Defense-in-depth filename sanitizer for the download endpoint: attachment ids
    /// are GUID-"N" hex by construction, but the download name must never carry path
    /// separators, control characters or quote tricks even if that invariant ever
    /// breaks. Allowed class: letters, digits, dot, dash, underscore; capped at 64
    /// characters (the id itself is 32).
    /// </summary>
    private static string SanitizeForFileName(string value)
    {
        var chars = value
            .Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
            .ToArray();
        var sanitized = new string(chars);
        return sanitized.Length <= 64 ? sanitized : sanitized[..64];
    }

    private static RecordingsStateDto StateOf(RecordingService recordings, MicOwnerArbiter? arbiter = null) =>
        new(recordings.IsRecording,
            Math.Round(recordings.Elapsed.TotalSeconds, 1),
            recordings.MaxSeconds,
            arbiter?.BullseyeActive ?? false);

    /// <summary>
    /// Region validation — the same rules as the legacy /api/capture/region endpoint
    /// (CaptureEndpoints.IsValid): finite coordinates within ±100 000 physical pixels,
    /// sides ≥ 8 px and ≤ 100 000 px. Non-finite JSON numbers (e.g. 1e999 → ∞) are
    /// rejected here, never handed to the capture provider.
    /// </summary>
    private static bool IsValidRegion(double x, double y, double width, double height)
    {
        const double limit = 100_000;
        const double minSide = 8;
        return double.IsFinite(x) && double.IsFinite(y) && Math.Abs(x) <= limit && Math.Abs(y) <= limit
            && width is >= minSide and <= limit && height is >= minSide and <= limit;
    }

    /// <summary>
    /// Maps the capture-flow errors onto the §9 shapes: mic-owner conflicts → 409,
    /// provider/device failures → 503, provider "already in progress" races → 409.
    /// N5 (Wave 2b review): the provider-conflict case matches the TYPED
    /// <see cref="MicrophoneConflictException"/> — no message sniffing. Anything
    /// unanticipated becomes a logged 500 (never-throw endpoints).
    /// </summary>
    private static IResult MapCaptureError(Exception ex, string flow)
    {
        switch (ex)
        {
            case MicOwnerConflictException conflict:
                return Results.Json(new { error = conflict.Message }, statusCode: StatusCodes.Status409Conflict);
            case AudioCaptureException audio:
                return Results.Json(new { error = audio.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
            case MicrophoneConflictException conflict:
                // a Talk/rolling session grabbed the provider between our check and the start
                return Results.Json(new { error = conflict.Message }, statusCode: StatusCodes.Status409Conflict);
            case TimeoutException:
                return Results.Json(new { error = $"the {flow} did not finalize in time" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            default:
                return Results.Json(new { error = $"{flow} failed: {ex.Message}" },
                    statusCode: StatusCodes.Status500InternalServerError);
        }
    }
}
