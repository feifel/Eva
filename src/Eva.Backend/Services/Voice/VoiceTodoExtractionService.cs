using Eva.Backend.Abstractions;
using Eva.Backend.Services.Llm;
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
///   <item>dedupes every proposal title (normalized) against recent proposals AND
///     voice-source todos — a re-spoken "remind me about X" never duplicates;</item>
///   <item>persists the survivors through <see cref="VoiceTodoProposalService"/>
///     (durable <c>voice/proposals.json</c> + cache mirror) and publishes
///     <c>voice-proposal-updated</c> ("proposed");</item>
///   <item>marks the batch extracted.</item>
/// </list>
///
/// Failure discipline (never crash-loop): a PROVIDER failure leaves the transcripts
/// unextracted (the next tick retries); a MALFORMED answer is logged, the batch is
/// marked processed and skipped. An empty proposals list is a valid answer — speech
/// without a todo yields nothing, not an error.
/// </summary>
public sealed class VoiceTodoExtractionService : BackgroundService
{
    private readonly VoiceTodoRepository _repository;
    private readonly VoiceTodoProposalService _proposals;
    private readonly ILlmProvider _llm;
    private readonly EvaEventHub _events;
    private readonly VoiceTodoOptions _options;
    private readonly ILogger<VoiceTodoExtractionService> _logger;

    public VoiceTodoExtractionService(
        VoiceTodoRepository repository,
        VoiceTodoProposalService proposals,
        ILlmProvider llm,
        VoiceTodoOptions options,
        EvaEventHub events,
        ILogger<VoiceTodoExtractionService>? logger = null)
    {
        _repository = repository;
        _proposals = proposals;
        _llm = llm;
        _options = options;
        _events = events;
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
    /// without the timer). Returns the number of proposals created.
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

        // -- dedupe: normalized titles vs recent proposals + voice todos + within batch -
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var title in await _repository.GetRecentProposalTitlesAsync(
                     VoiceTodoProposalService.DedupeProposalLimit, ct))
            seen.Add(VoiceTodoProposalService.NormalizeTitle(title));
        foreach (var title in await _repository.GetVoiceTodoTitlesAsync(
                     VoiceTodoProposalService.DedupeTodoLimit, ct))
            seen.Add(VoiceTodoProposalService.NormalizeTitle(title));

        // QA minor (phase 5): the human-readable excerpt drops the raw transcript ids
        // (they live on the proposal's transcript_ids anyway) and collapses identical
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
        var now = DateTimeOffset.UtcNow;
        var created = new List<VoiceProposal>();
        foreach (var draft in drafts)
        {
            if (!seen.Add(VoiceTodoProposalService.NormalizeTitle(draft.Title)))
            {
                _logger.LogDebug("extraction proposal '{Title}' duplicates a recent proposal/todo — skipped",
                    draft.Title);
                continue;
            }

            created.Add(new VoiceProposal(
                Id: Guid.NewGuid().ToString("N"),
                Status: VoiceProposalStatus.Pending,
                Title: draft.Title,
                Notes: draft.Notes,
                Due: draft.Due,
                TranscriptIds: transcriptIds,
                TranscriptExcerpt: excerptForProposal,
                TodoId: null,
                CreatedAt: now,
                DecidedAt: null));
        }

        // -- persist + announce + mark the batch extracted ------------------------------
        await _proposals.AppendProposalsAsync(created, ct);
        foreach (var proposal in created)
        {
            _events.Publish(new ServerEvent(
                "voice-proposal-updated",
                new { action = "proposed", id = proposal.Id, todoId = (string?)null },
                DateTimeOffset.UtcNow));
        }

        await _repository.MarkTranscriptsExtractedAsync(transcriptIds, now, ct);

        if (created.Count > 0)
            _logger.LogInformation(
                "voice extraction: {Proposals} proposal(s) from {Transcripts} transcript(s)",
                created.Count, transcriptIds.Count);
        return created.Count;
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : string.Concat(value.AsSpan(0, max), "…");
}
