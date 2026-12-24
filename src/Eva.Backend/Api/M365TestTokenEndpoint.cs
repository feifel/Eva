using System.Text.Json;
using Eva.Backend.Services.M365;

namespace Eva.Backend.Api;

/// <summary>
/// TEMPORARY TEST MODE only (§6.4): <c>POST /api/m365/test-token</c>, write-only. Protected by
/// the loopback bind and <see cref="LocalOriginMiddleware"/>; there is no local API token yet
/// (§9), so another local process could set a token.
/// </summary>
public static class M365TestTokenEndpoint
{
    private const int MaxBodyBytes = GraphExplorerTokenAuth.MaxTokenLength + 1024;

    public static IEndpointRouteBuilder MapM365TestTokenApi(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/m365/test-token", async (
            HttpRequest request, IM365Auth registered, GraphClient graph, CancellationToken ct) =>
        {
            var auth = (GraphExplorerTokenAuth)registered; // mapped only in this mode
            if (!auth.SetToken(await ReadTokenAsync(request, ct)))
                return Results.BadRequest(new { error = "a token is required" });
            graph.ClearAuthErrors();

            // One harmless call; only its status matters (GraphClient reports it to the auth).
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                using var _ = await graph.SendAsync(HttpMethod.Get, "v1.0/me", null, ["User.Read"], deadline.Token);
            }
            catch (Exception ex) when (ex is M365AuthException or M365GraphException or HttpRequestException ||
                                       ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                // 401 → rejected; anything else leaves the token "unverified".
            }
            return Results.Json(auth.Status);
        });
        return app;
    }

    /// <summary><c>{"token":"…"}</c>, bounded. Parse errors are swallowed: they can quote input.</summary>
    private static async Task<string?> ReadTokenAsync(HttpRequest request, CancellationToken ct)
    {
        if (!request.HasJsonContentType() || request.ContentLength > MaxBodyBytes)
            return null;
        var buffer = new byte[MaxBodyBytes + 1];
        var read = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        if (read > MaxBodyBytes)
            return null;
        try
        {
            using var json = JsonDocument.Parse(buffer.AsMemory(0, read));
            return json.RootElement.ValueKind == JsonValueKind.Object &&
                   json.RootElement.TryGetProperty("token", out var token) && token.ValueKind == JsonValueKind.String
                ? token.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
