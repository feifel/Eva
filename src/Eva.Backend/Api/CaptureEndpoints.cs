using Eva.Backend.Abstractions;
using Eva.Backend.Services.Capture;

namespace Eva.Backend.Api;

/// <summary>A pending screenshot: metadata only — the pixels never leave the backend.</summary>
public sealed record ScreenCaptureDto(string AttachmentId, int Width, int Height, int SizeBytes);

/// <summary>§5.2 Screen attachment. Cross-origin callers are rejected by LocalOriginMiddleware (§9).</summary>
public static class CaptureEndpoints
{
    public static void MapCaptureApi(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/capture/screen", async (
            IScreenCaptureProvider screen,
            CaptureOptions options,
            RamAttachmentStore store,
            ILoggerFactory loggers,
            CancellationToken ct) =>
        {
            try
            {
                var shot = await screen.CaptureScreenAsync(options.AllMonitors, ct: ct);
                loggers.CreateLogger("Eva.Capture").LogInformation(
                    "Screenshot attachment captured ({Width}x{Height}, RAM only)", shot.Width, shot.Height);
                return Results.Json(new ScreenCaptureDto(store.Add(shot), shot.Width, shot.Height, shot.PngBytes.Length));
            }
            catch (NotSupportedException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status501NotImplemented);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                loggers.CreateLogger("Eva.Capture").LogWarning("screen capture failed: {Reason}", ex.Message);
                return Results.Json(new { error = "screen capture failed" }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        app.MapDelete("/api/capture/{id}", (string id, RamAttachmentStore store) =>
            store.Remove(id) ? Results.NoContent() : Results.NotFound());
    }
}
