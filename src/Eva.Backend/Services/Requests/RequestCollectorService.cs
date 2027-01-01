using System.Globalization;
using Eva.Backend.Services.Storage.Vault;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// The collector engine (§6.10/SPECS2 §5, Phase 10E-a): scans
/// <c>requests/*/config.json</c>, polls the DUE task types through their registered
/// <see cref="IRequestCollector"/> adapter, filters already-seen events
/// (<c>Data/.seen.json</c>) and files each new item as a request through
/// <see cref="RequestPipelineService.CreateAsync"/> — the existing manual-intake path
/// (id allocation + data folder + 01-Requests pointer + ONE Git commit + cache mirror
/// + <c>request-updated</c> SSE). The collector adds NO parallel write logic; it only
/// feeds that path and maintains the dedup index (log actor:
/// <see cref="RequestLogEvent.ActorCollector"/>).
///
/// <para><b>Config reload strategy (documented decision):</b> configs are re-read
/// from disk on EVERY scan tick — no cache, no FileSystemWatcher. They are tiny, the
/// tick is a minute-scale timer, and a user editing <c>config.json</c> (adapter,
/// poll interval, settings) takes effect on the next tick without a restart; a
/// restart-free reload is the §6.10 promise ("a new task type works with only
/// config.json + Skill.md"). Per-type last-attempt timestamps live in memory — a
/// restart only means one extra collect attempt after boot, and the .seen.json
/// dedup makes the re-report a no-op.</para>
///
/// <para>Failure discipline (proposer/executor precedent): single-flight scan (a busy
/// pass is skipped, never queued); a broken config or adapter is logged and skipped —
/// the rest of the scan continues; exceptions never escape to the loop (the
/// never-throw discipline lives there and here).</para>
///
/// <para><b>Unavailable short-retry (due-gate fix, 2027-01-01):</b> an adapter that
/// reports <see cref="CollectorUnavailableException"/> (a missing prerequisite —
/// no sign-in, no credential — NOT a broken adapter) rolls its due-gate stamp back
/// to <c>now - pollInterval + UnavailableRetryDelay</c>, so the next attempt lands
/// after the SHORT delay instead of the FULL poll interval: the M365 Graph Explorer
/// token is RAM-only and must be re-pasted after every restart — pasting it 1 s
/// after a scan used to make the user wait the whole poll interval (up to 60 min)
/// behind "not signed in" while nothing collected. Sound because the LOCAL
/// prerequisite gates (graph disabled/account, missing credentials) throw before
/// any network call; the post-network credential-refusal paths (401/403, consent
/// lost mid-call — graph/jira/gitlab all map those to the unavailable class)
/// retry with one bounded call per delay — negligible against any API rate
/// limit, and the log throttle is unchanged. No config key (documented decision):
/// the constant covers every type — a user who wants faster retries shortens
/// <c>pollIntervalMinutes</c>, and the parser's floor (1 min) equals the delay, so
/// the rollback is a no-op there.</para>
/// </summary>
public sealed class RequestCollectorService
{
    /// <summary>
    /// Default per-type poll interval when config.json carries no
    /// <c>pollIntervalMinutes</c> (§6.10: "pollIntervalMinutes (overrides the default)").
    /// </summary>
    public const int DefaultPollIntervalMinutes = 60;

    private readonly VaultStore _vault;
    private readonly RequestPipelineService _pipeline;
    private readonly RequestCollectorRegistry _registry;
    private readonly RequestVaultStore _store;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ILogger<RequestCollectorService> _logger;
    private readonly SemaphoreSlim _scanGate = new(1, 1);

    /// <summary>
    /// Per-task-type last collect ATTEMPT (in-memory; ordinal keys) — the due gate for
    /// the config's poll interval. Set on every attempt (success, adapter failure,
    /// adapter-not-registered) so a broken type logs at its POLL cadence, never at
    /// the scan-tick cadence (no warning spam, 10C-NIT-6 discipline). An UNAVAILABLE
    /// attempt rolls the stamp back by <c>pollInterval - UnavailableRetryDelay</c>
    /// (the short-retry fix — see the class doc), so recovery does not wait the full
    /// poll interval.
    /// </summary>
    private readonly Dictionary<string, DateTimeOffset> _lastAttempt = new(StringComparer.Ordinal);

