using System.Runtime.CompilerServices;
using System.Text;
using Eva.Backend.Abstractions;

namespace Eva.Backend.Services.Llm;

internal static class ChatWebSearch
{
    internal static CancellationTokenSource StartDeadline(CancellationToken ct)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        return deadline;
    }

    internal static void ValidateRequest(LlmRequest request, bool available)
    {
        if (request.Background || request.Attachments is { Count: > 0 } ||
            request.Messages.LastOrDefault()?.Role != "user")
            throw new NotSupportedException("Web search requires a user-initiated text chat turn without attachments.");
        if (!available)
            throw new NotSupportedException("Web search is not available with the selected chat provider.");
    }

    internal static async IAsyncEnumerable<LlmChunk> StreamAsync(
        ICopilotRuntime runtime, CopilotTurn turn, CancellationToken deadline,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await using var stream = runtime.StreamAsync(turn, deadline).GetAsyncEnumerator(deadline);
        while (await MoveNextAsync(stream, ct).ConfigureAwait(false))
            yield return new LlmChunk(stream.Current, IsFinal: false);
        yield return new LlmChunk(null, IsFinal: true, FinishReason: "stop");
    }

    private static async ValueTask<bool> MoveNextAsync(IAsyncEnumerator<string> stream, CancellationToken ct)
    {
        try
        {
            return await stream.MoveNextAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("The web-search chat turn timed out.");
        }
        catch (CopilotSearchCliVersionException) { throw; } // Locally authored, no process output.
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // CLI/model diagnostics can echo query text, headers or provider credentials.
            throw new InvalidOperationException("The web-search chat turn failed. Check the search provider and Copilot CLI configuration.");
        }
    }
}

/// <summary>Leaves normal OpenAI-compatible requests on the original HTTP path.</summary>
internal sealed class StrataWebSearchProvider(
    ILlmProvider plain, OpenAiCompatOptions options, ICopilotRuntime runtime, TavilySearchClient tavily)
    : ILlmProvider, IChatWebSearchCapability
{
    internal static bool CanConfigure(bool linux, bool enabled, string baseUrl, bool hasKey) =>
        linux && enabled && hasKey && IsPrivateEndpoint(baseUrl);

    internal static bool IsPrivateEndpoint(string baseUrl) =>
        StrataOpenAiRelay.TryGetUpstream(baseUrl, out _);

    public bool SupportsWebSearch => OperatingSystem.IsLinux() && IsPrivateEndpoint(options.BaseUrl) && runtime.IsAvailable;
    public LlmProviderInfo Info => plain.Info;

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
    {
        if (!request.WebSearch)
            return await plain.CompleteAsync(request, ct).ConfigureAwait(false);
        var text = new StringBuilder();
        await foreach (var chunk in StreamAsync(request, ct).ConfigureAwait(false))
            text.Append(chunk.Text);
        return new LlmResponse(text.ToString(), Info.Id, options.Model, "stop", DateTimeOffset.UtcNow);
    }

    public async IAsyncEnumerable<LlmChunk> StreamAsync(
        LlmRequest request, [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (!request.WebSearch)
        {
            await foreach (var chunk in plain.StreamAsync(request, ct).ConfigureAwait(false))
                yield return chunk;
            yield break;
        }
        ChatWebSearch.ValidateRequest(request, SupportsWebSearch);
        using var deadline = ChatWebSearch.StartDeadline(ct);
        var turn = GitHubCopilotProvider.BuildTurn(request, options.Model, token: null) with
        {
            Byok = options,
            Tavily = tavily,
        };
        await foreach (var chunk in ChatWebSearch.StreamAsync(runtime, turn, deadline.Token, ct).ConfigureAwait(false))
            yield return chunk;
    }
}
