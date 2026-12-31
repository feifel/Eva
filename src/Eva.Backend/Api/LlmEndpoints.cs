using Eva.Backend.Abstractions;
using Eva.Backend.Services.Attachments;
using Eva.Backend.Services.Llm;
using Microsoft.AspNetCore.Mvc;

namespace Eva.Backend.Api;

/// <summary>Device-flow data the user needs; never contains a token or the device code.</summary>
public sealed record GitHubSignInDto(string UserCode, string VerificationUri, DateTimeOffset ExpiresAt);

public sealed record GitHubStatusDto(
    bool ClientIdConfigured, bool SecretStoreAvailable, bool CliAvailable,
    bool SignedIn, string? Login, GitHubSignInDto? Pending, string? Error);

public sealed record LlmStatusDto(string Provider, string DisplayName, GitHubStatusDto GitHub,
    bool SupportsWebSearch = false, bool SupportsWebFetch = false);

/// <summary>
/// POST /api/llm/refine body (§5.2 ▾ "Refine the prompt text with AI", Wave 4-prep):
/// <paramref name="Text"/> ≤ 32 KB (over → honest 400); <paramref name="AttachmentIds"/>
/// are optional RAM attachment-list ids (§5.2) that ride along as provider context —
/// refine never consumes them (the prompt stays editable; the ids must still resolve
/// for the subsequent send).
/// </summary>
public sealed record RefineRequestDto(string Text, IReadOnlyList<string>? AttachmentIds = null);

/// <summary>
/// /api/llm — active provider and GitHub sign-in. Cross-origin calls are rejected by
/// <see cref="LocalOriginMiddleware"/> like every other endpoint (§9).
/// </summary>
public static class LlmEndpoints
{
    public static IEndpointRouteBuilder MapLlmApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/llm");

        api.MapGet("/status", async (ILlmProvider provider, GitHubCopilotOptions options,
            GitHubAuthService auth, ICopilotRuntime runtime, CancellationToken ct) =>
        {
            var supportsWebSearch = provider is IChatWebSearchCapability capability && await capability.CheckWebSearchAsync(ct);
            return Results.Json(new LlmStatusDto(provider.Info.Id, provider.Info.DisplayName, new GitHubStatusDto(
                options.ClientId is not null,
                auth.CanStoreTokens,
                runtime.IsAvailable,
                auth.IsSignedIn,
                auth.Login,
                auth.Pending is { } p ? ToDto(p) : null,
                auth.LastError), supportsWebSearch, provider is IChatWebFetchCapability { SupportsWebFetch: true }));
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

        // -- ▾ "Refine the prompt text with AI" (§5.2, Wave 4-prep) -------------------------
        //
        // Bounded LLM rewrite of the widget's prompt text. Response shape:
        //   success:  { "text": "<refined>", "refined": true }
        //   fallback: { "text": "<ORIGINAL>", "refined": false, "note": "<reason>" }
        // DECISION (documented): the fallback is an in-band 200 — the widget shows the
        // original either way and never has to handle a second error-shape for a pure
        // convenience feature. Attachment ids resolve from the RAM attachment list
        // (§5.2/§6.1 — bytes never leave the process); DECISION: refine does NOT
        // consume them — the prompt stays in the widget's input area and the same ids
        // must still resolve for the actual send (chat / add-to-todo).
        api.MapPost("/refine", async (
            [FromBody] RefineRequestDto dto,
            PromptRefineService refiner,
            AttachmentStore attachmentList,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(dto.Text))
                return Results.BadRequest(new { error = "text is required" });
            if (dto.Text.Length > PromptRefineService.MaxTextLength)
                return Results.BadRequest(new { error =
                        $"text exceeds the {PromptRefineService.MaxTextLength / 1024} KB limit" });

            var attachments = new List<LlmAttachment>();
            foreach (var attachmentId in dto.AttachmentIds ?? [])
            {
                if (!AttachmentResolution.TryResolve(
                        attachmentList, attachmentId, out var resolved, out var resolveError))
                    return Results.BadRequest(new { error = resolveError });
                attachments.Add(resolved);
            }

            var outcome = await refiner.RefineAsync(dto.Text, attachments, ct);
            return Results.Json(new
            {
                text = outcome.Text,
                refined = outcome.Refined,
                note = outcome.Note,
            });
        });

        return app;
    }

    private static GitHubSignInDto ToDto(DeviceSignIn s) => new(s.UserCode, s.VerificationUri, s.ExpiresAt);
}
