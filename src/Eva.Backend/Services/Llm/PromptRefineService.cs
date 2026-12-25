using Eva.Backend.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Llm;

/// <summary>
/// The outcome of one refine request (§5.2 ▾ "Refine the prompt text with AI"):
/// <paramref name="Text"/> is the rewritten text on success and the ORIGINAL text on
/// the honest fallback; <paramref name="Refined"/> tells the two apart;
/// <paramref name="Note"/> explains the fallback (null on success).
/// </summary>
public sealed record RefineOutcome(string Text, bool Refined, string? Note = null);

/// <summary>
/// The bounded refine leg (Wave 4-prep, §5.2): the configured <see cref="ILlmProvider"/>
/// rewrites the widget's prompt text. 15 s bound — the SAME discipline as the other
/// inline LLM legs (todo proposals M2, wiki drafts): a hung provider must cost the
/// user at most this long.
///
/// FALLBACK DECISION (documented, Wave 4-prep): on ANY failure (timeout, provider
/// fault, empty answer) the endpoint returns 200 with the ORIGINAL text,
/// <c>refined:false</c> and an honest <c>note</c> — never a 5xx. The widget shows the
/// original either way (its contract), and an in-band degradation keeps the client's
/// single happy path (no second error-shape to handle for a feature that is pure
/// convenience). <see cref="OperationCanceledException"/> from the CALLER (client
/// disconnect) still propagates — it is never masked.
/// </summary>
public sealed class PromptRefineService
{
    /// <summary>Input cap for the refine text (characters) — over it → honest 400.</summary>
    public const int MaxTextLength = 32 * 1024;

    /// <summary>The bound on the inline LLM leg (15 s — todo-proposal/wiki-draft parity).</summary>
    public static readonly TimeSpan LlmTimeout = TimeSpan.FromSeconds(15);

    private readonly ILlmProvider _provider;
    private readonly ILogger<PromptRefineService> _logger;
    private readonly TimeSpan _llmTimeout;

    public PromptRefineService(
        ILlmProvider provider,
        ILogger<PromptRefineService>? logger = null,
        TimeSpan? llmTimeout = null)
    {
        _provider = provider;
        _logger = logger ?? NullLogger<PromptRefineService>.Instance;
        _llmTimeout = llmTimeout ?? LlmTimeout;
    }

    /// <summary>
    /// Refines <paramref name="text"/> (attachments ride as provider content parts).
    /// Never throws except caller cancellation — every failure degrades to the honest
    /// fallback (the original text + a note).
    /// </summary>
    public async Task<RefineOutcome> RefineAsync(
        string text,
        IReadOnlyList<LlmAttachment>? attachments = null,
        CancellationToken ct = default)
    {
        var request = new LlmRequest(
            [new LlmMessage("user", PromptRefinePrompts.Build(text))],
            attachments,
            Temperature: 0,
            Background: true);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_llmTimeout);

        try
        {
            var response = await _provider.CompleteAsync(request, timeout.Token);
            var refined = response.Text?.Trim();
            if (string.IsNullOrWhiteSpace(refined))
                return Fallback(text, "the model returned an empty answer");

            return new RefineOutcome(refined, Refined: true);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The linked timeout fired (not a caller disconnect) — degrade, never throw.
            _logger.LogWarning(
                "refine LLM leg timed out after {Seconds}s ({Provider}) — the original text is kept",
                _llmTimeout.TotalSeconds, _provider.Info.Id);
            return Fallback(text, $"the model did not answer within {_llmTimeout.TotalSeconds:0} seconds");
        }
        catch (OperationCanceledException)
        {
            throw; // caller disconnect — never mask it
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "refine LLM leg failed ({Provider}) — the original text is kept", _provider.Info.Id);
            return Fallback(text, "the model could not refine the text");
        }
    }

    private static RefineOutcome Fallback(string text, string reason) =>
        new(text, Refined: false, reason + " — the original text is unchanged");
}