    /// <summary>
    /// Per-task-type UNAVAILABLE throttle (10E-b): when an adapter throws a
    /// <see cref="CollectorUnavailableException"/> (M365 off / no sign-in / consent
    /// lost; JIRA/GitLab credentials missing or refused — a state, not a bug), the
    /// warning is logged once per transition into the state + at most once per hour
    /// per type — never at poll cadence (the Teams type polls every 10 minutes; an
    /// unavailability must not spam 6×/hour).
    /// A successful collect REMOVES the entry, so the next unavailability logs at
    /// once. Testable via the injected clock + a logger spy (10E-b task).
    /// </summary>
    private readonly Dictionary<string, DateTimeOffset> _lastUnavailableLog = new(StringComparer.Ordinal);

    /// <summary>Minimum gap between two "unavailable" warnings of the same type.</summary>
    public static readonly TimeSpan UnavailableLogInterval = TimeSpan.FromHours(1);

    /// <summary>
    /// Short retry delay for unavailable adapters (due-gate fix, 2027-01-01): after
    /// a <see cref="CollectorUnavailableException"/> the per-type due-gate stamp is
    /// rolled back so the NEXT attempt lands after this delay instead of the FULL
    /// poll interval — recovery (a re-pasted RAM-only token, a restored sign-in)
    /// feels immediate instead of waiting up to the poll interval. Not configurable
    /// (documented decision — see the class doc): the unavailability check is a fast
    /// LOCAL state throw, so the delay costs nothing measurable.
    /// </summary>
    public static readonly TimeSpan UnavailableRetryDelay = TimeSpan.FromSeconds(60);

    public RequestCollectorService(
        VaultStore vault,
        RequestPipelineService pipeline,
        RequestCollectorRegistry registry,
        RequestVaultStore store,
        Func<DateTimeOffset>? clock = null,
        ILogger<RequestCollectorService>? logger = null)
    {
        _vault = vault;
        _pipeline = pipeline;
        _registry = registry;
        _store = store;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _logger = logger ?? NullLogger<RequestCollectorService>.Instance;
    }

    /// <summary>Aggregate of one scan pass (diagnostics/tests).</summary>
    public sealed record CollectorScanSummary(
        int TypesScanned,
        int TypesPolled,
        int ItemsCollected,
        int Created);

