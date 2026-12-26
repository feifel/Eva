namespace Eva.Backend.Abstractions;

/// <summary>
/// One image as RAM bytes + MIME type. Images live in RAM for the current turn only —
/// they are never persisted unless the user explicitly attaches one via a §5.3
/// template/button (§6.1 privacy rules, §9 security, §16 decision).
/// </summary>
public sealed record ImageInput(byte[] Bytes, string MimeType);

/// <summary>
/// Worklog-style VLM classification result — the §6.1 stage-1 schema:
/// <c>project</c>/<c>task</c> (nullable), <c>activity</c> (one of the seven taxonomy
/// values), <c>confidence</c> in [0, 1] and a short English <c>summary</c>.
/// </summary>
public sealed record VisionClassification(
    string? Project,
    string? Task,
    string Activity,
    double Confidence,
    string Summary);

/// <summary>
/// Raised when the vision pipeline cannot produce an answer: the local model server
/// could not be reached/started, the endpoint answered with an error, or the model's
/// output did not match the expected schema. Carries a user-presentable message.
/// </summary>
public sealed class VisionException(string message, Exception? inner = null)
    : Exception(message, inner);

/// <summary>
/// Vision provider (§6.3: the vision path always runs through a local llama-server —
/// VisionPsy2 via <c>OpenAiCompat</c>-style chat completions; identical on every
/// platform). Two operations per §5.3:
/// <list type="bullet">
///   <item><see cref="ClassifyAsync"/> — worklog stage-1 classification (§6.1 schema,
///     Phase 4 consumer).</item>
///   <item><see cref="ExtractTextAsync"/> — template 6 "Extract the text from the
///     Screenshot" → Markdown.</item>
/// </list>
/// Implementations must be lazy: nothing spawns until the first call, so the app runs
/// fully on <see cref="MockVisionProvider"/> without any model (§13 MockProvider
/// discipline). Downscaling to ≤1024 px long edge (§5.2) happens inside the pipeline.
/// </summary>
public interface IVisionProvider
{
    /// <summary>Classifies a screenshot into the §6.1 worklog schema (JSON mode).</summary>
    Task<VisionClassification> ClassifyAsync(ImageInput image, CancellationToken ct = default);

    /// <summary>Extracts the visible text of a screenshot as Markdown (template 6).</summary>
    Task<string> ExtractTextAsync(ImageInput image, CancellationToken ct = default);

    /// <summary>
    /// True when the vision pipeline is configured and usable. False on the mock
    /// fallback (vision disabled) — consumers then degrade to the plain LLM path.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// True when chat image turns are answered by this vision provider (the VLM
    /// extraction IS the chat answer, <c>vision:useLocalVisionOnly=true</c>). False
    /// for background-only vision (<c>vision:backgroundEnabled=true</c>): the local
    /// VisionPsy2 still classifies worklog/idle screenshots, while chat images flow to
    /// the configured (vision-capable) LLM provider.
    /// </summary>
    bool HandlesChatImages => IsAvailable;
}
