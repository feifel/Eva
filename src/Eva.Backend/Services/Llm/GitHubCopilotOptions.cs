using Microsoft.Extensions.Configuration;

namespace Eva.Backend.Services.Llm;

/// <summary>
/// `llm:githubCopilot:*`. <see cref="ClientId"/> is the client id of an OAuth app the user
/// (or their organisation) registered with device flow enabled — Eva ships none and never
/// borrows another application's. <see cref="BackgroundCalls"/> (default off) lets Eva's own
/// background tasks send data to Copilot, not only chat turns the user starts.
/// </summary>
public sealed record GitHubCopilotOptions(
    string? ClientId = null,
    string? Model = null,
    string? CliPath = null,
    string Scope = "read:user",
    bool BackgroundCalls = false,
    int IdleTimeoutSeconds = 120,
    bool WebSearchEnabled = false,
    bool WebFetchEnabled = false)
{
    public static GitHubCopilotOptions Bind(IConfiguration configuration)
    {
        string? Value(string key) =>
            configuration["llm:githubCopilot:" + key] is { } v && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

        return new GitHubCopilotOptions(
            ClientId: Value("clientId"),
            Model: Value("model"),
            CliPath: Value("cliPath"),
            Scope: Value("scope") ?? "read:user",
            BackgroundCalls: bool.TryParse(Value("backgroundCalls"), out var background) && background,
            IdleTimeoutSeconds: int.TryParse(Value("idleTimeoutSeconds"), out var idle) && idle > 0 ? idle : 120,
            WebSearchEnabled: bool.TryParse(Value("webSearchEnabled"), out var search) && search,
            WebFetchEnabled: bool.TryParse(Value("webFetchEnabled"), out var fetch) && fetch);
    }
}
