using Eva.Backend.Abstractions;
using Eva.Backend.Services.Todos;
using Eva.Backend.Services.Wiki;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Actions;

/// <summary>
/// <c>wiki.create_entry</c> (§6.8) — creates the FINAL, ACCEPTED Wiki entry directly
/// (durable vault file + cache mirror + <c>wiki-updated</c> SSE via
/// <see cref="WikiService.CreateAsync"/>).
///
/// <para><b>Semantics change (lead decision 10D-2a-1, Phase 10D-2a):</b> this handler
/// USED to write a proposal-grade file into <c>wiki/inbox/</c> (the Phase-5/Phase-6
/// "every AI entry passes the inbox gate" discipline). With the request-pipeline
/// adoption (§6.10) the REQUEST approval (02 → 03) IS the review gate — a second inbox
/// gate would double-review every draft AND leave entries no UI ever approves. So the
/// handler now writes the accepted entry straight away; the inbox folder is a frozen
/// read/migration residual only. The Phase-5 precedent ("wiki.create_entry →
/// wiki/inbox/ only") is SUPERSEDED by this decision.</para>
///
/// <para>The class name is HISTORICAL (it no longer touches the inbox) — kept to limit
/// churn; the handler id / skill name (<c>wiki.create_entry</c>) is unchanged.</para>
///
/// <para><b>Body source (lead decision 10D-2a-2):</b> the body is read from the parsed
/// payload context (<c>context["body"]</c>) FIRST — the request pipeline carries the
/// body there with its paragraph formatting preserved (the payload escapes newlines,
/// the executor bridge unescapes them — see <see cref="Services.Requests.RequestActionPayload"/>).
/// <c>proposal.Body</c> (the raw payload text) is only a fallback for direct handler
/// calls that pass the body that way — the pipeline path ALWAYS has the parsed context
/// (the bridge guarantees it), so the fallback never masks a pipeline defect.</para>
///
/// <para><b>Accepted crash window (review m5, lead decision):</b> a crash between the
/// create commit (<see cref="WikiService.CreateAsync"/> — durable file + cache) and the
/// executor's gated apply can produce a SECOND entry when the pointer is re-run. This
/// is deliberately ACCEPTED — consistent with the <c>todo.create</c> behavior (the
/// 10D-1 design, pre-existing); the request trail (log.jsonl) keeps the audit.</para>
/// </summary>
public sealed class WikiInboxActionHandler : IActionHandler
{
    public const string HandlerId = ActionHandlerIds.WikiCreateEntry;

    private readonly WikiService _wiki;
    private readonly ILogger<WikiInboxActionHandler> _logger;

    public WikiInboxActionHandler(
        WikiService wiki,
        ILogger<WikiInboxActionHandler>? logger = null)
    {
        _wiki = wiki;
        _logger = logger ?? NullLogger<WikiInboxActionHandler>.Instance;
    }

    public string Id => HandlerId;

    public async Task<ActionOutcome> ExecuteAsync(ActionProposal proposal, CancellationToken ct = default)
    {
        var context = proposal.Context ?? EmptyContext;

        var title = !string.IsNullOrWhiteSpace(proposal.Title)
            ? proposal.Title.Trim()
            : TodoActionContext.TryGet(context, "title", out var contextTitle) ? contextTitle : null;
        if (string.IsNullOrWhiteSpace(title))
            return new ActionOutcome(false, Error: "wiki.create_entry needs a title (the proposal title)");
        if (title.Length > WikiLimits.MaxTitleLength)
            return new ActionOutcome(false, Error: "wiki title exceeds the size limit");

        // Context body FIRST (the pipeline path — formatting preserved through the
        // escaped payload round-trip). The proposal.Body fallback is ONLY for direct
        // handler calls (tests, ad-hoc invocations) that pass the body that way — the
        // pipeline path always carries the parsed context (the executor bridge
        // guarantees it), so the fallback never masks a pipeline defect.
        var body = TodoActionContext.TryGet(context, "body", out var contextBody)
            ? contextBody
            : proposal.Body is { Length: > 0 } ? proposal.Body : string.Empty;
        if (body.Length > WikiLimits.MaxBodyLength)
            return new ActionOutcome(false, Error: "wiki body exceeds the size limit");

        var tags = WikiVocabulary.ParseTags(TodoActionContext.TryGet(context, "tags", out var contextTags)
            ? contextTags
            : null);

        var source = ParseSource(TodoActionContext.TryGet(context, "source", out var contextSource)
            ? contextSource
            : null);

        // Provenance note (Phase 10D-2a): the draft flow carries its source_context
        // (conversation id + attachment summary) through the payload so the accepted
        // entry keeps it (§6.7 "inbox proposals preserve their source context").
        var sourceContext = TodoActionContext.TryGet(context, "source_context", out var contextSourceContext)
            ? contextSourceContext
            : null;

        WikiEntry entry;
        try
        {
            entry = await _wiki.CreateAsync(
                new WikiCreateInput(title, body, tags, source, sourceContext), ct);
        }
        catch (ArgumentException ex)
        {
            return new ActionOutcome(false, Error: ex.Message);
        }

        _logger.LogInformation("wiki entry {Id} created by wiki.create_entry", entry.Id);
        return new ActionOutcome(true,
            ResultText: $"Wiki entry created: {entry.Title} ({entry.Id})");
    }

    /// <summary>Lenient source parse — an unknown/absent source degrades to
    /// <see cref="WikiSource.Manual"/> (the handler never fails on a junk source key).</summary>
    private static WikiSource ParseSource(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return WikiSource.Manual;
        try
        {
            return WikiVocabulary.ParseSource(raw);
        }
        catch (ArgumentException)
        {
            return WikiSource.Manual;
        }
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyContext =
        new Dictionary<string, string>(StringComparer.Ordinal);
}
