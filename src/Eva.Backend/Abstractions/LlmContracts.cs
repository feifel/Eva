namespace Eva.Backend.Abstractions;

/// <summary>One chat message sent to an LLM provider.</summary>
public sealed record LlmMessage(string Role, string Content);

/// <summary>An attachment riding along with a prompt (RAM-only unless explicitly persisted, §6.1/§9).</summary>
public sealed record LlmAttachment(string Kind, string? Text = null, byte[]? ImageBytes = null, string? MimeType = null);

/// <summary>Request for <see cref="ILlmProvider.CompleteAsync"/>. <c>Background</c> marks calls Eva
/// makes on its own (voice extraction, todo proposals, wiki drafts) rather than as a chat turn.</summary>
public sealed record LlmRequest(
    IReadOnlyList<LlmMessage> Messages,
    IReadOnlyList<LlmAttachment>? Attachments = null,
    int? MaxTokens = null,
    double? Temperature = null,
    bool Background = false,
    bool WebSearch = false,
    string? WebFetchUrl = null);

/// <summary>Whether the selected provider can accept an explicitly opted-in text chat turn.</summary>
public interface IChatWebSearchCapability
{
    bool SupportsWebSearch { get; }
    Task<bool> CheckWebSearchAsync(CancellationToken ct) => Task.FromResult(SupportsWebSearch);
}

public interface IChatWebFetchCapability
{
    bool SupportsWebFetch { get; }
}

/// <summary>Non-streaming LLM answer.</summary>
public sealed record LlmResponse(
    string Text,
    string ProviderId,
    string ModelId,
    string FinishReason,
    DateTimeOffset CreatedAt);

/// <summary>One streamed piece of an LLM answer.</summary>
public sealed record LlmChunk(string? Text, bool IsFinal, string? FinishReason = null);

/// <summary>Provider metadata (name, models, capabilities).</summary>
public sealed record LlmProviderInfo(
    string Id,
    string DisplayName,
    IReadOnlyList<string> Models,
    bool SupportsStreaming,
    bool SupportsVision,
    bool IsLocal);
