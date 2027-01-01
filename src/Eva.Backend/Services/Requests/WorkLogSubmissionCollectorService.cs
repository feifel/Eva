using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Worklog;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// The built-in daily WorkLogSubmission collector (Wave 6, §6.10 "WorkLogSubmission
/// (daily)" + §16 row 1092): ONE request per day, at/after the config's local hour
/// (default 18:00), from that day's worklog entries —
/// <list type="bullet">
///   <item><c>request.md</c> = the day's worklog (§6.1 kinds activity/manual — the
///     user-visible worklog; Eva-internal interaction/inactivity/idle-capture noise
///     never rides the submission), rendered like the worklog Markdown export;</item>
///   <item><c>proposal.md</c> = the AI-cleaned-up version of that worklog — a bounded
///     LLM leg (15 s linked CTS, <see cref="RequestProposerService.LlmTimeout"/>
///     discipline) whose deterministic fallback is THE WORKLOG TEXT ITSELF (the
///     submission never fails because a provider hung);</item>
///   <item>two DETERMINISTIC actions attached at creation (lead decision — NOT via the
///     LLM marker gate): <c>jira.tempo.submit</c> (action-01) and <c>worklog.report</c>
///     (action-02, target from the config);</item>
///   <item>fixed sequence <c>00000</c> (§16 "the sequence is fixed at 0000") + the
///     seen-index DATE dedup — a day is never filed twice; unapproved previous-day
///     requests simply stay in 02.</item>
/// </list>
///
/// Creation reuses the proven born-proposed path
/// (<see cref="RequestPipelineService.CreateWithProposalAsync"/> →
/// <see cref="RequestVaultStore.CreateProposedRequestAsync"/>): pointer directly in
/// 02-AiActionProposals, ONE Git commit. The generic collector engine stays untouched —
/// it files via <c>CreateAsync</c> (requested/01), which cannot carry this shape; the
/// <see cref="WorkLogSubmissionAdapter"/> marker keeps the config resolvable.
///
/// Failure discipline (proposer/executor precedent): single-flight pass (a busy pass is
/// skipped, never queued — the E2E endpoint waits behind it), every exception is caught
/// and reported as a <see cref="WorkLogSubmissionOutcome.Failed"/> outcome (the loop
/// logs and retries on its next tick; an unmarked day retries, so nothing is lost).
/// </summary>
public sealed class WorkLogSubmissionCollectorService
{
    /// <summary>The task type this collector fills (§6.10 table; a known producer type).</summary>
    public const string TaskType = "WorkLogSubmission";

    /// <summary>The adapter id in <c>config.json</c> + the collector registry.</summary>
    public const string AdapterId = "worklog";

    /// <summary>
    /// The worklog content cap for the request body AND the action payloads — inside
    /// BOTH <see cref="RequestLimits.MaxBodyLength"/> (64 KB) and
    /// <see cref="RequestLimits.MaxPayloadLength"/> (64 KB) with margin for the request
    /// header and the other payload keys (day/tickets/target/title). A day's worklog is
    /// capped, never rejected forever (the review 10E-MAJOR cap-and-file discipline).
    /// </summary>
    public const int MaxWorklogContentChars = RequestLimits.MaxPayloadLength - 4096;

    private readonly VaultStore _vault;
    private readonly RequestPipelineService _pipeline;
    private readonly WorklogQueryService _worklog;
    private readonly ILlmProvider _provider;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<DateTimeOffset> _localClock;
    private readonly TimeSpan _llmTimeout;
    private readonly ILogger<WorkLogSubmissionCollectorService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public WorkLogSubmissionCollectorService(
        VaultStore vault,
        RequestPipelineService pipeline,
        WorklogQueryService worklog,
        ILlmProvider provider,
        Func<DateTimeOffset>? clock = null,
        Func<DateTimeOffset>? localClock = null,
        TimeSpan? llmTimeout = null,
        ILogger<WorkLogSubmissionCollectorService>? logger = null)
    {
        _vault = vault;
        _pipeline = pipeline;
        _worklog = worklog;
        _provider = provider;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _localClock = localClock ?? (() => DateTimeOffset.Now);
        _llmTimeout = llmTimeout ?? RequestProposerService.LlmTimeout;
        _logger = logger ?? NullLogger<WorkLogSubmissionCollectorService>.Instance;
    }

