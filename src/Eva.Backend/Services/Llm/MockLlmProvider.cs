using System.Runtime.CompilerServices;
using Eva.Backend.Abstractions;

namespace Eva.Backend.Services.Llm;

/// <summary>
/// Deterministic mock LLM — echo + "mock" marker. Everything (tests, UI development,
/// demos) runs without models or cloud services (binding rule, MockProvider-first).
/// </summary>
public sealed class MockLlmProvider : ILlmProvider
{
    public LlmProviderInfo Info { get; } = new(
        Id: "mock",
        DisplayName: "Mock LLM",
        Models: ["mock-1"],
        SupportsStreaming: true,
        SupportsVision: false,
        IsLocal: true);

    public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
    {
        var text = Echo(request);
        return Task.FromResult(new LlmResponse(
            Text: text,
            ProviderId: Info.Id,
            ModelId: Info.Models[0],
            FinishReason: "stop",
            CreatedAt: DateTimeOffset.UtcNow));
    }

    public async IAsyncEnumerable<LlmChunk> StreamAsync(
        LlmRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var text = Echo(request);
        // Deterministic chunking: split into words so streaming consumers see >1 chunk.
        var words = text.Split(' ');
        for (var i = 0; i < words.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var piece = i == 0 ? words[i] : " " + words[i];
            var isFinal = i == words.Length - 1;
            yield return new LlmChunk(piece, IsFinal: isFinal, FinishReason: isFinal ? "stop" : null);
            await Task.Yield();
        }
    }

    private static string Echo(LlmRequest request)
    {
        var lastUser = request.Messages.LastOrDefault(m => m.Role == "user")?.Content
                       ?? request.Messages.LastOrDefault()?.Content
                       ?? string.Empty;
        return $"mock: {lastUser}".Trim();
    }
}
