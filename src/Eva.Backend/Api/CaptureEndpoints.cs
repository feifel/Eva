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
        app.MapGet("/api/capture", (IScreenCaptureProvider screen) =>
            Results.Json(new { available = screen.IsAvailable }));

        app.MapPost("/api/capture/screen", (
            IScreenCaptureProvider screen,
            CaptureOptions options,
            RamAttachmentStore store,
            ILoggerFactory loggers,
            CancellationToken ct) =>
            // User-facing capture: native screen resolution (2026-12-26, §16).
            CaptureAsync(() => screen.CaptureScreenAsync(options.AllMonitors,
                maxLongEdge: CaptureOptions.NativeLongEdge, ct: ct), store, loggers));

        // §5.2 Partial: the shell's overlay sends physical virtual-desktop pixels; the crop happens here.
        app.MapPost("/api/capture/region", async (
            EvaRectangle region,
            IScreenCaptureProvider screen,
            RamAttachmentStore store,
            ILoggerFactory loggers,
            CancellationToken ct) =>
        {
            if (!IsValid(region))
                return Results.BadRequest(new { error = "invalid region" });
            return await CaptureAsync(() => screen.CaptureRegionAsync(region, ct,
                CaptureOptions.NativeLongEdge), store, loggers);
        });

        app.MapDelete("/api/capture/{id}", (string id, RamAttachmentStore store) =>
            store.Remove(id) ? Results.NoContent() : Results.NotFound());
    }

    private static bool IsValid(EvaRectangle r)
    {
        const double limit = 100_000;
        return double.IsFinite(r.X) && double.IsFinite(r.Y) && Math.Abs(r.X) <= limit && Math.Abs(r.Y) <= limit
            && r.Width is >= MinRegionSide and <= limit && r.Height is >= MinRegionSide and <= limit;
    }

    private const int MinRegionSide = 8;

    private static async Task<IResult> CaptureAsync(
        Func<Task<CaptureResult>> capture, RamAttachmentStore store, ILoggerFactory loggers)
    {
        try
        {
            var shot = await capture();
            loggers.CreateLogger("Eva.Capture").LogInformation(
                "Screenshot attachment captured ({Width}x{Height}, RAM only)", shot.Width, shot.Height);
            return Results.Json(new ScreenCaptureDto(store.Add(shot), shot.Width, shot.Height, shot.PngBytes.Length));
        }
        catch (NotSupportedException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status501NotImplemented);
        }
        catch (RegionOutsideScreenException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            loggers.CreateLogger("Eva.Capture").LogWarning("screen capture failed: {Reason}", ex.Message);
            return Results.Json(new { error = "screen capture failed" }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
