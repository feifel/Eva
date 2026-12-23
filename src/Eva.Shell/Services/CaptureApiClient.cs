using System.Net.Http.Json;
using System.Text.Json;

namespace Eva.Shell.Services;

/// <summary>A screenshot held by the backend (metadata only).</summary>
public sealed record ScreenCaptureDto(string AttachmentId, int Width, int Height, int SizeBytes);

/// <summary>§5.2 Screen button: the backend captures; the widget only holds the id.</summary>
public interface ICaptureApiClient
{
    /// <summary>Returns null when this platform has no screen capture.</summary>
    Task<ScreenCaptureDto?> CaptureScreenAsync(CancellationToken ct = default);

    /// <summary>Whether the backend can capture at all.</summary>
    Task<bool> IsAvailableAsync(CancellationToken ct = default);

    /// <summary>Crop of a physical-pixel region; null when unsupported.</summary>
    Task<ScreenCaptureDto?> CaptureRegionAsync(int x, int y, int width, int height, CancellationToken ct = default);

    Task DiscardAsync(string attachmentId, CancellationToken ct = default);
}

/// <inheritdoc />
public sealed class CaptureApiClient(HttpClient http) : ICaptureApiClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Availability(bool Available);

    public async Task<bool> IsAvailableAsync(CancellationToken ct = default) =>
        (await http.GetFromJsonAsync<Availability>("/api/capture", Json, ct))?.Available == true;

    public async Task<ScreenCaptureDto?> CaptureScreenAsync(CancellationToken ct = default)
    {
        using var response = await http.PostAsync("/api/capture/screen", null, ct);
        return await ReadAsync(response, ct);
    }

    public async Task<ScreenCaptureDto?> CaptureRegionAsync(
        int x, int y, int width, int height, CancellationToken ct = default)
    {
        using var response = await http.PostAsJsonAsync("/api/capture/region", new { x, y, width, height }, ct);
        return await ReadAsync(response, ct);
    }

    private static async Task<ScreenCaptureDto?> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode == System.Net.HttpStatusCode.NotImplemented)
            return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ScreenCaptureDto>(Json, ct);
    }

    public async Task DiscardAsync(string attachmentId, CancellationToken ct = default)
    {
        using var response = await http.DeleteAsync($"/api/capture/{Uri.EscapeDataString(attachmentId)}", ct);
    }
}
