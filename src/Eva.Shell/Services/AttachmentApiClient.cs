using System.Net.Http.Json;
using System.Text.Json;

namespace Eva.Shell.Services;

// Contract mirrors of the Wave-2a attachment/record/bullseye API (§5.2/§5.4) — the shell
// consumes exactly the same surface as the Blazor UI (AttachmentEndpoints.cs). Kept as
// local records on purpose: Eva.Shell must not reference Eva.Backend (thin client).
// METADATA ONLY — attachment bytes never leave the backend (§6.1).

/// <summary>One attachment-list item (GET /api/attachments, add/pick responses).</summary>
public sealed record AttachmentDto(string Id, string Kind, DateTimeOffset CreatedAt, long SizeBytes, string Source);

/// <summary>GET /api/recordings/state — red ● data (§5.4): live, elapsed, cap, bullseye.</summary>
public sealed record RecordingsStateDto(
    bool Recording,
    double ElapsedSeconds,
    int MaxSeconds,
    bool BullseyeActive);

/// <summary>GET /api/bullseye/cache row — one cached ring item (id/kind/age/size).</summary>
public sealed record BullseyeCacheItemDto(
    string Id,
    string Kind,
    DateTimeOffset CreatedAt,
    double AgeSeconds,
    long SizeBytes,
    double? DurationSeconds = null);

/// <summary>
/// §5.2 capture &amp; attachment surface: RAM attachment list, ● record, ◎ bullseye.
/// Non-success answers throw <see cref="ApiException"/> with the backend's message.
/// </summary>
public interface IAttachmentApiClient
{
    /// <summary>GET /api/attachments — current attachment list (metadata only).</summary>
    Task<IReadOnlyList<AttachmentDto>> ListAsync(CancellationToken ct = default);

    /// <summary>DELETE /api/attachments/{id} — 204; 404 when already gone (tolerated).</summary>
    Task RemoveAsync(string attachmentId, CancellationToken ct = default);

    /// <summary>POST /api/attachments/text — clipboard text into the list (cap → 400).</summary>
    Task<AttachmentDto> AddTextAsync(string text, CancellationToken ct = default);

    /// <summary>POST /api/capture/screenshot — full-screen capture → attachment.</summary>
    Task<AttachmentDto> TakeScreenshotAsync(CancellationToken ct = default);

    /// <summary>POST /api/capture/screenshot-region — Partial Screenshot (§5.2): the
    /// region overlay's rectangle (PHYSICAL virtual-desktop pixels; X/Y may be negative
    /// on multi-monitor) → image attachment. 400 invalid/outside-screen, 501 not
    /// implemented, 503 capture failed — all as ApiException with the backend's message.</summary>
    Task<AttachmentDto> TakePartialScreenshotAsync(
        int x, int y, int width, int height, CancellationToken ct = default);

    /// <summary>GET /api/recordings/state — recording + bullseye indicator data.</summary>
    Task<RecordingsStateDto> GetRecordingStateAsync(CancellationToken ct = default);

    /// <summary>POST /api/recordings/start — 409 while another mic owner is active.</summary>
    Task<RecordingsStateDto> StartRecordingAsync(CancellationToken ct = default);

    /// <summary>POST /api/recordings/stop — finalize → audio attachment.</summary>
    Task<AttachmentDto> StopRecordingAsync(CancellationToken ct = default);

    /// <summary>POST /api/bullseye/start — 409 against a live ● record.</summary>
    Task StartBullseyeAsync(CancellationToken ct = default);

    /// <summary>POST /api/bullseye/stop.</summary>
    Task StopBullseyeAsync(CancellationToken ct = default);

    /// <summary>GET /api/bullseye/cache — cached ring items (audio + screenshots).</summary>
    Task<IReadOnlyList<BullseyeCacheItemDto>> GetBullseyeCacheAsync(CancellationToken ct = default);

    /// <summary>POST /api/bullseye/pick — cache item into the attachment list (item stays).</summary>
    Task<AttachmentDto> PickFromBullseyeAsync(string cacheItemId, CancellationToken ct = default);
}

