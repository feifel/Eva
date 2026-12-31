using System.Net.Http.Json;
using System.Text.Json;

namespace Eva.Shell.Services;

// Contract mirrors for the ▾ actions + icon row (§5.1/§5.2/§5.3/§5.6) — the shell
// consumes the same REST surface as the Blazor UI. Local records on purpose (thin
// client: no reference to Eva.Backend).

/// <summary>GET /api/llm/status — active provider + sign-in (⚙ settings display).</summary>
public sealed record LlmStatusDto(
    string Provider,
    string DisplayName,
    LlmGitHubStatusDto GitHub);

public sealed record LlmGitHubStatusDto(
    bool ClientIdConfigured,
    bool SecretStoreAvailable,
    bool CliAvailable,
    bool SignedIn,
    string? Login,
    string? Error);

/// <summary>POST /api/llm/refine response — <c>refined:false</c> keeps the ORIGINAL text
/// plus a <c>note</c> explaining the fallback (in-band 200, never 5xx).</summary>
public sealed record RefineResponseDto(string Text, bool Refined, string? Note);

/// <summary>
/// Prompt actions beyond chat (§5.2 ▾ dropdown): backlog counts for the icon row,
/// AI refine, todo quick-add, manual worklog entry, read-aloud.
/// </summary>
public interface IWidgetActionsApiClient
{
    /// <summary>GET /api/requests/counts — <c>{ "&lt;TaskType&gt;": backlog }</c> (§5.6).</summary>
    Task<IReadOnlyDictionary<string, int>> GetRequestCountsAsync(CancellationToken ct = default);

    /// <summary>GET /api/llm/status — provider + sign-in state (settings popup).</summary>
    Task<LlmStatusDto> GetLlmStatusAsync(CancellationToken ct = default);

    /// <summary>POST /api/llm/refine — bounded LLM rewrite; ids ride as context, never consumed.</summary>
    Task<RefineResponseDto> RefineAsync(string text, IReadOnlyList<string>? attachmentIds, CancellationToken ct = default);

    /// <summary>POST /api/todos — quick-add from prompt + attachment ids (audio → honest 400).</summary>
    Task CreateTodoAsync(string title, string? body, IReadOnlyList<string>? attachmentIds, CancellationToken ct = default);

    /// <summary>POST /api/worklog — manual entry; jiraTicket optional (§6.1).</summary>
    Task CreateWorklogAsync(string text, string? jiraTicket, CancellationToken ct = default);

    /// <summary>POST /api/voice/speak — streaming TTS playback (read-aloud, §6.5). No
    /// language/voice is sent: the backend uses the shared <c>voice:language</c> and
    /// <c>voice:name</c> settings.</summary>
    Task SpeakAsync(string input, CancellationToken ct = default);
}

/// <inheritdoc />
public sealed class WidgetActionsApiClient(HttpClient http) : IWidgetActionsApiClient
{
    public async Task<IReadOnlyDictionary<string, int>> GetRequestCountsAsync(CancellationToken ct = default)
    {
        var counts = await http.GetFromJsonAsync<Dictionary<string, int>>(
            "/api/requests/counts", ApiErrors.Json, ct);
        return counts ?? new Dictionary<string, int>();
    }

    public async Task<LlmStatusDto> GetLlmStatusAsync(CancellationToken ct = default)
    {
        using var response = await http.GetAsync("/api/llm/status", ct);
        return await ApiErrors.ReadAsync<LlmStatusDto>(response, ct);
    }

    public async Task<RefineResponseDto> RefineAsync(
        string text, IReadOnlyList<string>? attachmentIds, CancellationToken ct = default)
    {
        using var response = await http.PostAsJsonAsync(
            "/api/llm/refine", new { text, attachmentIds }, ApiErrors.Json, ct);
        return await ApiErrors.ReadAsync<RefineResponseDto>(response, ct);
    }

    public async Task CreateTodoAsync(
        string title, string? body, IReadOnlyList<string>? attachmentIds, CancellationToken ct = default)
    {
        using var response = await http.PostAsJsonAsync("/api/todos",
            new { title, body, attachmentIds }, ApiErrors.Json, ct);
        await ApiErrors.EnsureSuccessAsync(response, ct);
    }

    public async Task CreateWorklogAsync(string text, string? jiraTicket, CancellationToken ct = default)
    {
        using var response = await http.PostAsJsonAsync("/api/worklog",
            new { text, jiraTicket }, ApiErrors.Json, ct);
        await ApiErrors.EnsureSuccessAsync(response, ct);
    }

    public async Task SpeakAsync(string input, CancellationToken ct = default)
    {
        using var response = await http.PostAsJsonAsync("/api/voice/speak",
            new { input, stream = true, play = true }, ApiErrors.Json, ct);
        await ApiErrors.EnsureSuccessAsync(response, ct);
    }
}