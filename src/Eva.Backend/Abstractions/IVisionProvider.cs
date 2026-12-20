namespace Eva.Backend.Abstractions;

/// <summary>Structured VLM request (JSON schema per §6.1); downscaling is the caller's job.</summary>
public sealed record VisionRequest(byte[] ImageBytes, string Prompt, string? Context = null, string? ResponseSchemaJson = null);

/// <summary>Structured VLM answer.</summary>
public sealed record VisionResult(
    bool Ok,
    string? JsonText,
    IReadOnlyDictionary<string, string>? Fields,
    string? RawText,
    string? Error);

/// <summary>VLM provider (VisionPsy2 via llama-server in Phase 3+; mock until then).</summary>
public interface IVisionProvider
{
    Task<VisionResult> DescribeAsync(VisionRequest request, CancellationToken ct = default);
    bool IsAvailable { get; }
}
