using Eva.Backend.Abstractions;

namespace Eva.Backend.Services.Vision;

/// <summary>
/// Deterministic mock vision — canned classification + extraction, no model server,
/// no pixels touched beyond a sanity check (§13 MockProvider discipline: tests, UI
/// development and demos run without models). Constructed with <c>available: false</c>
/// when vision is disabled — consumers (ChatService) then degrade to the plain LLM
/// path and nothing ever spawns.
/// </summary>
public sealed class MockVisionProvider : IVisionProvider
{
    public MockVisionProvider(bool available = true)
    {
        IsAvailable = available;
    }

    public bool IsAvailable { get; }

    public Task<VisionClassification> ClassifyAsync(ImageInput image, CancellationToken ct = default)
    {
        RequireImage(image);
        return Task.FromResult(new VisionClassification(
            Project: "mock-project",
            Task: null,
            Activity: "coding",
            Confidence: 0.9,
            Summary: "mock: screenshot classified without a model (vision pipeline inactive)"));
    }

    public Task<string> ExtractTextAsync(ImageInput image, CancellationToken ct = default)
    {
        RequireImage(image);
        return Task.FromResult(
            "# Mock extraction\n\nMock text extracted from the attached screenshot (no model loaded).");
    }

    private static void RequireImage(ImageInput image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.Bytes is null || image.Bytes.Length == 0)
            throw new VisionException("vision image is empty");
    }
}
