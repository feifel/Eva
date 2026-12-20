namespace Eva.Backend.Abstractions;

/// <summary>LLM completion provider. Implementations: M365Graph, GitHubCopilot, OpenAiCompat, Mock (§6.3).</summary>
public interface ILlmProvider
{
    Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default);
    IAsyncEnumerable<LlmChunk> StreamAsync(LlmRequest request, CancellationToken ct = default);
    LlmProviderInfo Info { get; }
}
