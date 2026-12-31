using System.Runtime.CompilerServices;
using System.Text;
using Eva.Backend.Abstractions;

namespace Eva.Backend.Services.Llm;

/// <summary>One stateless, text-only chat turn.</summary>
public sealed record CopilotTurn(
    string SystemPrompt,
    string Prompt,
    string? Model,
    string? Token,
    bool WebSearch = false)
{
    internal OpenAiCompatOptions? Byok { get; init; }
    internal TavilySearchClient? Tavily { get; init; }
    internal ApprovedWebFetch? WebFetch { get; init; }
}

/// <summary>A background call while the cloud provider's <c>backgroundCalls</c> opt-in is off.</summary>
public sealed class BackgroundLlmDisabledException(string provider, string setting)
    : InvalidOperationException($"Background calls to {provider} are off ({setting}).");

/// <summary>Seam over the Copilot SDK so the provider is testable without the CLI.</summary>
public interface ICopilotRuntime
{
    /// <summary>True when a Copilot CLI executable was found.</summary>
    bool IsAvailable { get; }

    /// <summary>Streams the answer's text deltas; throws on a runtime or service error.</summary>
    IAsyncEnumerable<string> StreamAsync(CopilotTurn turn, CancellationToken ct);
}

/// <summary>GitHub Copilot chat (§6.3), with a separate runtime for opted-in Windows search.</summary>
public sealed class GitHubCopilotProvider(
    GitHubCopilotOptions options, GitHubAuthService auth, ICopilotRuntime runtime,
    ICopilotRuntime? searchRuntime = null, ICopilotRuntime? fetchRuntime = null)
    : ILlmProvider, IChatWebSearchCapability, IChatWebFetchCapability
{
    public const string ProviderId = "github-copilot";

    private const string DefaultSystemPrompt = "You are Eva, a concise assistant for a software developer.";
    internal TimeSpan SearchTokenTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public bool SupportsWebSearch => IsWebSearchConfigured(OperatingSystem.IsWindows(), options) &&
        searchRuntime is { IsAvailable: true } && auth.CanStoreTokens && auth.CanSupplyToken;

    public bool SupportsWebFetch => IsWebFetchConfigured(OperatingSystem.IsWindows(), options) &&
        fetchRuntime is { IsAvailable: true } && auth.CanStoreTokens && auth.CanSupplyToken;

    internal static bool IsWebFetchConfigured(bool windows, GitHubCopilotOptions options) =>
        windows && options.WebFetchEnabled && !string.IsNullOrWhiteSpace(options.ClientId);

    public async Task<bool> CheckWebSearchAsync(CancellationToken ct) => SupportsWebSearch &&
        (searchRuntime is not SdkCopilotRuntime sdk || await sdk.CheckSearchCliAsync(ct).ConfigureAwait(false));

    internal static bool IsWebSearchConfigured(bool windows, GitHubCopilotOptions options) =>
        windows && options.WebSearchEnabled && !string.IsNullOrWhiteSpace(options.ClientId);

    public LlmProviderInfo Info { get; } = new(
        Id: ProviderId,
        DisplayName: "GitHub Copilot",
        Models: [options.Model ?? "default"],
        SupportsStreaming: true,
        SupportsVision: false,
        IsLocal: false);

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
    {
        var text = new StringBuilder();
        await foreach (var chunk in StreamAsync(request, ct).ConfigureAwait(false))
            text.Append(chunk.Text);
        return new LlmResponse(text.ToString(), ProviderId, Info.Models[0], "stop", DateTimeOffset.UtcNow);
    }

    public async IAsyncEnumerable<LlmChunk> StreamAsync(
        LlmRequest request, [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (request.WebFetchUrl is not null)
        {
            var fetch = ApprovedWebFetch.ForTurn(request, SupportsWebFetch);
            using var deadline = ChatWebSearch.StartDeadline(ct);
            var tokenForFetch = await GetWebToolTokenAsync(deadline.Token, ct, "web fetch").ConfigureAwait(false);
            var turn = BuildTurn(request, tokenForFetch) with { WebFetch = fetch };
            await foreach (var chunk in ChatWebSearch.StreamAsync(fetchRuntime!, turn, deadline.Token, ct)
                               .ConfigureAwait(false))
                yield return chunk;
            yield break;
        }
        if (request.WebSearch)
        {
            ChatWebSearch.ValidateRequest(request, await CheckWebSearchAsync(ct).ConfigureAwait(false));
            using var deadline = ChatWebSearch.StartDeadline(ct);
            var searchToken = await GetWebToolTokenAsync(deadline.Token, ct, "web search").ConfigureAwait(false);
            await foreach (var chunk in ChatWebSearch.StreamAsync(searchRuntime!, BuildTurn(request, searchToken), deadline.Token, ct)
                               .ConfigureAwait(false))
                yield return chunk;
            yield break;
        }

        if (request.Background && !options.BackgroundCalls)
            throw new BackgroundLlmDisabledException("GitHub Copilot", "llm:githubCopilot:backgroundCalls");
        // §6.1: the CLI's handling of image attachments cannot be proven RAM-only.
        if (request.Attachments?.Any(a => a.ImageBytes is { Length: > 0 }) == true)
            throw new NotSupportedException(
                "GitHub Copilot in Eva does not accept images — screenshots must not reach disk. Remove the image.");

        var token = await auth.GetAccessTokenAsync(ct).ConfigureAwait(false)
            ?? throw new GitHubAuthException("Not signed in to GitHub Copilot.");

        await foreach (var delta in runtime.StreamAsync(BuildTurn(request, token), ct).ConfigureAwait(false))
            yield return new LlmChunk(delta, IsFinal: false);
        yield return new LlmChunk(null, IsFinal: true, FinishReason: "stop");
    }

    private async Task<string> GetWebToolTokenAsync(CancellationToken turnDeadline, CancellationToken ct, string tool)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(turnDeadline);
        deadline.CancelAfter(SearchTokenTimeout);
        var tokenTask = auth.GetAccessTokenAsync(deadline.Token);
        try
        {
            return await tokenTask.WaitAsync(deadline.Token).ConfigureAwait(false)
                ?? throw new GitHubAuthException("Not signed in to GitHub Copilot.");
        }
        catch (OperationCanceledException)
        {
            // A refresh already on the wire continues under GitHubAuthService's HTTP timeout so
            // the rotated token is not lost. Observe any eventual failure without logging it.
            _ = tokenTask.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("GitHub Copilot sign-in did not respond in time.");
        }
        catch (Exception)
        {
            throw new GitHubAuthException($"Could not verify GitHub Copilot sign-in for {tool}. Sign in again and retry.");
        }
    }

    /// <summary>The SDK takes one prompt per turn, so earlier turns travel as a transcript.</summary>
    private CopilotTurn BuildTurn(LlmRequest request, string? token) =>
        BuildTurn(request, options.Model, token);

    internal static CopilotTurn BuildTurn(LlmRequest request, string? model, string? token)
    {
        var system = string.Join("\n\n",
            request.Messages.Where(m => m.Role == "system").Select(m => m.Content));
        var turns = request.Messages.Where(m => m.Role != "system").ToList();
        var prompt = turns.Count == 0 ? string.Empty : turns[^1].Content;
        if (turns.Count > 1)
        {
            var history = string.Join("\n\n", turns.Take(turns.Count - 1).Select(m => $"[{m.Role}]\n{m.Content}"));
            prompt = $"Conversation so far:\n\n{history}\n\nAnswer this new user message:\n\n{prompt}";
        }

        return new CopilotTurn(
            system.Length == 0 ? DefaultSystemPrompt : system,
            prompt,
            model,
            token,
            request.WebSearch);
    }
}