    /// <summary>
    /// One scan pass — single-flight (a busy pass is skipped, never queued). Returns
    /// the pass summary; per-type failures are logged and skipped inside.
    /// </summary>
    public async Task<CollectorScanSummary> CollectScanAsync(CancellationToken ct = default)
    {
        if (!await _scanGate.WaitAsync(0, ct))
        {
            _logger.LogDebug("collector scan already running — this tick is skipped");
            return new CollectorScanSummary(0, 0, 0, 0);
        }

        try
        {
            return await ScanCoreAsync(ct);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private async Task<CollectorScanSummary> ScanCoreAsync(CancellationToken ct)
    {
        var scanned = 0;
        var polled = 0;
        var collected = 0;
        var created = 0;

        var requestsRoot = Path.Combine(_vault.RootPath, RequestVaultStore.RootDirectory);
        if (!Directory.Exists(requestsRoot))
            return new CollectorScanSummary(0, 0, 0, 0);

        foreach (var taskTypeDir in Directory.EnumerateDirectories(requestsRoot)
                     .OrderBy(d => d, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();

            var taskType = Path.GetFileName(taskTypeDir);
            // Format gate BEFORE anything else (proposer 10C-NIT-6 discipline): a
            // foreign folder name is a silent skip, not a per-tick warning.
            if (!TaskTypeNames.IsValid(taskType))
                continue;

            scanned++;

            // Config reload every tick (documented decision — see the class doc).
            var configPath = Path.Combine(taskTypeDir, "config.json");
            if (!File.Exists(configPath))
                continue; // no config → not a collector type (e.g. a producer folder)

            TaskTypeConfig? config;
            try
            {
                config = TaskTypeConfig.TryParse(await File.ReadAllTextAsync(configPath, ct));
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "collector: cannot read config of '{TaskType}' — skipped", taskType);
                continue;
            }

            if (config is null)
            {
                _logger.LogWarning(
                    "collector: config of '{TaskType}' is invalid (missing taskType/adapter or " +
                    "unknown adapter) — skipped", taskType);
                continue;
            }

            if (!string.Equals(config.TaskType, taskType, StringComparison.Ordinal))
            {
                _logger.LogWarning(
                    "collector: config of '{Folder}' declares taskType '{Declared}' — folder/config " +
                    "mismatch, skipped", taskType, config.TaskType);
                continue;
            }

            // Due gate: pollIntervalMinutes (config) overrides the 60-min default.
            var pollInterval = TimeSpan.FromMinutes(
                config.PollIntervalMinutes ?? DefaultPollIntervalMinutes);
            var now = _clock();
            if (_lastAttempt.TryGetValue(taskType, out var last) && now - last < pollInterval)
                continue;

            if (!_registry.TryResolve(config.Adapter, out var adapter))
            {
                // N4 (Wave-7a fixes): manual/graph/jira/gitlab/worklog are ALL
                // registered now — an unregistered adapter means a FUTURE or
                // misspelled one: a logged skip, never a crash; the rest keeps
                // running (§6.10).
                _lastAttempt[taskType] = now;
                _logger.LogWarning(
                    "collector: adapter '{Adapter}' not registered yet — task type '{TaskType}' " +
                    "skipped", config.Adapter, taskType);
                continue;
            }

            _lastAttempt[taskType] = now;
            polled++;

            CollectedRequests items;
            try
            {
                items = await adapter.CollectAsync(config, ct) ?? CollectedRequests.Empty;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (CollectorUnavailableException ex)
            {
                // "unavailable" (M365 off / no sign-in / consent lost; JIRA/GitLab
                // credentials missing or refused) is a STATE, not a broken adapter —
                // logged once per transition + hourly, never at poll cadence (the
                // class doc's throttle discipline). Wave 7a: the shared base covers
                // graph + jira + gitlab with ONE catch.
                //
                // Due-gate fix (2027-01-01): the stamp set BEFORE the attempt would
                // otherwise hold the type for the FULL poll interval — a RAM-only
                // Graph token pasted 1 s after a scan waited up to 60 min behind
                // "not signed in". Roll it back so the NEXT attempt lands after
                // UnavailableRetryDelay instead. Sound: the LOCAL prerequisite gates
                // (graph disabled/account, missing credentials) throw before any
                // network call; the post-network credential-refusal paths (401/403,
                // consent lost mid-call) retry with one bounded call per delay —
                // negligible against any API rate limit, log throttle unchanged.
                // pollIntervalMinutes' parser floor (1 min) equals
                // the delay → the rollback is a no-op there (documented decision: no
                // config key for the delay).
                _lastAttempt[taskType] = now - pollInterval + UnavailableRetryDelay;
                if (ShouldLogUnavailable(taskType, now))
                    _logger.LogWarning(ex,
                        "collector: adapter '{Adapter}' of '{TaskType}' unavailable — {Reason} " +
                        "(retrying every {RetrySeconds} s until available; further logs hourly)",
                        config.Adapter, taskType, ex.Message,
                        (int)UnavailableRetryDelay.TotalSeconds);
                continue;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "collector: adapter '{Adapter}' of '{TaskType}' failed — next cycle retries",
                    config.Adapter, taskType);
                continue;
            }

            // A successful collect clears the unavailable state — the NEXT
            // unavailability logs at once (no stale throttle window).
            _lastUnavailableLog.Remove(taskType);

            var newItems = await FilterUnseenAsync(taskType, items.Items, now, ct);
            // ItemsCollected counts the ADAPTER's raw output (pre-dedup); the dedup
            // effect shows up in Created (lead decision 10E-a review).
            collected += items.Items.Count;

            // The pass's pending (externalId → requestId) pairs — flushed into the
            // index once per type (single-flight scan: no concurrent in-process
            // writer; SaveSeenIndexAsync merges with the durable file anyway).
            var pending = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in newItems)
            {
                ct.ThrowIfCancellationRequested();
                var record = await CreateFromItemAsync(taskType, config, item, ct);
                if (record is not null)
                {
                    pending[item.ExternalId.Trim()] = record.Id;
                    created++;

                    // 10E-b (§6.10 attachments): inbound files ride AFTER the request
                    // exists — CreateRequestAsync's gate is CLOSED by now (writing
                    // inside it would deadlock); one batched commit per request.
                    await WriteItemAttachmentsAsync(record, item, config, ct);
                }
            }

            // Persist the index (pruned to the retention window) — one atomic write +
            // commit, no-op when unchanged. A failure here is NOT fatal: the request
            // is already committed and the missing entries are rebuilt from
            // metadata.json on the next pass (the corrupt/missing path).
            if (pending.Count > 0)
                await SaveSeenIndexAsync(taskType, pending, now, ct);
        }

        return new CollectorScanSummary(scanned, polled, collected, created);
    }

    // -- dedup (.seen.json) ----------------------------------------------------------------------------------

    /// <summary>
    /// Loads the task type's seen index (missing/corrupt → rebuild from the recent
    /// metadata.json files; parseable → merged with the metadata-derived entries —
    /// review 10E-MINOR-1), prunes to the retention window and returns the items
    /// whose externalId is NOT yet indexed.
    ///
    /// <para><b>Review 10E-MINOR-2 (documented trade-off):</b> the adapter is called
    /// BEFORE the index is loaded — the collector does not know the known externalIds
    /// at adapter time, so an adapter that does per-item work before dedup (the graph
    /// adapter downloads mail attachments inside CollectAsync) re-does it for
    /// already-filed events on every poll. The alternative seams (a seen-hint provider
    /// the adapter consults per item, or a post-dedup fetch callback) would add an
    /// adapter↔service cycle and a wrong-hint failure mode (a false "seen" hint
    /// silently loses an attachment) that is WORSE than the bounded re-download
    /// (MailPageSize-bounded, poll-cadence). The dedup below stays authoritative.</para>
    /// </summary>
    private async Task<List<CollectedRequest>> FilterUnseenAsync(
        string taskType, IReadOnlyList<CollectedRequest> items, DateTimeOffset now, CancellationToken ct)
    {
        if (items.Count == 0)
            return [];

        var seen = await LoadSeenIndexAsync(taskType, now, ct);
        var newItems = new List<CollectedRequest>();
        foreach (var item in items)
        {
            if (!string.IsNullOrWhiteSpace(item.ExternalId) && !seen.ContainsKey(item.ExternalId))
                newItems.Add(item);
        }
        return newItems;
    }

    /// <summary>
    /// Loads the task type's seen index and returns the MERGED, pruned entry set:
    /// <list type="bullet">
    ///   <item><b>missing/corrupt</b> → full rebuild from the recent metadata.json
    ///     files (§6.10 path, persisted so a broken index heals).</item>
    ///   <item><b>parseable</b> → the parsed index MERGED with the entries derived
    ///     from the last <see cref="RequestSeenIndex.RetentionDays"/> days of
    ///     metadata.json files (review 10E-MINOR-1 — the stale-index crash window).
    ///     The metadata walk runs on every load that has items to filter — bounded
    ///     by the retention window; the merge makes the stale case harmless at that
    ///     cost, and heals the durable index when it added anything.</item>
    /// </list>
    /// </summary>
    private async Task<Dictionary<string, SeenEntry>> LoadSeenIndexAsync(
        string taskType, DateTimeOffset now, CancellationToken ct)
    {
        var cutoff = now.AddDays(-RequestSeenIndex.RetentionDays);
        IReadOnlyDictionary<string, SeenEntry>? parsed = null;
        try
        {
            var raw = await _vault.ReadRecordAsync(RequestSeenIndex.FilePath(taskType), ct);
            if (raw is not null)
                parsed = RequestSeenIndex.Parse(raw);
        }
        catch (VaultException ex)
        {
            _logger.LogWarning(ex, "collector: cannot read seen index of '{TaskType}' — rebuilding", taskType);
        }

        if (parsed is null)
        {
            // Missing/corrupt → full rebuild (the §6.10 path, unchanged).
            var entries = await RebuildSeenIndexAsync(taskType, cutoff, ct);
            // The rebuild already respects the cutoff; persist it so a broken index heals
            // instead of rebuilding from disk on every pass.
            await SaveSeenIndexCoreAsync(taskType, entries, now, "requests: rebuild seen index", ct);
            return RequestSeenIndex.Prune(entries, cutoff);
        }

        // Review 10E-MINOR-1 — stale-index merge: the request-create commit and the
        // seen-index save are SEPARATE commits; a crash in between leaves a STALE (not
        // corrupt) index that parses fine — trusting it would re-file the event (a
        // duplicate request + re-downloaded attachments on every poll). metadata.json
        // IS atomically visible (part of the create commit), so the missing entries are
        // derived from it and merged in: the stale case becomes harmless. A DELIBERATE
        // deletion of an entry within the retention window is indistinguishable from a
        // crash leftover and heals the same way — no-duplicate wins (documented
        // decision; the index is a dedup aid, the requests live on permanently).
        var merged = new Dictionary<string, SeenEntry>(parsed, StringComparer.Ordinal);
        var derived = await DeriveSeenEntriesFromMetadataAsync(taskType, cutoff, ct);
        var added = 0;
        foreach (var (externalId, entry) in derived)
            if (merged.TryAdd(externalId, entry))
                added++;

        if (added > 0)
        {
            _logger.LogInformation(
                "collector: merged {Count} metadata-derived entries into the stale seen index of '{TaskType}'",
                added, taskType);
            // Heal the durable index — best-effort (a failed persist merges again on the
            // next load; the requests themselves are already committed).
            await SaveSeenIndexCoreAsync(taskType, merged, now, "requests: heal seen index", ct);
        }

        return RequestSeenIndex.Prune(merged, cutoff);
    }

    /// <summary>
    /// Derives the seen entries (externalId → request) from the metadata.json files
    /// within the retention window — the §6.10 rebuild source AND the merge source for
    /// a stale index (review 10E-MINOR-1). <c>createdAt</c> is the seen-time anchor.
    /// </summary>
    private async Task<Dictionary<string, SeenEntry>> DeriveSeenEntriesFromMetadataAsync(
        string taskType, DateTimeOffset cutoff, CancellationToken ct)
    {
        var entries = new Dictionary<string, SeenEntry>(StringComparer.Ordinal);
        var dataRoot = Path.Combine(
            _vault.RootPath, RequestVaultStore.RootDirectory, taskType, "Data");
        if (!Directory.Exists(dataRoot))
            return entries;

        foreach (var yearDir in Directory.EnumerateDirectories(dataRoot)
                     .OrderBy(d => d, StringComparer.Ordinal))
        {
            var year = ParseSegment(Path.GetFileName(yearDir), 4);
            if (year is null)
                continue;
            foreach (var monthDir in Directory.EnumerateDirectories(yearDir)
                         .OrderBy(d => d, StringComparer.Ordinal))
            {
                var month = ParseSegment(Path.GetFileName(monthDir), 2);
                if (month is null)
                    continue;
                foreach (var dayDir in Directory.EnumerateDirectories(monthDir)
                             .OrderBy(d => d, StringComparer.Ordinal))
                {
                    var day = ParseSegment(Path.GetFileName(dayDir), 2);
                    if (day is null)
                        continue;

                    // Path-date gate BEFORE any file IO — an old day is never opened.
                    if (!TryDate(year.Value, month.Value, day.Value, out var folderDate) ||
                        folderDate < cutoff.Date)
                        continue;

                    foreach (var recordDir in Directory.EnumerateDirectories(dayDir)
                                 .OrderBy(d => d, StringComparer.Ordinal))
                    {
                        ct.ThrowIfCancellationRequested();
                        var metadataFile = Path.Combine(recordDir, "metadata.json");
                         var metadata = await _vault.ReadRecordAsync(metadataFile, ct);
                         if (metadata is null)
                            continue;

                        var record = RequestMetadataFile.Parse(
                             metadata,
                            taskType,
                            $"requests/{taskType}/Data/…");
                        if (record?.ExternalId is null || record.CreatedAt < cutoff)
                            continue;

                        entries.TryAdd(record.ExternalId, new SeenEntry(record.Id, record.CreatedAt));
                    }
                }
            }
        }

        return entries;
    }

    /// <summary>
    /// Rebuild fallback (§6.10: "rebuilds the index from recent metadata.json files
    /// when missing/corrupt") — the full derive walk plus the rebuild log line.
    /// </summary>
    private async Task<Dictionary<string, SeenEntry>> RebuildSeenIndexAsync(
        string taskType, DateTimeOffset cutoff, CancellationToken ct)
    {
        var entries = await DeriveSeenEntriesFromMetadataAsync(taskType, cutoff, ct);
        _logger.LogInformation(
            "collector: rebuilt seen index of '{TaskType}' from metadata ({Count} entries)",
            taskType, entries.Count);
        return entries;
    }

    /// <summary>
    /// Persists the pass's new entries: re-reads the durable index, MERGES the pending
    /// (externalId → requestId) pairs (an external writer between create and save is
    /// never clobbered — both sides survive), prunes to the retention window, writes
    /// atomically + commits.
    /// </summary>
    private async Task SaveSeenIndexAsync(
        string taskType,
        IReadOnlyDictionary<string, string> pending,
        DateTimeOffset now,
        CancellationToken ct)
    {
        IReadOnlyDictionary<string, SeenEntry> current;
        try
        {
            var raw = await _vault.ReadRecordAsync(RequestSeenIndex.FilePath(taskType), ct);
            current = raw is null ? new Dictionary<string, SeenEntry>()
                : RequestSeenIndex.Parse(raw) ?? new Dictionary<string, SeenEntry>();
        }
        catch (VaultException ex)
        {
            _logger.LogWarning(ex,
                "collector: cannot re-read seen index of '{TaskType}' before write — writing merged state", taskType);
            current = new Dictionary<string, SeenEntry>();
        }

        var merged = new Dictionary<string, SeenEntry>(current, StringComparer.Ordinal);
        foreach (var (externalId, requestId) in pending)
            merged[externalId] = new SeenEntry(requestId, now);

        await SaveSeenIndexCoreAsync(taskType, merged, now, $"requests: update seen index ({taskType})", ct);
    }

    private async Task SaveSeenIndexCoreAsync(
        string taskType, IReadOnlyDictionary<string, SeenEntry> entries,
        DateTimeOffset now, string commitMessage, CancellationToken ct)
    {
        var pruned = RequestSeenIndex.Prune(entries, now.AddDays(-RequestSeenIndex.RetentionDays));
        try
        {
            await _vault.WriteRecordAsync(
                RequestSeenIndex.FilePath(taskType),
                RequestSeenIndex.Serialize(pruned),
                commitMessage,
                expectedHash: null,
                commit: true,
                ct: ct);
        }
        catch (Exception ex)
        {
            // Not fatal: the requests are committed; the next pass rebuilds the index
            // from metadata.json (the missing/corrupt path) and dedup stays sound.
            _logger.LogWarning(ex,
                "collector: cannot persist seen index of '{TaskType}' — will rebuild next pass", taskType);
        }
    }

    // -- item filing -----------------------------------------------------------------------------------------

    /// <summary>
    /// Truncation marker for an oversized adapter body — lands INSIDE
    /// <see cref="RequestLimits.MaxBodyLength"/> and states that Eva capped the
    /// content (a Teams chat body carries the FULL message text; an uncapped body
    /// would fail the pipeline's body limit on every poll — forever). Canonical
    /// value: <see cref="RequestLimits.BodyTruncationMarker"/> — shared with the
    /// mail body formatter, so a pre-capped body is never marked twice.
    /// </summary>
    private const string BodyTruncationMarker = RequestLimits.BodyTruncationMarker;

    /// <summary>
    /// Caps a subject at <see cref="RequestLimits.MaxSubjectLength"/> — the ellipsis
    /// marker lands INSIDE the limit (the pipeline's create validation would reject an
    /// overlong subject; an adapter item must be FILED capped, never rejected forever).
    /// Same discipline as the graph adapter's Teams preview truncation.
    /// </summary>
    private static string TruncateSubject(string subject) =>
        subject.Length <= RequestLimits.MaxSubjectLength
            ? subject
            : string.Concat(subject.AsSpan(0, RequestLimits.MaxSubjectLength - 1), "…");

    /// <summary>
    /// Caps a sender name at <see cref="RequestLimits.MaxParticipantLength"/> (it
    /// becomes the request's first participant — the same cap
    /// <c>ValidateCreateInput</c> enforces; an oversized sender would otherwise fail
    /// forever). Ellipsis marker inside the limit.
    /// </summary>
    private static string TruncateParticipant(string participant) =>
        participant.Length <= RequestLimits.MaxParticipantLength
            ? participant
            : string.Concat(participant.AsSpan(0, RequestLimits.MaxParticipantLength - 1), "…");

    /// <summary>
    /// Caps a body at <see cref="RequestLimits.MaxBodyLength"/> with the explicit
    /// <see cref="BodyTruncationMarker"/> (inside the limit). Null/short bodies pass
    /// through unchanged.
    /// </summary>
    private static string? TruncateBody(string? body) =>
        body is { Length: > RequestLimits.MaxBodyLength }
            ? string.Concat(
                body.AsSpan(0, RequestLimits.MaxBodyLength - BodyTruncationMarker.Length),
                BodyTruncationMarker)
            : body;

    /// <summary>
    /// Files one collected item as a request through the pipeline path (ONE commit,
    /// cache mirror, <c>request-updated</c> SSE, log actor <c>collector</c>). Returns
    /// the new request record (the caller writes its attachments into
    /// <see cref="RequestRecord.DataPath"/> afterwards — 10E-b), or null when the
    /// item was skipped (no/oversized externalId, no subject) or the create failed —
    /// a skipped/failed item stays UNSEEN, the next pass retries it.
    ///
    /// <para><b>Domain limits (review 10E-MAJOR):</b> the item's subject, body and
    /// sender are CAPPED to the <see cref="RequestLimits"/> values BEFORE validation —
    /// the SAME limits the pipeline's create path enforces (single source:
    /// <see cref="RequestLimits"/>). An uncapped item would throw inside the create,
    /// be swallowed by the catch-all below and stay UNSEEN forever — re-collected and
    /// re-failed on EVERY poll (log spam, attachments re-downloaded each cycle). With
    /// the caps here an oversized item is FILED with truncated fields instead
    /// (subject/sender end in an ellipsis, the body carries an explicit truncation
    /// marker). The externalId is the dedup IDENTITY and is never truncated — an
    /// oversized one is skipped (a collision-prone truncated key would mis-dedup
    /// other events).</para>
    /// </summary>
    private async Task<RequestRecord?> CreateFromItemAsync(
        string taskType, TaskTypeConfig config, CollectedRequest item, CancellationToken ct)
    {
        var externalId = item.ExternalId?.Trim() ?? string.Empty;
        if (externalId.Length == 0)
        {
            _logger.LogWarning("collector: '{TaskType}' item without externalId — skipped", taskType);
            return null;
        }
        if (externalId.Length > RequestLimits.MaxExternalIdLength)
        {
            // Identity key — NEVER truncated (a truncated externalId could collide
            // with a different event and mis-dedup it). Pathological (> 512 chars):
            // skip with a warning, the pass continues.
            _logger.LogWarning(
                "collector: '{TaskType}' item externalId exceeds {Max} characters — skipped",
                taskType, RequestLimits.MaxExternalIdLength);
            return null;
        }
        if (string.IsNullOrWhiteSpace(item.Subject))
        {
            _logger.LogWarning(
                "collector: '{TaskType}' item '{ExternalId}' without subject — skipped",
                taskType, externalId);
            return null;
        }

        // Cap the adapter-supplied text fields to the domain limits (review 10E-MAJOR —
        // see the method doc): trim first, then truncate so the marker stays inside the
        // limit. The pipeline re-normalizes (subject one-liner) — normalization never
        // grows text, so a capped input stays capped.
        var subject = TruncateSubject(item.Subject.Trim());
        var body = TruncateBody(item.Body);
        var sender = item.SenderName?.Trim();

        try
        {
            var input = new CreateRequestInput(
                taskType,
                subject,
                body,
                null, // priority — adapters do not set it in v1; the ReviewApp can refine
                externalId,
                string.IsNullOrEmpty(sender) ? null : [TruncateParticipant(sender)],
                new RequestSource(
                    string.IsNullOrWhiteSpace(item.SourceKind) ? config.Adapter : item.SourceKind.Trim(),
                    externalId,
                    item.SourceUrl),
                item.Timestamp);

            var record = await _pipeline.CreateAsync(input, ct, RequestLogEvent.ActorCollector);
            _logger.LogInformation(
                "collector: filed '{ExternalId}' as {TaskType}/{Id}", externalId, taskType, record.Id);
            return record;
        }
        catch (Exception ex)
        {
            // One broken item never sinks the pass — it stays unseen and retries.
            _logger.LogWarning(ex,
                "collector: '{TaskType}' item '{ExternalId}' failed — will retry next cycle",
                taskType, externalId);
            return null;
        }
    }

    /// <summary>
    /// True when the "unavailable" warning of this type may be logged now: the first
    /// unavailability logs at once; later ones only after
    /// <see cref="UnavailableLogInterval"/> (hourly). The state is cleared by a
    /// successful collect (the caller), so a re-entry logs immediately.
    /// </summary>
    private bool ShouldLogUnavailable(string taskType, DateTimeOffset now)
    {
        if (_lastUnavailableLog.TryGetValue(taskType, out var last) &&
            now - last < UnavailableLogInterval)
            return false;
        _lastUnavailableLog[taskType] = now;
        return true;
    }

    /// <summary>
    /// Writes one collected item's inbound attachments into its data folder
    /// (10E-b, §6.10 "Attachments"): sanitized + collision-resolved names (never
    /// overwrite), the per-task-type size limit from the config
    /// (<c>settings.maxAttachmentMb</c>, default 25 — over it a placeholder note
    /// replaces the file), references recorded in <c>request.md</c>, and ONE Git
    /// commit for the whole request ("requests: attachments for &lt;id&gt;" — never
    /// per file). Runs strictly AFTER the request exists (the create transaction's
    /// gate is closed — no deadlock) and outside it.
    ///
    /// <para>Best-effort by design: the request is already filed and .seen.json will
    /// mark the event seen — a failed attachment is NOT retried by a later pass
    /// (documented limitation; a re-delivered event is the only path back). What
    /// review 10E-MINOR-3 adds: a failed attempt is recorded in the request's
    /// <c>log.jsonl</c> (<c>collector.attachment_failed</c>, sanitized names + sizes +
    /// error, NEVER contents) — without it the loss would leave no durable trace.
    /// The append itself is best-effort too (its own failure is logged, never fatal;
    /// <see cref="CancellationToken.None"/> so the very cancellation that interrupted
    /// the pass cannot skip the audit line). The commit is non-fatal: the files are
    /// durable on disk and the startup flush commits them.</para>
    /// </summary>
    private async Task WriteItemAttachmentsAsync(
        RequestRecord record, CollectedRequest item, TaskTypeConfig config, CancellationToken ct)
    {
        if (item.Attachments is not { Count: > 0 })
            return;

        var maxAttachmentMb = RequestAttachments.ParseMaxAttachmentMb(config.Settings);
        var results = new List<AttachmentWriteResult>();
        var failures = new List<(string Name, long Bytes, string Error)>();
        foreach (var attachment in item.Attachments)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                results.Add(await RequestAttachments.WriteInboundAsync(
                    _vault, record.DataPath, attachment.OriginalName, attachment.Content,
                    maxAttachmentMb, ct));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "collector: attachment '{Name}' ({Bytes} bytes) of {TaskType}/{Id} could not be " +
                    "written — the request stays filed without it",
                    RequestText.OneLine(attachment.OriginalName), attachment.Content.Length,
                    record.TaskType, record.Id);
                failures.Add((
                    RequestAttachments.SanitizeName(attachment.OriginalName),
                    attachment.Content.Length,
                    ex.Message));
            }
        }

        // Review 10E-MINOR-3: the event stays SEEN even when an attachment write
        // failed — the log.jsonl audit line is the only durable trace of the loss.
        if (failures.Count > 0)
        {
            var detail = string.Join("; ", failures.Select(f =>
                $"'{f.Name}' ({f.Bytes} bytes): {RequestText.OneLine(f.Error)}"));
            try
            {
                await _store.AppendLogEventAsync(record.DataPath,
                    RequestLogEvent.CollectorAttachmentFailed(_clock(), detail),
                    commitMessage: string.Empty, commit: false, ct: CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "collector: could not append the attachment-failure event to {TaskType}/{Id}'s " +
                    "log.jsonl — the attempt stays in the service log only",
                    record.TaskType, record.Id);
            }
        }

        if (results.Count == 0 && failures.Count == 0)
            return; // nothing written, nothing failed — nothing to reference or commit

        // Relative references in request.md keep the data folder self-contained
        // (§6.10); an external change between read and write is best-effort (the
        // files are already on disk). Only when at least one file/placeholder landed.
        if (results.Count > 0 &&
            !await RequestAttachments.AppendReferencesAsync(_vault, record.DataPath, results, ct))
            _logger.LogWarning(
                "collector: could not reference the attachments in {TaskType}/{Id}'s request.md " +
                "(external change?) — the files are on disk", record.TaskType, record.Id);

        try
        {
            await _vault.CommitPendingAsync(
                results.Count > 0
                    ? $"requests: attachments for {record.Id}"
                    : $"requests: attachment failure log for {record.Id}",
                ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "collector: could not commit the attachments of {TaskType}/{Id} — " +
                "the startup flush will", record.TaskType, record.Id);
        }
    }

    // -- helpers ------------------------------------------------------------------------------------------------

    private static int? ParseSegment(string name, int expectedLength) =>
        name.Length == expectedLength && int.TryParse(name, NumberStyles.None,
            CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : null;

    private static bool TryDate(int year, int month, int day, out DateTimeOffset date)
    {
        date = default;
        try
        {
            date = new DateTimeOffset(year, month, day, 0, 0, 0, TimeSpan.Zero);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }
}