/// <inheritdoc />
public sealed class AttachmentApiClient(HttpClient http) : IAttachmentApiClient
{
    public async Task<IReadOnlyList<AttachmentDto>> ListAsync(CancellationToken ct = default)
    {
        var items = await http.GetFromJsonAsync<List<AttachmentDto>>("/api/attachments", ApiErrors.Json, ct);
        return items ?? [];
    }

    public async Task RemoveAsync(string attachmentId, CancellationToken ct = default)
    {
        using var response = await http.DeleteAsync($"/api/attachments/{Uri.EscapeDataString(attachmentId)}", ct);
        // 404 = already gone (consumed elsewhere / expired) — the list refresh settles it.
        if (!response.IsSuccessStatusCode && response.StatusCode != System.Net.HttpStatusCode.NotFound)
            throw await ApiErrors.ToExceptionAsync(response, ct);
    }

    public async Task<AttachmentDto> AddTextAsync(string text, CancellationToken ct = default)
    {
        using var response = await http.PostAsJsonAsync("/api/attachments/text", new { text }, ct);
        return await ApiErrors.ReadAsync<AttachmentDto>(response, ct);
    }

    public async Task<AttachmentDto> TakeScreenshotAsync(CancellationToken ct = default)
    {
        using var response = await http.PostAsync("/api/capture/screenshot", content: null, ct);
        return await ApiErrors.ReadAsync<AttachmentDto>(response, ct);
    }

    public async Task<AttachmentDto> TakePartialScreenshotAsync(
        int x, int y, int width, int height, CancellationToken ct = default)
    {
        // The region response (ScreenshotAttachmentDto) is a SUPERSET of AttachmentDto —
        // the extra width/height are ignored by the record deserializer. Failure bodies
        // are always {"error": …} → ApiErrors surfaces the backend's message + status.
        using var response = await http.PostAsJsonAsync(
            "/api/capture/screenshot-region", new { x, y, width, height }, ct);
        return await ApiErrors.ReadAsync<AttachmentDto>(response, ct);
    }

    public async Task<RecordingsStateDto> GetRecordingStateAsync(CancellationToken ct = default)
    {
        using var response = await http.GetAsync("/api/recordings/state", ct);
        return await ApiErrors.ReadAsync<RecordingsStateDto>(response, ct);
    }

    public async Task<RecordingsStateDto> StartRecordingAsync(CancellationToken ct = default)
    {
        using var response = await http.PostAsync("/api/recordings/start", content: null, ct);
        return await ApiErrors.ReadAsync<RecordingsStateDto>(response, ct);
    }

    public async Task<AttachmentDto> StopRecordingAsync(CancellationToken ct = default)
    {
        using var response = await http.PostAsync("/api/recordings/stop", content: null, ct);
        return await ApiErrors.ReadAsync<AttachmentDto>(response, ct);
    }

    public async Task StartBullseyeAsync(CancellationToken ct = default)
    {
        using var response = await http.PostAsync("/api/bullseye/start", content: null, ct);
        await ApiErrors.EnsureSuccessAsync(response, ct);
    }

    public async Task StopBullseyeAsync(CancellationToken ct = default)
    {
        using var response = await http.PostAsync("/api/bullseye/stop", content: null, ct);
        await ApiErrors.EnsureSuccessAsync(response, ct);
    }

    public async Task<IReadOnlyList<BullseyeCacheItemDto>> GetBullseyeCacheAsync(CancellationToken ct = default)
    {
        var items = await http.GetFromJsonAsync<List<BullseyeCacheItemDto>>(
            "/api/bullseye/cache", ApiErrors.Json, ct);
        return items ?? [];
    }

    public async Task<AttachmentDto> PickFromBullseyeAsync(string cacheItemId, CancellationToken ct = default)
    {
        using var response = await http.PostAsJsonAsync("/api/bullseye/pick", new { id = cacheItemId }, ct);
        return await ApiErrors.ReadAsync<AttachmentDto>(response, ct);
    }
}