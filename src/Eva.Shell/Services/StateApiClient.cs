using System.Net.Http.Json;
using System.Text.Json;

namespace Eva.Shell.Services;

/// <summary>Typed REST client over Microsoft.Extensions.Http (Polly-free Phase 1; the
/// polling service tolerates failures and shows the last known state + offline hint).</summary>
public sealed class StateApiClient : IStateApiClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;

    public StateApiClient(HttpClient http) => _http = http;

    public async Task<StateSnapshotDto> GetStateAsync(CancellationToken ct = default)
    {
        var snapshot = await _http.GetFromJsonAsync<StateSnapshotDto>("/api/state", Json, ct);
        return snapshot ?? throw new HttpRequestException("GET /api/state returned an empty body");
    }

    public async Task<RecordingStatusDto> SetScreenRecordingAsync(bool on, CancellationToken ct = default)
    {
        using var response = await _http.PostAsync(
            "/api/state/recording/screen",
            JsonContent.Create(new RecordingToggleDto(on), options: Json),
            ct);
        response.EnsureSuccessStatusCode();

        var status = await response.Content.ReadFromJsonAsync<RecordingStatusDto>(Json, ct);
        return status ?? throw new HttpRequestException("POST /api/state/recording/screen returned an empty body");
    }

    public async Task<AudioTodoDto> ToggleAudioTodoAsync(bool enabled, CancellationToken ct = default)
    {
        using var response = await _http.PostAsync(
            "/api/voice/todo-listen",
            JsonContent.Create(new AudioTodoToggleDto(enabled), options: Json),
            ct);
        response.EnsureSuccessStatusCode();

        var state = await response.Content.ReadFromJsonAsync<AudioTodoDto>(Json, ct);
        return state ?? throw new HttpRequestException("POST /api/voice/todo-listen returned an empty body");
    }
}
