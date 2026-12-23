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

    Task DiscardAsync(string attachmentId, CancellationToken ct = default);
}

/// <inheritdoc />
public sealed class CaptureApiClient(HttpClient http) : ICaptureApiClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<ScreenCaptureDto?> CaptureScreenAsync(CancellationToken ct = default)
    {
        using var response = await http.PostAsync("/api/capture/screen", null, ct);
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
