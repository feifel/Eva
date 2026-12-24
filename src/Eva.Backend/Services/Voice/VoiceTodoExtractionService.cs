using Eva.Backend.Abstractions;
using Eva.Backend.Services.Llm;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Voice;

/// <summary>
/// The Audio→TODO extraction pass (§5.4: "an LLM pass over recent transcripts proposes
/// todo entries"). A <see cref="BackgroundService"/> ticking every
/// <c>voicetodo:extractionTickSeconds</c> (default 90 s):
///
/// <list type="number">
///   <item>pulls the UNEXTRACTED transcripts (the <c>extracted_at</c> watermark is cache
///     metadata — a vault rebuild re-processes them and the title-dedupe below keeps the
///     proposal set stable);</item>
///   <item>batches them (≤ <see cref="VoiceTodoExtractionPrompts.MaxTranscriptsPerBatch"/>,
///     ≤ <c>voicetodo:maxTranscriptCharsPerPass</c> chars) into one strict-JSON prompt;</item>
///   <item>dedupes every proposal title (normalized) against recent proposals,
///     voice-source todos AND existing Voice REQUEST subjects — a re-spoken
///     "remind me about X" never duplicates (Phase 10D-2a: the proposals live in the
///     request pipeline now, so the request subjects are part of the dedupe window);</item>
///   <item>persists the survivors as BORN-PROPOSED <c>Voice</c> requests
///     (Phase 10D-2a re-point: <c>02-AiActionProposals</c>, action <c>todo.create</c>,
///     source.reference = the first transcript id, model provenance = the provider) —
///     the pipeline emits <c>request-updated</c> (proposed); the legacy
///     <c>voice/proposals.json</c> store is frozen;</item>
///   <item>marks the batch extracted.</item>
/// </list>
///
/// Failure discipline (never crash-loop): a PROVIDER failure leaves the transcripts
/// unextracted (the next tick retries); a MALFORMED answer is logged, the batch is
/// marked processed and skipped; a PERSISTENCE failure leaves the batch unextracted
/// too (the dedupe window makes the retry duplicate-free). An empty proposals list is
/// a valid answer — speech without a todo yields nothing, not an error.
/// </summary>
public sealed class VoiceTodoExtractionService : BackgroundService
{
    private readonly VoiceTodoRepository _repository;
    private readonly ILlmProvider _llm;
    private readonly VoiceTodoOptions _options;
    private readonly RequestPipelineService _requests;
    private readonly RequestRepository _requestRepository;
    private readonly ILogger<VoiceTodoExtractionService> _logger;

