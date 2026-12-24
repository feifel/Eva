using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Avalonia.Threading;
using Eva.Shell.ViewModels;

namespace Eva.Shell.Services;

/// <summary>The backend's test-token state; contains no token.</summary>
public sealed record M365TokenDto(string State, int Revision, string Instance, bool Open);

public interface IM365TokenApiClient
{
    /// <summary>POST /api/m365/test-token; null when the backend refuses the value.</summary>
    Task<M365TokenDto?> SetTokenAsync(string token, CancellationToken ct = default);
}

public sealed class M365TokenApiClient(HttpClient http) : IM365TokenApiClient
{
    public async Task<M365TokenDto?> SetTokenAsync(string token, CancellationToken ct = default)
    {
        using var response = await http.PostAsJsonAsync("/api/m365/test-token", new { token }, ct);
        if (response.StatusCode == HttpStatusCode.BadRequest)
            return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<M365TokenDto>(ct);
    }
}

/// <summary>
/// Follows <c>m365-token-state</c> on /api/events so the dialog reacts at once; started only
/// when the state snapshot shows the test mode (the poll stays the reconciliation path).
/// </summary>
public sealed class M365TokenEvents(ShellConfig config, TokenPromptViewModel prompt) : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    public void Start() => _loop ??= Task.Run(() => LoopAsync(_cts.Token));

    private async Task LoopAsync(CancellationToken ct)
    {
        using var http = new HttpClient { BaseAddress = config.BaseUrl, Timeout = Timeout.InfiniteTimeSpan };
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var response = await http.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead, ct);
                await foreach (var frame in SseReader.ReadFramesAsync(response.Content, ct))
                {
                    if (Parse(frame) is { } status)
                        await Dispatcher.UIThread.InvokeAsync(() => prompt.Apply(status));
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // backend restarting — reconnect below
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    internal static M365TokenDto? Parse(string frame)
    {
        try
        {
            using var json = JsonDocument.Parse(frame);
            return json.RootElement.GetProperty("type").GetString() == "m365-token-state"
                ? json.RootElement.GetProperty("payload").Deserialize<M365TokenDto>(JsonSerializerOptions.Web)
                : null;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    public void Dispose() => _cts.Cancel();
}
