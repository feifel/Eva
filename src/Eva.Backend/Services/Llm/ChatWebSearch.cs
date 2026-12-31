using System.Runtime.CompilerServices;
using System.Text;
using Eva.Backend.Abstractions;

namespace Eva.Backend.Services.Llm;

internal static class ChatWebSearch
{
    internal static CancellationTokenSource StartDeadline(CancellationToken ct, TimeSpan? timeout = null)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(90));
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
        while (await MoveNextAsync(stream, ct, turn.WebFetch is not null).ConfigureAwait(false))
            yield return new LlmChunk(stream.Current, IsFinal: false);
        yield return new LlmChunk(null, IsFinal: true, FinishReason: "stop");
    }

    private static async ValueTask<bool> MoveNextAsync(IAsyncEnumerator<string> stream, CancellationToken ct, bool fetch)
    {
        try
        {
            return await stream.MoveNextAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(fetch ? "The web-fetch chat turn timed out." : "The web-search chat turn timed out.");
        }
        catch (CopilotSearchCliVersionException) { throw; } // Locally authored, no process output.
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // CLI/model diagnostics can echo query text, headers or provider credentials.
            throw new InvalidOperationException(fetch ? "The web-fetch chat turn failed. Check the chat provider and Copilot CLI configuration." :
                "The web-search chat turn failed. Check the search provider and Copilot CLI configuration.");
        }
    }
}

/// <summary>Leaves normal OpenAI-compatible requests on the original HTTP path.</summary>
internal sealed class StrataWebSearchProvider(
    ILlmProvider plain, OpenAiCompatOptions options, ICopilotRuntime? runtime, TavilySearchClient? tavily,
    ICopilotRuntime? fetchRuntime = null) : ILlmProvider, IChatWebSearchCapability, IChatWebFetchCapability
{
    internal static bool CanConfigure(bool linux, bool enabled, string baseUrl, bool hasKey) =>
        linux && enabled && hasKey && IsPrivateEndpoint(baseUrl);

    internal static bool IsPrivateEndpoint(string baseUrl) =>
        StrataOpenAiRelay.TryGetUpstream(baseUrl, out _);

    internal static bool CanConfigureFetch(bool linux, bool enabled, string baseUrl) =>
        linux && enabled && IsPrivateEndpoint(baseUrl);

    public bool SupportsWebSearch => OperatingSystem.IsLinux() && IsPrivateEndpoint(options.BaseUrl) &&
        tavily is not null && runtime is { IsAvailable: true };
    public bool SupportsWebFetch => CanConfigureFetch(OperatingSystem.IsLinux(), true, options.BaseUrl) &&
        fetchRuntime is { IsAvailable: true };
    public LlmProviderInfo Info => plain.Info;

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
    {
        if (!request.WebSearch && request.WebFetchUrl is null)
            return await plain.CompleteAsync(request, ct).ConfigureAwait(false);
        var text = new StringBuilder();
        await foreach (var chunk in StreamAsync(request, ct).ConfigureAwait(false))
            text.Append(chunk.Text);
        return new LlmResponse(text.ToString(), Info.Id, options.Model, "stop", DateTimeOffset.UtcNow);
    }

    public async IAsyncEnumerable<LlmChunk> StreamAsync(
        LlmRequest request, [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (request.WebFetchUrl is not null)
        {
            var fetch = ApprovedWebFetch.ForTurn(request, SupportsWebFetch);
            using var fetchDeadline = ChatWebSearch.StartDeadline(ct);
            var fetchTurn = GitHubCopilotProvider.BuildTurn(request, options.Model, token: null) with
            {
                Byok = options,
                WebFetch = fetch,
            };
            await foreach (var chunk in ChatWebSearch.StreamAsync(fetchRuntime!, fetchTurn, fetchDeadline.Token, ct).ConfigureAwait(false))
                yield return chunk;
            yield break;
        }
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
        await foreach (var chunk in ChatWebSearch.StreamAsync(runtime!, turn, deadline.Token, ct).ConfigureAwait(false))
            yield return chunk;
    }
}
