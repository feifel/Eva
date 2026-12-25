using System.Runtime.CompilerServices;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Llm;

namespace Eva.Tests;

/// <summary>
/// Unit tests for the §5.2 ▾ "Refine the prompt text with AI" leg (Wave 4-prep):
/// the bounded LLM call, the honest fallback (original text + note, <c>refined:false</c>)
/// and the MockProvider marker dispatch (§13 — no models anywhere in this file).
/// </summary>
public sealed class PromptRefineTests
{
    // -- success path ----------------------------------------------------------------------------

    [Fact]
    public async Task Refine_ProviderAnswers_ReturnsTheRefinedText()
    {
        var llm = new StubLlmProvider { ResponseText = "  a cleaner prompt  " };
        var service = new PromptRefineService(llm);

        var outcome = await service.RefineAsync("  messy   prompt  ");

        Assert.True(outcome.Refined);
        Assert.Equal("a cleaner prompt", outcome.Text); // the service trims, never rewrites beyond the model
        Assert.Null(outcome.Note);
        Assert.Equal(1, llm.Calls);

        // The leg is a BACKGROUND call (voice/proposal/wiki-draft parity) at temperature 0,
        // carrying the refine marker so the mock path is reachable (§13).
        var request = Assert.Single(llm.Requests);
        Assert.True(request.Background);
        Assert.Equal(0, request.Temperature);
        Assert.Contains(PromptRefinePrompts.RequestMarker, request.Messages.Single(m => m.Role == "user").Content);
    }

    [Fact]
    public async Task Refine_AttachmentsRideTheRequest()
    {
        var llm = new StubLlmProvider { ResponseText = "refined" };
        var service = new PromptRefineService(llm);
        var attachments = new[]
        {
            new LlmAttachment("text", "attached context"),
            new LlmAttachment("image", ImageBytes: [1, 2, 3], MimeType: "image/png"),
        };

        await service.RefineAsync("prompt", attachments);

        var request = Assert.Single(llm.Requests);
        Assert.NotNull(request.Attachments);
        Assert.Equal(2, request.Attachments!.Count);
    }

    // -- the honest fallback (documented decision: in-band 200, never a 5xx) ----------------------

    [Fact]
    public async Task Refine_ProviderFaults_FallsBackToTheOriginalWithANote()
    {
        var llm = new StubLlmProvider { Fault = new HttpRequestException("provider down") };
        var service = new PromptRefineService(llm);

        var outcome = await service.RefineAsync("the original text");

        Assert.False(outcome.Refined);
        Assert.Equal("the original text", outcome.Text);
        Assert.NotNull(outcome.Note);
        Assert.Contains("unchanged", outcome.Note, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Refine_EmptyAnswer_FallsBackToTheOriginal()
    {
        var llm = new StubLlmProvider { ResponseText = "   " };
        var service = new PromptRefineService(llm);

        var outcome = await service.RefineAsync("the original text");

        Assert.False(outcome.Refined);
        Assert.Equal("the original text", outcome.Text);
        Assert.NotNull(outcome.Note);
    }

    [Fact]
    public async Task Refine_HangingProvider_TimesOutIntoTheFallback_Quickly()
    {
        var service = new PromptRefineService(new HangingLlmProvider(), llmTimeout: TimeSpan.FromMilliseconds(80));
        var started = DateTimeOffset.UtcNow;

        var outcome = await service.RefineAsync("the original text");

        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(5), "the bound must hold");
        Assert.False(outcome.Refined);
        Assert.Equal("the original text", outcome.Text);
        Assert.NotNull(outcome.Note);
        Assert.Contains("seconds", outcome.Note, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Refine_CallerCancellation_Propagates_NeverMasked()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var service = new PromptRefineService(new HangingLlmProvider(), llmTimeout: TimeSpan.FromSeconds(30));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.RefineAsync("the original text", ct: cts.Token));
    }

    // -- MockProvider parity (§13 — marker dispatch, deterministic formatting rewrite) ------------

    [Fact]
    public async Task Mock_RefineMarker_DeterministicFormattingRewrite()
    {
        var prompt = PromptRefinePrompts.Build("  hello\n\n\n  world  ");
        var response = await new MockLlmProvider().CompleteAsync(
            new LlmRequest([new LlmMessage("user", prompt)]));

        // trim every line, drop blank lines — honest, observable, never fabricates words.
        Assert.Equal("hello\nworld", response.Text);
    }

    [Fact]
    public async Task Mock_OrdinaryText_IsUntouchedByTheRefineDispatch()
    {
        var response = await new MockLlmProvider().CompleteAsync(
            new LlmRequest([new LlmMessage("user", "just a normal prompt")]));

        Assert.StartsWith("mock:", response.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Prompts_Extract_RoundTripsTheDelimitedText()
    {
        const string text = "keep <<<this>> and\n\nmore\nlines";
        var prompt = PromptRefinePrompts.Build(text);

        Assert.Equal(text, PromptRefinePrompts.Extract(prompt));
    }

    /// <summary>A provider that never answers — drives the timeout bound deterministically.</summary>
    private sealed class HangingLlmProvider : ILlmProvider
    {
        public LlmProviderInfo Info { get; } =
            new("hang", "Hanging LLM", ["hang-1"], SupportsStreaming: true, SupportsVision: false, IsLocal: true);

        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
        {
            var tcs = new TaskCompletionSource<LlmResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            ct.Register(() => tcs.TrySetCanceled(ct));
            return tcs.Task;
        }

        public async IAsyncEnumerable<LlmChunk> StreamAsync(
            LlmRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}