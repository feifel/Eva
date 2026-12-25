using Eva.Backend.Abstractions;
using Eva.Backend.Services.Requests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Wiki;

/// <summary>Everything the draft flow needs from the calling turn (ChatService).</summary>
/// <param name="DraftContext">The draft material the turn carries (attachment excerpts
/// + wiki grounding — Wave 2b: replaces the retired template-3 rendered body). May be
/// empty; the turn's text alone is then the draft request.</param>
/// <param name="UserText">The raw turn text.</param>
/// <param name="SourceContext">Provenance note for the draft request (conversation
/// id + attachment summary) — capped by the writer at
/// <see cref="WikiLimits.MaxSourceContextLength"/>.</param>
public sealed record WikiDraftRequest(string DraftContext, string? UserText, string? SourceContext = null);

/// <summary>The result of one wiki draft turn.</summary>
/// <param name="Parsed">True when the LLM answer passed the strict parse (confidence
/// 1.0); false when the deterministic fallback fired (confidence null).</param>
/// <param name="RequestId">The born-proposed <c>WikiDraft</c> request of this turn
/// (§6.10, Phase 10D-2a — the proposal lives in <c>02-AiActionProposals</c>, NOT in
/// the legacy wiki inbox; the review gate is the request approval).</param>
public sealed record WikiDraftOutcome(
    WikiDraft Draft,
    string Preview,
    bool Parsed,
    double? Confidence,
    string RequestId);

/// <summary>
/// The wiki-draft pipeline (§5.5 tab 4: "LLM drafts a Markdown knowledge entry →
/// preview → save as a proposal"; Wave 2b: armed by the chat turn's explicit
/// <c>DraftWiki</c> flag — the template system is retired): calls the configured
/// <see cref="ILlmProvider"/> with the strict-JSON draft prompt, parses the answer
/// (or falls back deterministically) and persists the draft as a BORN-PROPOSED
/// <c>WikiDraft</c> request (§6.10, Phase 10D-2a: <c>02-AiActionProposals</c>, action
/// <c>wiki.create_entry</c>, source.reference = the draft id) — then returns the
/// readable preview the chat client renders.
///
/// <para><b>Phase 10D-2a (structural re-point):</b> the legacy <c>wiki/inbox/</c>
/// proposal is GONE — the request approval (02 → 03) IS the review gate, and the
/// <c>wiki.create_entry</c> handler writes the FINAL accepted entry on execution
/// (lead decision 10D-2a-1: no double review, no entries nobody approves).</para>
///
/// Bounded by contract (Phase-5 review M2 pattern): the LLM leg runs on a linked CTS
/// capped at <see cref="DefaultLlmTimeout"/> (15 s) — a hung provider costs at most
/// that long before the deterministic fallback STILL creates the request. A wiki
/// draft turn never hangs the chat and never ends without a proposal.
/// </summary>
public sealed class WikiDraftService
{
    /// <summary>Default bound on the inline LLM leg (same discipline as
    /// <see cref="Services.Todos.TodoProposalService"/>).</summary>
    public static readonly TimeSpan DefaultLlmTimeout = TimeSpan.FromSeconds(15);

    private readonly ILlmProvider _provider;
    private readonly RequestPipelineService _requests;
    private readonly ILogger<WikiDraftService> _logger;
    private readonly TimeSpan _llmTimeout;
    private readonly Func<DateTimeOffset> _clock;

    public WikiDraftService(
        ILlmProvider provider,
        RequestPipelineService requests,
        ILogger<WikiDraftService>? logger = null,
        TimeSpan? llmTimeout = null,
        Func<DateTimeOffset>? clock = null)
    {
        _provider = provider;
        _requests = requests;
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
            var prompt = WikiDraftPrompts.Build(request.DraftContext, request.UserText);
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
        // oversized raw answer; the request payload must stay bounded).
        draft = draft with
        {
            Title = Cap(draft.Title, WikiLimits.MaxTitleLength),
            Body = Cap(draft.Body.Trim(), WikiLimits.MaxBodyLength),
        };

        // The draft identity — source.reference of the request (stable address for
        // the review bands / idempotence probes).
        var draftId = Guid.NewGuid().ToString("N");
        var sourceContext = Cap(request.SourceContext, WikiLimits.MaxSourceContextLength);

        // The wiki.create_entry action payload — flat YAML (the executor bridge
        // rebuilds the handler context from it; newlines survive via Frontmatter.Quote
        // escaping, lead decision 10D-2a-2). Tags ride comma-joined (ParseTags reads
        // them back); source_context carries the provenance note through to the
        // accepted entry (§6.7).
        var payload = RequestActionPayload.Build(
        [
            new KeyValuePair<string, string?>("title", draft.Title),
            new KeyValuePair<string, string?>("body", draft.Body),
            new KeyValuePair<string, string?>("tags",
                draft.Tags.Count > 0 ? string.Join(",", draft.Tags) : null),
            new KeyValuePair<string, string?>("source_context", sourceContext),
        ]);

        // Born-proposed WikiDraft request (ONE commit — §6.10 Phase 10D-2a): the
        // proposal lands directly in 02-AiActionProposals; the request approval is the
        // review gate and execution writes the FINAL accepted entry (no inbox, no
        // second gate). source.kind "chat" mirrors the §5.5 template-3 origin.
        var record = await _requests.CreateWithProposalAsync(
            new CreateRequestInput(
                TaskType: "WikiDraft",
                Subject: draft.Title,
                Body: draft.Body,
                Priority: null,
                ExternalId: "wiki-draft:" + draftId,
                Participants: null,
                Source: new RequestSource("chat", draftId, null)),
            [new ProposeActionInput(
                Services.Actions.ActionHandlerIds.WikiCreateEntry, draft.Title, payload)],
            model: _provider.Info.Id,
            ct: ct);

        _logger.LogInformation(
            "wiki draft turn → WikiDraft request {RequestId} ({Parsed})",
            record.Id, parsed ? "parsed" : "fallback");

        return new WikiDraftOutcome(
            draft,
            WikiDraftFallback.BuildPreview(draft.Title, draft.Body),
            parsed,
            parsed ? 1.0 : null,
            record.Id);
    }

    private static string Cap(string? value, int max) =>
        value is null ? string.Empty
            : value.Length <= max ? value
            : string.Concat(value.AsSpan(0, max), "…");
}