    /// <summary>
    /// One collection pass (the loop's unit of work + the E2E seam's driver).
    /// <paramref name="force"/> bypasses the hour gate — the harness test seam (the
    /// accelerated-run pattern; the Zero-Delay executor seam precedent). Single-flight:
    /// a concurrent caller WAITS for the running pass (the endpoint must not double-
    /// file a day). Never throws except caller cancellation.
    /// </summary>
    public async Task<WorkLogSubmissionOutcome> CollectOnceAsync(
        bool force = false, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await CollectCoreAsync(force, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // host shutting down / caller gone — nothing was committed anyway
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "worklog submission pass failed — will retry on the next tick");
            return new WorkLogSubmissionOutcome(WorkLogSubmissionOutcome.Failed, Detail: ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<WorkLogSubmissionOutcome> CollectCoreAsync(bool force, CancellationToken ct)
    {
        // -- config (re-read every pass — the §6.10 reload strategy, user edits need
        //    no restart) --------------------------------------------------------------------
        TaskTypeConfig? config;
        try
        {
            config = await LoadConfigAsync(ct);
        }
        catch (VaultException ex)
        {
            _logger.LogWarning(ex, "worklog submission: config unreadable — skipped this pass");
            return new WorkLogSubmissionOutcome(WorkLogSubmissionOutcome.NoConfig, Detail: ex.Message);
        }

        if (config is null ||
            !string.Equals(config.TaskType, TaskType, StringComparison.Ordinal) ||
            !string.Equals(config.Adapter, AdapterId, StringComparison.Ordinal))
        {
            return new WorkLogSubmissionOutcome(
                WorkLogSubmissionOutcome.NoConfig,
                Detail: "requests/WorkLogSubmission/config.json is missing or invalid");
        }

        var submission = WorkLogSubmissionConfig.FromSettings(config.Settings);

        // -- hour gate (LOCAL time; the day anchor stays the UTC date of the worklog's
        //    own daily-file convention — §6.7) ------------------------------------------------
        var now = _clock();
        if (!force)
        {
            var localNow = _localClock();
            if (localNow.TimeOfDay < submission.Hour)
            {
                return new WorkLogSubmissionOutcome(
                    WorkLogSubmissionOutcome.NotDue,
                    Detail: $"local {localNow.ToString("HH:mm", CultureInfo.InvariantCulture)} " +
                            $"is before the configured hour " +
                            $"{submission.Hour.ToString(@"hh\:mm", CultureInfo.InvariantCulture)}");
            }
        }

        // -- dedup on the DATE (seen index FIRST, folder existence as the source of
        //    truth — a stale/corrupt index must never duplicate a day) -----------------------
        var day = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var externalId = "worklog:" + day;
        if (await IsDayCollectedAsync(day, externalId, now, ct))
            return new WorkLogSubmissionOutcome(WorkLogSubmissionOutcome.AlreadyCollected, Detail: externalId);

        // -- the day's worklog (activity/manual — the user-visible worklog, §6.1) -----------
        var entries = await GetDayEntriesAsync(day, ct);
        if (entries.Count == 0)
        {
            // NOT marked seen: entries added later the same day (after the hour) are
            // still collected — the next tick's check is one directory listing + one
            // JSON read, cheap enough to repeat.
            return new WorkLogSubmissionOutcome(
                WorkLogSubmissionOutcome.NoEntries, Detail: $"no worklog entries for {day}");
        }

        // -- render + cap (the body AND the payload entries share ONE capped markdown —
        //    single source, inside both domain limits) ----------------------------------------
        var markdown = Cap(WorkLogSubmissionPrompts.BuildRequestMarkdown(day, entries));

        // -- proposal.md: the AI-cleanup leg (bounded; fallback = the worklog itself) --------
        var (proposal, cleanedByLlm) = await CleanupAsync(day, markdown, ct);

        // -- the two deterministic actions (lead decision — attached at creation, handler
        //    validation stays authoritative at apply time) ------------------------------------
        var actions = BuildActions(day, entries, markdown, submission.ReportTarget);

        // -- born-proposed creation (ONE commit, pointer in 02, FIXED sequence 00000) --------
        //    CreatedAt pins the request to the COLLECTOR's day (m2 review): the day
        //    string / externalId / dedup folder all derive from `now`, and the pipeline
        //    clock can run up to the LLM-leg timeout later — a midnight straddle must
        //    never file the day under the NEXT day's folder.
        var record = await _pipeline.CreateWithProposalAsync(
            new CreateRequestInput(
                TaskType,
                $"Worklog submission {day}",
                markdown,
                null, // priority — the daily submission carries none
                externalId,
                null, // participants
                new RequestSource("worklog", externalId, null),
                CreatedAt: now),
            actions,
            model: _provider.Info.Id,
            proposalMarkdown: proposal,
            fixedSequence: RequestIds.FixedDailySequence,
            ct: ct);

        await SaveSeenAsync(externalId, record.Id, now, ct);

        _logger.LogInformation(
            "worklog submission: filed {ExternalId} as {TaskType}/{Id} ({Entries} entries, " +
            "proposal {Proposal})", externalId, TaskType, record.Id, entries.Count,
            cleanedByLlm ? "LLM-cleaned" : "fallback (worklog text)");

        return new WorkLogSubmissionOutcome(
            WorkLogSubmissionOutcome.Created, record.Id,
            Detail: $"{entries.Count} entries", CleanedByLlm: cleanedByLlm);
    }

    // -- pieces ---------------------------------------------------------------------------------

    private async Task<TaskTypeConfig?> LoadConfigAsync(CancellationToken ct)
    {
        var relative =
            $"{RequestVaultStore.RootDirectory}/{TaskType}/{RequestCollectorConfigSeeder.ConfigFileName}";
        var raw = await _vault.ReadRecordAsync(relative, ct);
        return raw is null ? null : TaskTypeConfig.TryParse(raw);
    }

    /// <summary>
    /// The day's collectable worklog entries (chronological, cache read — the same
    /// surface the Work Log tab reads; the vault is the durable source and the cache
    /// rebuilds from it at startup). Kind-filtered to <see cref="WorkLogSubmissionPrompts.IncludedKinds"/>.
    /// </summary>
    private async Task<List<WorklogEntryRow>> GetDayEntriesAsync(string day, CancellationToken ct)
    {
        if (!DateTimeOffset.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var dayStart))
            return [];

        var from = new DateTimeOffset(dayStart.DateTime, TimeSpan.Zero);
        var to = from.AddDays(1).AddTicks(-1); // inclusive upper bound (the query is <=)
        var all = await _worklog.GetEntriesAsync(from, to, null, null, null, ct);
        return all
            .Where(e => WorkLogSubmissionPrompts.IncludedKinds.Contains(e.Kind, StringComparer.Ordinal))
            .ToList();
    }

    /// <summary>
    /// True when the day was already filed: the seen index (<c>Data/.seen.json</c>) is
    /// the §6.10 pattern, but the DATA FOLDER's existence is the source of truth — a
    /// stale/corrupt/missing index heals from it (no duplicate day, ever).
    /// </summary>
    private async Task<bool> IsDayCollectedAsync(
        string day, string externalId, DateTimeOffset now, CancellationToken ct)
    {
        IReadOnlyDictionary<string, SeenEntry>? seen = null;
        try
        {
            var raw = await _vault.ReadRecordAsync(RequestSeenIndex.FilePath(TaskType), ct);
            if (raw is not null)
                seen = RequestSeenIndex.Parse(raw);
        }
        catch (VaultException ex)
        {
            _logger.LogWarning(ex, "worklog submission: seen index unreadable — checking the data folder");
        }

        if (seen is not null && seen.ContainsKey(externalId))
            return true;

        // Folder existence (the fixed-sequence layout) — the authoritative dedup.
        var folder = RequestVaultStore.DataFolderPath(TaskType, now, RequestIds.FixedDailySequence);
        var metadataPath = Path.Combine(_vault.Resolve(folder), "metadata.json");
        if (!File.Exists(metadataPath))
            return false;

        // Self-heal: heal the index from the durable folder (best-effort — the request
        // is already committed; the heal only saves the next pass a folder check).
        try
        {
            var text = await _vault.ReadRecordAsync(metadataPath, ct);
            var record = text is null ? null : RequestMetadataFile.Parse(text, TaskType, folder);
            if (record is not null)
            {
                // n1 (Wave-6 review): merge into the parsed index when available —
                // the heal must not discard OTHER days' entries by replacing the
                // index with a single-entry state.
                var healed = new Dictionary<string, SeenEntry>(
                    seen ?? new Dictionary<string, SeenEntry>(StringComparer.Ordinal),
                    StringComparer.Ordinal);
                healed[externalId] = new SeenEntry(record.Id, now);
                await SaveSeenCoreAsync(
                    healed,
                    now,
                    "requests: heal worklog submission seen index",
                    CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "worklog submission: could not heal the seen index — the folder check stays authoritative");
        }

        return true;
    }

    /// <summary>
    /// The proposal.md cleanup leg — bounded by contract (the WikiDraftService/M2
    /// discipline): a linked CTS capped at <see cref="RequestProposerService.LlmTimeout"/>
    /// (15 s); on timeout/fault/blank answer the deterministic fallback IS THE WORKLOG
    /// TEXT ITSELF — the submission never fails because a provider hung, and the caller
    /// learns which path produced the proposal (<see cref="WorkLogSubmissionOutcome.CleanedByLlm"/>).
    /// </summary>
    private async Task<(string Text, bool CleanedByLlm)> CleanupAsync(
        string day, string markdown, CancellationToken ct)
    {
        try
        {
            var prompt = WorkLogSubmissionPrompts.Build(day, markdown);
            var llmRequest = new LlmRequest(
                [new LlmMessage("user", prompt)], Temperature: 0, Background: true);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_llmTimeout);

            var response = await _provider.CompleteAsync(llmRequest, timeout.Token);
            var text = response.Text?.Trim();
            if (!string.IsNullOrWhiteSpace(text))
                return (text, true);

            return (markdown, false); // blank answer — honest fallback
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                "worklog submission: LLM cleanup timed out after {Seconds}s ({Provider}) — " +
                "fallback: the worklog text itself",
                _llmTimeout.TotalSeconds, _provider.Info.Id);
            return (markdown, false);
        }
        catch (OperationCanceledException)
        {
            throw; // caller gone
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "worklog submission: LLM cleanup failed ({Provider}) — fallback: the worklog text itself",
                _provider.Info.Id);
            return (markdown, false);
        }
    }

    /// <summary>
    /// The two deterministic actions (§16: action-01 = Jira Tempo submission,
    /// action-02 = EasyStep or Wiki report). Payloads are flat YAML (the executor
    /// bridge rebuilds the handler context from them; newlines survive via
    /// Frontmatter.Quote escaping — the RequestActionPayload mechanism). The handler
    /// validation stays authoritative at apply time (lead decision).
    ///
    /// <para>m1 (Wave-6 review): Frontmatter.Quote DOUBLES every \n/"/\ — a
    /// quote-dense day can push the payload past <see cref="RequestLimits.MaxPayloadLength"/>
    /// even when the raw markdown fits its cap. Measure-then-recap: build, and on
    /// overflow shrink the entries markdown by 2× the overflow (quotes double, so
    /// this is a safe factor) and rebuild until inside the limit.</para>
    /// </summary>
    private static IReadOnlyList<ProposeActionInput> BuildActions(
        string day, IReadOnlyList<WorklogEntryRow> entries, string markdown, string target)
    {
        for (var attempt = 0; ; attempt++)
        {
            var actions = BuildActionList(day, entries, markdown, target);
            var overflow = actions.Max(a => (a.Payload ?? string.Empty).Length)
                           - RequestLimits.MaxPayloadLength;
            if (overflow <= 0 || attempt >= 4)
                return actions; // bounded: the 2× shrink converges (worst case one pass)
            markdown = Cap(markdown, Math.Max(0, markdown.Length - Math.Max(64, 2 * overflow)));
        }
    }

    private static IReadOnlyList<ProposeActionInput> BuildActionList(
        string day, IReadOnlyList<WorklogEntryRow> entries, string markdown, string target)
    {
        var tickets = entries
            .Select(e => e.JiraTicket?.Trim())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var unticketed = entries.Count(e => string.IsNullOrWhiteSpace(e.JiraTicket));

        var tempoPayload = RequestActionPayload.Build(
        [
            new KeyValuePair<string, string?>("day", day),
            new KeyValuePair<string, string?>("tickets",
                tickets.Count > 0 ? Cap(string.Join(", ", tickets), 1024) : null),
            new KeyValuePair<string, string?>("unticketed",
                unticketed > 0 ? unticketed.ToString(CultureInfo.InvariantCulture) : null),
            // Wave 7a: the AUTHORITATIVE submission input for jira.tempo.submit —
            // per-ticket groups with the per-entry durations (one Tempo worklog per
            // ticket with the summed seconds; zero-duration tickets are skipped
            // honestly by the handler). Bounded: at most MaxGroupedEntries entry
            // details ride (a day's worklog realistically stays far below).
            new KeyValuePair<string, string?>("groups", BuildGroupsJson(entries)),
            new KeyValuePair<string, string?>("entries", markdown),
        ]);

        var reportPayload = RequestActionPayload.Build(
        [
            new KeyValuePair<string, string?>("day", day),
            new KeyValuePair<string, string?>("target", target),
            new KeyValuePair<string, string?>("title", $"Worklog {day}"),
            new KeyValuePair<string, string?>("entries", markdown),
        ]);

        return
        [
            new ProposeActionInput(
                ActionHandlerIds.JiraTempoSubmit,
                "Submit the day's worklog to Jira Tempo (per ticket)",
                tempoPayload),
            new ProposeActionInput(
                ActionHandlerIds.WorkLogReport,
                $"Create the worklog report (target: {target})",
                reportPayload),
        ];
    }

    /// <summary>
    /// Wave 7a: the <c>groups</c> payload — a JSON array of per-ticket groups
    /// <c>[{"ticket":"MP-1","entries":[{"startedAt","endedAt","seconds"}]}]</c>
    /// (ticket order = first appearance; entries keep their worklog order). Seconds
    /// come from the entry's started/ended stamps (unparseable/missing end → 0 —
    /// the handler skips zero-duration tickets honestly).
    ///
    /// <para>Review M1 (Wave-7a fixes): bounded BYTES, not just entries.
    /// Frontmatter.Quote doubles every <c>"</c> — ~500 entry details with their
    /// quote-dense JSON land at ~62-63 KB quoted, and the recap loop only shrinks
    /// the entries MARKDOWN, so a quote-heavy day could drive the audit trail to
    /// empty (the payload builder then skips the blank value and the OLD handler
    /// validation failed the action EVERY day). The groups now carry at most
    /// <see cref="GroupsQuotedBudgetChars"/> QUOTED characters (a fixed share of
    /// <see cref="RequestLimits.MaxPayloadLength"/>): the LAST entries are dropped
    /// (they ride the markdown only) until the quoted size fits. The entry-count
    /// bound <see cref="MaxGroupedEntries"/> still applies as the first cap.</para>
    /// </summary>
    internal const int MaxGroupedEntries = 500;

    /// <summary>Review M1: the QUOTED groups budget — a fixed share of the 64 KB
    /// payload cap (48 KB leaves room for day/tickets/unticketed/entries inside
    /// <see cref="RequestLimits.MaxPayloadLength"/>).</summary>
    internal const int GroupsQuotedBudgetChars = 48 * 1024;

    internal static string BuildGroupsJson(IReadOnlyList<WorklogEntryRow> entries)
    {
        var ticketed = entries
            .Where(e => !string.IsNullOrWhiteSpace(e.JiraTicket?.Trim()))
            .ToList();
        if (ticketed.Count == 0)
            return "[]";

        // Start at the documented entry cap, halve until the QUOTED size fits the
        // byte budget (measure the QUOTED length — Frontmatter.Quote doubles the
        // JSON's quotes, which dominate the size). Dropped entries ride the
        // markdown only; the handler's groups validation is the honest backstop.
        var entryBudget = Math.Min(MaxGroupedEntries, ticketed.Count);
        while (true)
        {
            var json = BuildGroupsJsonCore(ticketed, entryBudget);
            if (entryBudget == 0 ||
                Frontmatter.Quote(json).Length <= GroupsQuotedBudgetChars)
                return json;
            entryBudget = Math.Max(0, entryBudget / 2);
        }
    }

    private static string BuildGroupsJsonCore(
        IReadOnlyList<WorklogEntryRow> ticketed, int entryBudget)
    {
        var groups = new List<JsonObject>();
        var seen = 0;
        foreach (var group in ticketed
                     .GroupBy(e => e.JiraTicket!.Trim(), StringComparer.Ordinal))
        {
            var detail = new JsonArray();
            foreach (var entry in group)
            {
                if (seen >= entryBudget)
                    break;
                seen++;
                detail.Add(new JsonObject
                {
                    ["startedAt"] = entry.StartedAt,
                    ["endedAt"] = entry.EndedAt, // null when the entry is still open
                    ["seconds"] = DurationSeconds(entry.StartedAt, entry.EndedAt),
                });
            }
            groups.Add(new JsonObject { ["ticket"] = group.Key, ["entries"] = detail });
            if (seen >= entryBudget)
                break; // bounded — the remaining entries ride the markdown only
        }
        return JsonSerializer.Serialize(groups);
    }

    /// <summary>Whole seconds between the entry's started/ended stamps (0 when either
    /// is missing/unparseable or the span is negative — the honest zero the handler
    /// skips).</summary>
    private static long DurationSeconds(string startedAt, string? endedAt)
    {
        if (string.IsNullOrWhiteSpace(endedAt) ||
            !DateTimeOffset.TryParse(startedAt, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var start) ||
            !DateTimeOffset.TryParse(endedAt, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var end))
            return 0;
        var seconds = (long)(end - start).TotalSeconds;
        return seconds > 0 ? seconds : 0;
    }

    // -- seen index (the §6.10 pattern, single key per pass) ------------------------------------

    private async Task SaveSeenAsync(
        string externalId, string requestId, DateTimeOffset now, CancellationToken ct)
    {
        IReadOnlyDictionary<string, SeenEntry> current;
        try
        {
            var raw = await _vault.ReadRecordAsync(RequestSeenIndex.FilePath(TaskType), ct);
            current = raw is null
                ? new Dictionary<string, SeenEntry>(StringComparer.Ordinal)
                : RequestSeenIndex.Parse(raw) ?? new Dictionary<string, SeenEntry>(StringComparer.Ordinal);
        }
        catch (VaultException ex)
        {
            _logger.LogWarning(ex,
                "worklog submission: cannot re-read the seen index before write — trying the file directly");
            current = new Dictionary<string, SeenEntry>(StringComparer.Ordinal);
            // n1 (Wave-6 review): the vault layer can be wedged while the FILE is
            // fine — a direct read still lets the write MERGE instead of clobbering
            // other days' entries with a single-entry state.
            try
            {
                var direct = await File.ReadAllTextAsync(
                    _vault.Resolve(RequestSeenIndex.FilePath(TaskType)), ct);
                current = RequestSeenIndex.Parse(direct) ?? current;
            }
            catch (Exception inner)
            {
                _logger.LogWarning(inner,
                    "worklog submission: direct seen-index read also failed — writing single-entry state");
            }
        }

        var merged = new Dictionary<string, SeenEntry>(current, StringComparer.Ordinal);
        merged[externalId] = new SeenEntry(requestId, now);
        await SaveSeenCoreAsync(merged, now, $"requests: worklog submission seen index", ct);
    }

    private async Task SaveSeenCoreAsync(
        IReadOnlyDictionary<string, SeenEntry> entries, DateTimeOffset now, string commitMessage,
        CancellationToken ct)
    {
        var pruned = RequestSeenIndex.Prune(entries, now.AddDays(-RequestSeenIndex.RetentionDays));
        try
        {
            await _vault.WriteRecordAsync(
                RequestSeenIndex.FilePath(TaskType),
                RequestSeenIndex.Serialize(pruned),
                commitMessage,
                expectedHash: null,
                commit: true,
                ct: ct);
        }
        catch (Exception ex)
        {
            // Not fatal: the request is committed; the folder check stays authoritative.
            _logger.LogWarning(ex, "worklog submission: cannot persist the seen index — the folder check heals the next pass");
        }
    }

    private static string Cap(string text) => Cap(text, MaxWorklogContentChars);

    private static string Cap(string text, int maxChars)
    {
        if (text.Length <= maxChars)
            return text;
        // Defensive: a recap target below the marker length (quote-dense overflow)
        // still lands a valid, clearly-marked truncation — never a span exception.
        var keep = Math.Max(0, maxChars - WorkLogSubmissionPrompts.TruncationMarker.Length);
        return string.Concat(
            text.AsSpan(0, keep),
            WorkLogSubmissionPrompts.TruncationMarker);
    }
}
