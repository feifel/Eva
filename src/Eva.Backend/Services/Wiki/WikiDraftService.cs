using Eva.Backend.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Wiki;

/// <summary>Everything the draft flow needs from the calling turn (ChatService).</summary>
/// <param name="RenderedTemplate">The template body ALREADY rendered
/// (TemplateRenderer — {wiki_context}/{text}/{screenshot}/{prompt} substituted).</param>
/// <param name="UserText">The raw turn text.</param>
/// <param name="SourceContext">Provenance note for the inbox proposal (conversation
/// id + attachment summary) — capped by the writer at
/// <see cref="WikiLimits.MaxSourceContextLength"/>.</param>
public sealed record WikiDraftRequest(string RenderedTemplate, string? UserText, string? SourceContext = null);

/// <summary>The result of one wiki draft turn.</summary>
/// <param name="Parsed">True when the LLM answer passed the strict parse (confidence
/// 1.0); false when the deterministic fallback fired (confidence null).</param>
public sealed record WikiDraftOutcome(
    WikiDraft Draft,
    string Preview,
    bool Parsed,
    double? Confidence,
    string InboxId,
    string InboxPath);

/// <summary>
/// The template-3 pipeline (§5.5 tab 4: "LLM drafts a Markdown knowledge entry →
/// preview → save as a pending proposal in the Wiki inbox"): calls the configured
/// <see cref="ILlmProvider"/> with the strict-JSON draft prompt, parses the answer
/// (or falls back deterministically), writes the inbox proposal durably (ONE commit,
/// <c>wiki/inbox/</c> only, prefix-verified) and returns the readable preview the
/// chat client renders.
///
/// Bounded by contract (Phase-5 review M2 pattern): the LLM leg runs on a linked CTS
/// capped at <see cref="DefaultLlmTimeout"/> (15 s) — a hung provider costs at most
/// that long before the deterministic fallback STILL creates the inbox proposal. A
/// wiki draft turn never hangs the chat and never ends without a proposal.
/// </summary>
public sealed class WikiDraftService
{
    /// <summary>Default bound on the inline LLM leg (same discipline as
    /// <see cref="Services.Todos.TodoProposalService"/>).</summary>
    public static readonly TimeSpan DefaultLlmTimeout = TimeSpan.FromSeconds(15);

    private readonly ILlmProvider _provider;
    private readonly WikiService _wiki;
    private readonly ILogger<WikiDraftService> _logger;
    private readonly TimeSpan _llmTimeout;
    private readonly Func<DateTimeOffset> _clock;

    public WikiDraftService(
        ILlmProvider provider,
        WikiService wiki,
        ILogger<WikiDraftService>? logger = null,
        TimeSpan? llmTimeout = null,
        Func<DateTimeOffset>? clock = null)
    {
        _provider = provider;
        _wiki = wiki;
        _logger = logger ?? NullLogger<WikiDraftService>.Instance;
        _llmTimeout = llmTimeout ?? DefaultLlmTimeout;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>Runs one draft turn end-to-end (never throws except caller
    /// cancellation; provider faults and parse failures degrade to the fallback).</summary>
    public async Task<WikiDraftOutcome> GenerateAsync(WikiDraftRequest request, CancellationToken ct = default)
    {
        WikiDraft draft;
        bool parsed;

        string? rawText = null;
        try
        {
            var prompt = WikiDraftPrompts.Build(request.RenderedTemplate, request.UserText);
            var llmRequest = new LlmRequest(
                Messages: [new LlmMessage("user", prompt)],
                Temperature: 0, Background: true);

            // M2 discipline: bound the inline LLM leg — on timeout (linked CTS fires,
            // caller token NOT cancelled) the deterministic fallback preserves the
            // "proposal always exists" contract.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_llmTimeout);

            rawText = (await _provider.CompleteAsync(llmRequest, timeout.Token)).Text;
            draft = WikiDraftParser.Parse(rawText);
            parsed = true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                "wiki draft LLM path timed out after {Seconds}s ({Provider}) — deterministic fallback",
                _llmTimeout.TotalSeconds, _provider.Info.Id);
            draft = WikiDraftFallback.Build(rawText);
            parsed = false;
        }
        catch (OperationCanceledException)
        {
            throw; // client disconnect — nothing is persisted for the turn
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "wiki draft LLM path failed ({Provider}) — deterministic fallback", _provider.Info.Id);
            draft = WikiDraftFallback.Build(rawText);
            parsed = false;
        }

        // Belt-and-braces caps on the fallback path (a provider could return an
        // oversized raw answer; the inbox file must stay bounded).
        draft = draft with
        {
            Title = Cap(draft.Title, WikiLimits.MaxTitleLength),
            Body = Cap(draft.Body.Trim(), WikiLimits.MaxBodyLength),
        };

        var now = _clock();
        var proposalId = Guid.NewGuid().ToString("N");
        var sourceContext = Cap(request.SourceContext, WikiLimits.MaxSourceContextLength);

        var proposal = new WikiInboxProposal(
            proposalId,
            draft.Title,
            draft.Body,
            draft.Tags,
            Source: "chat", // §5.5 sources: template-3 originates in chat
            SourceContext: sourceContext,
            Confidence: parsed ? 1.0 : null, // null = deterministic fallback (documented)
            CreatedAt: now,
            UpdatedAt: now);

        var relativePath = WikiInboxFile.BuildPath(
            proposalId, draft.Title, now, _wiki.VaultRoot);
        var content = WikiInboxFile.Serialize(
            proposalId,
            draft.Title,
            draft.Tags,
            proposal.Source,
            draft.Body,
            now,
            updated: now,
            sourceContext: proposal.SourceContext,
            confidence: proposal.Confidence);

        // Durable (one commit) + cache mirror + wiki-updated(inbox_added) — the event
        // and mirror discipline lives in WikiService.
        await _wiki.AddInboxProposalAsync(proposal, relativePath, content, ct);

        return new WikiDraftOutcome(
            draft,
            WikiDraftFallback.BuildPreview(draft.Title, draft.Body),
            parsed,
            proposal.Confidence,
            proposalId,
            relativePath);
    }

    private static string Cap(string? value, int max) =>
        value is null ? string.Empty
            : value.Length <= max ? value
            : string.Concat(value.AsSpan(0, max), "…");
}