    public VoiceTodoExtractionService(
        VoiceTodoRepository repository,
        ILlmProvider llm,
        VoiceTodoOptions options,
        RequestPipelineService requests,
        RequestRepository requestRepository,
        ILogger<VoiceTodoExtractionService>? logger = null)
    {
        _repository = repository;
        _llm = llm;
        _options = options;
        _requests = requests;
        _requestRepository = requestRepository;
        _logger = logger ?? NullLogger<VoiceTodoExtractionService>.Instance;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var tickSeconds = Math.Clamp(_options.ExtractionTickSeconds, 1, 3600);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(tickSeconds));
        try
        {
            do
            {
                try
                {
                    await TickOnceAsync(stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // A tick must never kill the loop — the next tick retries.
                    _logger.LogWarning(ex, "voice todo extraction tick failed");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // host shutdown — normal
        }
    }

    /// <summary>
    /// One extraction pass (the tick body — public so tests drive it deterministically
    /// without the timer). Returns the number of Voice requests created.
    /// </summary>
    public async Task<int> TickOnceAsync(CancellationToken ct = default)
    {
        var batch = await _repository.GetUnextractedTranscriptsAsync(
            VoiceTodoExtractionPrompts.MaxTranscriptsPerBatch, ct);
        if (batch.Count == 0)
            return 0;

        // -- batch selection: per-transcript cap, then the global char budget ---------
        var excerpts = new List<(string TranscriptId, string Text)>();
        var transcriptIds = new List<string>();
        var used = 0;
        foreach (var row in batch)
        {
            var text = row.Text.Length > VoiceTodoExtractionPrompts.MaxTranscriptCharsInBatch
                ? string.Concat(row.Text.AsSpan(0, VoiceTodoExtractionPrompts.MaxTranscriptCharsInBatch), "…")
                : row.Text;

            if (excerpts.Count > 0 && used + text.Length > _options.MaxTranscriptCharsPerPass)
                break; // the budget binds — the rest waits for the next tick (always take ≥1)

            excerpts.Add((row.Id, text));
            transcriptIds.Add(row.Id);
            used += text.Length;
        }

        // -- LLM call: a provider failure leaves the batch unextracted (retry later) ---
        string responseText;
        try
        {
            var response = await _llm.CompleteAsync(new LlmRequest(
                Messages: [new LlmMessage("user", VoiceTodoExtractionPrompts.Build(excerpts))],
                Temperature: 0, Background: true), ct);
            responseText = response.Text;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (BackgroundLlmDisabledException)
        {
            return 0; // opted out: transcripts stay unextracted, nothing leaves the machine
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "extraction LLM call failed ({Provider}) — {Count} transcript(s) stay unextracted for the next tick",
                _llm.Info.Id, excerpts.Count);
            return 0;
        }

        // -- strict parse: a malformed answer is skipped + marked (never crash-loop) ----
        IReadOnlyList<VoiceProposalDraft> drafts;
        try
        {
            drafts = VoiceTodoExtractionParser.Parse(responseText);
        }
        catch (VoiceExtractionException ex)
        {
            _logger.LogWarning(ex,
                "extraction answer was malformed — skipping {Count} transcript(s) (marked extracted, no retry)",
                excerpts.Count);
            await _repository.MarkTranscriptsExtractedAsync(transcriptIds, DateTimeOffset.UtcNow, ct);
            return 0;
        }

        // -- dedupe: normalized titles vs recent proposals + voice todos + existing Voice
        //    request subjects + within batch (Phase 10D-2a: the proposals live in the
        //    request pipeline now — the request subjects ARE the live proposal window;
        //    they also make a migration re-run duplicate-free) ---------------------------
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var title in await _repository.GetRecentProposalTitlesAsync(
                     VoiceTodoProposalService.DedupeProposalLimit, ct))
            seen.Add(VoiceTodoProposalService.NormalizeTitle(title));
        foreach (var title in await _repository.GetVoiceTodoTitlesAsync(
                     VoiceTodoProposalService.DedupeTodoLimit, ct))
            seen.Add(VoiceTodoProposalService.NormalizeTitle(title));
        foreach (var subject in await _requestRepository.QueryRecentSubjectsAsync(
                     "Voice", VoiceTodoProposalService.DedupeProposalLimit, ct))
            seen.Add(VoiceTodoProposalService.NormalizeTitle(subject));

        // QA minor (phase 5): the human-readable excerpt drops the raw transcript ids
        // (they live on the request's source reference anyway) and collapses identical
        // utterances — rolling chunks can capture the same phrase repeatedly (the E2E
        // fixture re-spoke one sentence per 1 s chunk; real meetings repeat too).
        var seenUtterances = new HashSet<string>(StringComparer.Ordinal);
        var excerptLines = new List<string>();
        foreach (var e in excerpts)
        {
            var trimmed = e.Text.Trim();
            if (trimmed.Length > 0 && seenUtterances.Add(trimmed))
                excerptLines.Add(trimmed);
        }

        var excerptForProposal = Truncate(
            string.Join(' ', excerptLines),
            VoiceTodoProposalService.MaxExcerptLength);

        // The batch's source reference — every request of the batch points at the
        // first transcript (the §6.10 namespaced provenance; the request id itself is
        // the per-type-per-day sequence).
        var reference = transcriptIds.Count > 0 ? transcriptIds[0] : Guid.NewGuid().ToString("N");

        var created = 0;
        var failed = 0;
        foreach (var draft in drafts)
        {
            if (!seen.Add(VoiceTodoProposalService.NormalizeTitle(draft.Title)))
            {
                _logger.LogDebug("extraction proposal '{Title}' duplicates a recent proposal/todo/request — skipped",
                    draft.Title);
                continue;
            }

            // request.md = notes + transcript context (the same composition the legacy
            // accept path built for the todo body — BuildTodoBody precedent).
            var body = Truncate(BuildVoiceBody(draft.Notes, excerptForProposal), RequestLimits.MaxBodyLength);
            // subject: RequestText.OneLine never returns null, so the capped result stays
            // non-null (CreateRequestInput.Subject is a required string).
            var subjectLine = RequestText.OneLine(draft.Title);
            var subject = subjectLine.Length <= RequestLimits.MaxSubjectLength
                ? subjectLine
                // -1: the ellipsis itself counts toward the cap (review10E observation —
                // an over-cap title must still fit ValidateCreateInput, same defect class
                // as the collector capping fix).
                : string.Concat(subjectLine.AsSpan(0, RequestLimits.MaxSubjectLength - 1), "…");
            var payload = RequestActionPayload.Build(
            [
                new KeyValuePair<string, string?>("title", subject),
                new KeyValuePair<string, string?>("body", body),
                new KeyValuePair<string, string?>("due", draft.Due),
                // Provenance (§6.7): the todo this action creates is a VOICE todo.
                // The executor bridge is deliberately thin (no synthesis), so the
                // PRODUCER carries the source hint in the payload and the
                // todo.create handler maps it onto TodoSource.Voice — the voice
                // todo keeps its origin exactly like the legacy accept path did.
                new KeyValuePair<string, string?>("source", "voice"),
            ]);

            try
            {
                await _requests.CreateWithProposalAsync(
                    new CreateRequestInput(
                        TaskType: "Voice",
                        Subject: subject,
                        Body: body,
                        Priority: null,
                        ExternalId: "voice:" + reference,
                        Participants: null,
                        Source: new RequestSource("voice", reference, null)),
                    [new ProposeActionInput(
                        Services.Actions.ActionHandlerIds.TodoCreate, subject, payload)],
                    model: _llm.Info.Id,
                    ct: ct);
                created++;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Persistence failure — the batch stays unextracted (the next tick
                // retries; the dedupe window makes already-created drafts no-ops).
                failed++;
                _logger.LogWarning(ex,
                    "Voice request for '{Title}' could not be created — the batch stays unextracted for a retry",
                    draft.Title);
            }
        }

        // -- mark the batch extracted (only when nothing failed to persist) -------------
        if (failed == 0)
        {
            await _repository.MarkTranscriptsExtractedAsync(transcriptIds, DateTimeOffset.UtcNow, ct);
        }

        if (created > 0)
            _logger.LogInformation(
                "voice extraction: {Requests} Voice request(s) from {Transcripts} transcript(s)",
                created, transcriptIds.Count);
        return created;
    }

    /// <summary>The request body of a Voice request: notes + the transcript excerpt
    /// (the legacy accept path's todo-body composition — kept so an approved request
    /// produces the same todo as the pre-10D-2a accept did).</summary>
    private static string? BuildVoiceBody(string? notes, string? excerpt)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(notes))
            parts.Add(notes.Trim());
        if (!string.IsNullOrWhiteSpace(excerpt))
            parts.Add("Voice transcript excerpt:\n" + excerpt.Trim());

        return parts.Count == 0 ? null : string.Join("\n\n", parts);
    }

    private static string? Truncate(string? value, int max) =>
        value is null || value.Length <= max ? value : string.Concat(value.AsSpan(0, max), "…");
}
