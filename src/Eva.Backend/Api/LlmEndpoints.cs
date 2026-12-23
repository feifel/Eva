using Eva.Backend.Abstractions;
using Eva.Backend.Services.Llm;

namespace Eva.Backend.Api;

/// <summary>Device-flow data the user needs; never contains a token or the device code.</summary>
public sealed record GitHubSignInDto(string UserCode, string VerificationUri, DateTimeOffset ExpiresAt);

public sealed record GitHubStatusDto(
    bool ClientIdConfigured, bool SecretStoreAvailable, bool CliAvailable,
    bool SignedIn, string? Login, GitHubSignInDto? Pending, string? Error);

public sealed record LlmStatusDto(string Provider, string DisplayName, GitHubStatusDto GitHub);

/// <summary>
/// /api/llm — active provider and GitHub sign-in. Cross-origin calls are rejected by
/// <see cref="LocalOriginMiddleware"/> like every other endpoint (§9).
/// </summary>
public static class LlmEndpoints
{
    public static IEndpointRouteBuilder MapLlmApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/llm");

        api.MapGet("/status", (ILlmProvider provider, GitHubCopilotOptions options,
            GitHubAuthService auth, ICopilotRuntime runtime) =>
        {
            return Results.Json(new LlmStatusDto(provider.Info.Id, provider.Info.DisplayName, new GitHubStatusDto(
                options.ClientId is not null,
                auth.CanStoreTokens,
                runtime.IsAvailable,
                auth.IsSignedIn,
                auth.Login,
                auth.Pending is { } p ? ToDto(p) : null,
                auth.LastError)));
        });

        api.MapPost("/github/signin", async (GitHubAuthService auth, CancellationToken ct) =>
        {
            try
            {
                return Results.Json(ToDto(await auth.StartSignInAsync(ct)));
            }
            catch (GitHubAuthException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status409Conflict);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
            }
        });

        api.MapPost("/github/signout", (GitHubAuthService auth) =>
        {
            auth.SignOut();
            return Results.NoContent();
        });

        return app;
    }

    private static GitHubSignInDto ToDto(DeviceSignIn s) => new(s.UserCode, s.VerificationUri, s.ExpiresAt);
}
