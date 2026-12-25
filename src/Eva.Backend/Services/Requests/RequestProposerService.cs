using System.Text;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Llm;
using Eva.Backend.Services.Skills;
using Eva.Backend.Services.Storage.Vault;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Requests;

/// <summary>Result of one proposer pass over a single request (§6.10 Proposer).</summary>
public sealed record ProposeOutcome(
    string RequestId,
    string TaskType,
    ProposeOutcomeStatus Status,
    /// <summary>proposal.failed events after the last requeue marker (the attempt count).</summary>
    int FailureCount,
    /// <summary>True when this pass moved the pointer into 01-Requests/_failed/.</summary>
    bool Archived,
    string? Detail);

/// <summary>What one proposer pass did: Proposed (transition ran), Failed (retry
/// accounted) or Skipped (not the proposer's turn — pointer gone/not in 01).</summary>
public enum ProposeOutcomeStatus
{
    Proposed,
    Failed,
    Skipped,
}

/// <summary>
/// The real proposer (§6.10/SPECS2 §5.2 — reader of 01, writer of 02, in-process):
/// for each pointer in <c>01-Requests</c> it reads <c>request.md</c> +
/// <c>metadata.json</c>, discovers the task-type-filtered <c>skills/*/Skill.md</c>
/// contracts, calls the configured <see cref="ILlmProvider"/> (§6.3; MockProvider
/// default per §13 — the mock answers with a deterministic, contract-valid proposal so
/// the whole chain runs without models) with <c>Agents.md</c> + the skill contents +
/// the request, STRICTLY validates the answer against the skill contracts (unknown
/// skill / task-type mismatch / unresolvable implementedBy / oversized fields are
/// parse errors, never persisted), and rides the validated actions through
/// <see cref="RequestPipelineService.ProposeAsync"/> (proposal.md + action-NN stubs +
/// <c>proposal.created</c> log + metadata flip + pointer move 01 → 02 — ONE commit,
/// SSE, cache mirror).
///
/// Failure handling (§6.10: "on LLM/parse failure the pointer stays in 01 with a
/// retry counter; after N attempts it moves to 01-Requests/_failed/ (manual retry
/// only)"): the retry counter is SIDE-CAR-FREE — it is the count of <c>proposal.failed</c>
/// log.jsonl events (metadata.json stays verbatim per SPECS2 §3.3; the log is the
/// declared single source of truth for the event trail and survives restarts). After
/// <see cref="RequestOptions.MaxProposeAttempts"/> failures the pointer is moved into
/// the <c>_failed</c> quarantine (a human moves it back to retry — the proposer detects
/// the requeue via the log and resets the counter, see ProposalRequeued).
///
/// The LLM leg is bounded by the same 15 s CTS discipline as the other LLM paths.
/// The trigger: <see cref="RequestProposerLoopService"/> (BackgroundService +
/// PeriodicTimer, <c>requests:proposeScanSeconds</c> default 60 — lead decision,
/// wired in 10C) ticks <see cref="ScanAndProposeAsync"/> (single-flight), and the
/// E2E-gated endpoint drives single requests for tests.
/// </summary>
public sealed class RequestProposerService
{
    /// <summary>LLM leg bound — the same CTS discipline as TodoProposalService/VoiceTodoExtraction.</summary>
    public static readonly TimeSpan LlmTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Upper bound of 01-Requests pointers one scan pass proposes (bounded fan-out).</summary>
    public const int MaxScanPerPass = 100;

    private readonly RequestVaultStore _store;
    private readonly RequestPipelineService _pipeline;
    private readonly SkillDiscoveryService _discovery;
    private readonly ILlmProvider _provider;
    private readonly RequestOptions _options;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ILogger<RequestProposerService> _logger;

    /// <summary>
    /// Single-flight guard for <see cref="ScanAndProposeAsync"/>: a busy scan is
    /// SKIPPED (never queued) — the loop service ticks into this, and a slow LLM pass
    /// must not stack scans on top of each other.
    /// </summary>
    private readonly SemaphoreSlim _scanGate = new(1, 1);

    public RequestProposerService(
        RequestVaultStore store,
        RequestPipelineService pipeline,
        SkillDiscoveryService discovery,
        ILlmProvider provider,
        RequestOptions? options = null,
        Func<DateTimeOffset>? clock = null,
        ILogger<RequestProposerService>? logger = null)
    {
        _store = store;
        _pipeline = pipeline;
        _discovery = discovery;
        _provider = provider;
        _options = options ?? new RequestOptions();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _logger = logger ?? NullLogger<RequestProposerService>.Instance;
    }

    // -- single request ------------------------------------------------------------------------------

    /// <summary>
    /// Runs one proposer pass over a single request. Returns the outcome instead of
    /// throwing for LLM/parse/vault-retry failures (the retry bookkeeping IS the
    /// outcome); <see cref="RequestConflictException"/> from the transition itself
    /// (pointer moved externally, illegal state) propagates — the caller decides.
    /// </summary>
    public async Task<ProposeOutcome> ProposeOneAsync(
        string taskType, string requestId, CancellationToken ct = default)
    {
        taskType = TaskTypeNames.EnsureValid(taskType);
        if (!RequestIds.IsValid(requestId))
            throw new ArgumentException($"'{requestId}' is not a valid request id");

        // The pointer location is authoritative (§6.10): only a pointer sitting in
        // 01-Requests is the proposer's work. Anything else is skipped, not an error.
        var pointer = await _store.FindPointerAsync(taskType, requestId, ct);
        if (pointer is null || pointer.Value.Stage != RequestStage.Requested)
            return new ProposeOutcome(requestId, taskType, ProposeOutcomeStatus.Skipped,
                FailureCount: 0, Archived: false,
                Detail: pointer is null
                    ? "no pointer — request is not in 01-Requests"
                    : $"pointer is in {RequestVaultStore.FolderFor(pointer.Value.Stage)} — not the proposer's stage");

        var dataPath = pointer.Value.DataPath;

        // -- retry bookkeeping (sidecar-free: the log IS the counter) ---------------------------------
        var log = await _store.ReadLogAsync(dataPath, ct);
        if (await HandleManualRequeueAsync(dataPath, log, ct))
            log = await _store.ReadLogAsync(dataPath, ct); // re-read: carries the requeued marker
        var failures = CountFailures(log);

        if (failures >= _options.MaxProposeAttempts)
        {
            // Defensive: the budget was exhausted but the pointer never left 01 (the
            // archive move failed externally). Requeue detection above normally covers
            // this; archive once more so the quarantine holds.
            return await ArchiveAsync(taskType, requestId, dataPath, failures,
                "retry budget exhausted (pointer never archived)", ct);
        }

        // -- input (request.md + metadata.json) ---------------------------------------------------------
        var metadata = await _store.ReadDataFileAsync(dataPath, "metadata.json", ct);
        var record = metadata is null
            ? null
            : RequestMetadataFile.Parse(metadata, taskType, dataPath);
        if (record is null)
            return await RecordFailureAsync(taskType, requestId, dataPath, failures,
                "metadata.json is missing or unparseable", ct);

        var requestMarkdown = await _store.ReadDataFileAsync(dataPath, "request.md", ct);

        // -- discovery (§6.10: scan at proposal time, filtered by taskTypes incl. [*]) ------------------
        var skills = await _discovery.ForTaskTypeAsync(taskType, ct);
        if (skills.Count == 0)
            return await RecordFailureAsync(taskType, requestId, dataPath, failures,
                $"no skills discovered for task type '{taskType}' — add a Skill.md (taskTypes [{SkillRecord.AllTaskTypesMarker}] or '{taskType}')", ct);

        // -- LLM leg (bounded 15 s) → strict parse → contract validation --------------------------------
        var agentsMd = await _store.ReadVaultFileAsync(AgentsMdDefaults.FileName, ct);
        IReadOnlyList<ProposeActionInput>? actions;
        LlmResponse response; // for the model provenance of proposal.md (success path only)
        try
        {
            var prompt = RequestProposalPrompts.Build(taskType, agentsMd ?? string.Empty, skills, record, requestMarkdown);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(LlmTimeout);
            response = await _provider.CompleteAsync(
                new LlmRequest(
                    Messages: [new LlmMessage("user", prompt)],
                    Temperature: 0,
                    Background: true),
                timeout.Token);
            actions = RequestProposalParser.Parse(response.Text, taskType, skills);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                "request {Id}: LLM proposal path timed out after {Seconds}s ({Provider}) — retry path",
                requestId, LlmTimeout.TotalSeconds, _provider.Info.Id);
            return await RecordFailureAsync(taskType, requestId, dataPath, failures,
                $"LLM call timed out after {LlmTimeout.TotalSeconds:0}s ({_provider.Info.Id})", ct);
        }
        catch (BackgroundLlmDisabledException ex)
        {
            // Review 10C-NIT-4 (deferred to 10D-1): the configured provider REFUSES
            // background calls (Copilot backgroundCalls=false — §16 Phase-9 precedent).
            // That is a CONFIG problem, not a proposal problem: log the actionable
            // detail (the setting to enable) instead of quarantining on the generic
            // exception shape. Decision: NO pre-loop capability check — ILlmProvider
            // has no capability surface and a stale check is worse than none; the
            // standard retry path runs (the budget quarantines after
            // MaxProposeAttempts), so fixing the config + moving the pointer back
            // retries exactly like any other failure.
            _logger.LogError(ex,
                "request {Id}: {Message} — enable the provider's background-calls opt-in " +
                "(e.g. llm:githubCopilot:backgroundCalls) or stop the proposer loop " +
                "(requests:proposeLoop:enabled=false)", requestId, ex.Message);
            return await RecordFailureAsync(taskType, requestId, dataPath, failures,
                $"background calls disabled ({ex.Message}) — enable the provider's " +
                "background-calls opt-in (e.g. llm:githubCopilot:backgroundCalls) or " +
                "disable the proposer loop", ct);
        }
        catch (Exception ex)
        {
            // Provider errors AND contract violations (ProposalException) — both are
            // retry-path failures; the error text is logged, never blindly persisted.
            _logger.LogWarning(ex, "request {Id}: proposal pass failed ({Provider}) — retry path",
                requestId, _provider.Info.Id);
            var detail = ex is ProposalException
                ? $"proposal contract violation: {ex.Message}"
                : $"{ex.GetType().Name}: {ex.Message}";
            return await RecordFailureAsync(taskType, requestId, dataPath, failures, detail, ct);
        }

        // -- success: the durable transition (proposal.md + action stubs + log + pointer → 02) ----------
        // Model provenance for proposal.md frontmatter: provider id + the model the
        // provider itself reports (MockProvider: "mock-1"; real providers: the chat
        // model id) — the reviewer sees WHO proposed the actions.
        var proposed = await _pipeline.ProposeAsync(
            taskType, requestId, actions,
            model: $"{_provider.Info.Id}/{response.ModelId}", ct: ct);
        _logger.LogInformation(
            "request {Id}: proposed via {Provider} ({Actions} actions, attempt {Failure})",
            requestId, _provider.Info.Id, actions.Count, failures + 1);
        return new ProposeOutcome(proposed.Id, taskType, ProposeOutcomeStatus.Proposed,
            failures, Archived: false, Detail: $"{actions.Count} actions via {_provider.Info.Id}");
    }

    // -- scan (the future scheduler loop's unit of work) ---------------------------------------------------

    /// <summary>
    /// One scan pass: proposes every pointer sitting in <c>01-Requests</c> across all
    /// task types (bounded by <see cref="MaxScanPerPass"/>). The _failed subfolder is
    /// NOT descended into (quarantine = manual retry only). Skips individual pointers
    /// on failure — one broken request never sinks the pass.
    /// </summary>
    public async Task<IReadOnlyList<ProposeOutcome>> ScanAndProposeAsync(CancellationToken ct = default)
    {
        // Single-flight: a busy scan is skipped, never queued (the loop ticks into
        // this; a slow LLM pass must not stack scans).
        if (!await _scanGate.WaitAsync(0, ct))
        {
            _logger.LogDebug("proposer scan already running — this tick is skipped");
            return [];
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

    private async Task<IReadOnlyList<ProposeOutcome>> ScanCoreAsync(CancellationToken ct)
    {
        var outcomes = new List<ProposeOutcome>();
        var requestsRoot = Path.Combine(_store.RootPath, RequestVaultStore.RootDirectory);
        if (!Directory.Exists(requestsRoot))
            return outcomes;

        var proposed = 0;
        foreach (var taskTypeDir in Directory.EnumerateDirectories(requestsRoot).OrderBy(d => d, StringComparer.Ordinal))
        {
            if (proposed >= MaxScanPerPass)
                break;
            ct.ThrowIfCancellationRequested();

            var taskType = Path.GetFileName(taskTypeDir);
            if (!IsPathSafeSegment(taskType))
                continue;
            // Format gate BEFORE ProposeOneAsync (review 10C-NIT-6): a foreign folder
            // name (lowercase, stray) would otherwise throw through TaskTypeNames.
            // EnsureValid on every 60 s pass — one warning per tick, forever. A
            // collector never produces such a folder; a silent skip is the honest answer.
            if (!TaskTypeNames.IsValid(taskType))
                continue;

            // Ownership boundary — todo proposals are generated INLINE at
            // todo-creation time (TodoProposalService.EnsureProposalsAsync: due
            // date → reminder, else text.copy). The generic proposer has no todo
            // context: for a ToDo request it would propose `todo.create` —
            // duplicating an EXISTING todo — and could win the commit race
            // against the inline pass (observed 2026-12-25 run 4: the scan's
            // propose committed first, the inline ProposeAsync hit
            // RequestConflictException 'cannot be proposed from status proposed'
            // and aborted, the todo kept the generic suggestion instead of the
            // due-date reminder). The inline path owns ToDo proposals; the scan
            // never touches that task type.
            if (string.Equals(taskType, TaskTypeNames.TodoTaskType, StringComparison.Ordinal))
                continue;

            var pointerDir = Path.Combine(taskTypeDir, "Workflow", RequestVaultStore.RequestedFolder);
            if (!Directory.Exists(pointerDir))
                continue;

            foreach (var pointerFile in Directory.EnumerateFiles(pointerDir, "*" + RequestVaultStore.PointerExtension)
                         .OrderBy(f => f, StringComparer.Ordinal))
            {
                if (proposed >= MaxScanPerPass)
                    break;
                ct.ThrowIfCancellationRequested();

                var stem = Path.GetFileNameWithoutExtension(pointerFile);
                if (!RequestIds.IsValid(stem))
                    continue; // not a request pointer (stray file) — skip

                try
                {
                    var outcome = await ProposeOneAsync(taskType, stem, ct);
                    outcomes.Add(outcome);
                    if (outcome.Status == ProposeOutcomeStatus.Proposed ||
                        outcome.Status == ProposeOutcomeStatus.Failed)
                        proposed++;
                }
                catch (Exception ex)
                {
                    // One broken request never sinks the pass — log and continue.
                    _logger.LogWarning(ex, "scan: request '{TaskType}/{Id}' failed — skipped", taskType, stem);
                }
            }
        }

        return outcomes;
    }

    // -- failure paths --------------------------------------------------------------------------------------

    /// <summary>
    /// Logs <c>proposal.failed</c> (actor proposer, the error detail) — one commit per
    /// failure (user-paced, rare). When the budget is exhausted the same pass logs
    /// <c>proposal.archived</c> and moves the pointer into the _failed quarantine.
    /// </summary>
    private async Task<ProposeOutcome> RecordFailureAsync(
        string taskType, string requestId, string dataPath, int failures, string detail, CancellationToken ct)
    {
        var attempt = failures + 1;
        await _store.AppendLogEventAsync(dataPath,
            RequestLogEvent.ProposalFailed(_clock(), detail),
            commitMessage: $"requests: proposal failed {requestId} ({attempt})",
            commit: true, ct: ct);

        if (attempt >= _options.MaxProposeAttempts)
            return await ArchiveAsync(taskType, requestId, dataPath, attempt, detail, ct);

        _logger.LogWarning(
            "request {Id}: proposal attempt {Attempt}/{Max} failed — {Detail}",
            requestId, attempt, _options.MaxProposeAttempts, detail);
        return new ProposeOutcome(requestId, taskType, ProposeOutcomeStatus.Failed,
            attempt, Archived: false, Detail: detail);
    }

    /// <summary>
    /// Quarantine: writes the <c>proposal.archived</c> marker FIRST (uncommitted), then
    /// moves the pointer into <c>01-Requests/_failed/</c> — the move's commit carries
    /// the marker (review 10D-m6: ONE commit covers marker + move, so a crash between
    /// the two leaves NEITHER in history and the startup reconcile never sees a
    /// half-transition). Manual retry = a human moves the pointer back; the proposer
    /// detects the requeue via the log marker and resets the failure counter.
    ///
    /// An archive CONFLICT (the _failed slot already exists) is logged LOUD and the
    /// uncommitted marker is WITHDRAWN (rewrite without its line — committed history
    /// is untouched): a dangling <c>proposal.archived</c> would falsely trigger the
    /// manual-requeue detection and cycle the retry counter forever
    /// (review 10C-NIT-3; review 10D-m6 makes marker + move atomic).
    /// </summary>
    private async Task<ProposeOutcome> ArchiveAsync(
        string taskType, string requestId, string dataPath, int failures, string detail, CancellationToken ct)
    {
        var marker = RequestLogEvent.ProposalArchived(_clock(), failures, detail);
        var markerWritten = false;
        try
        {
            // Marker FIRST (uncommitted) — the move's commit below carries it.
            await _store.AppendLogEventAsync(dataPath, marker,
                commitMessage: string.Empty, commit: false, ct: ct);
            markerWritten = true;

            await _store.MovePointerToFailedAsync(taskType, requestId,
                $"requests: archive {requestId} to _failed after {failures} attempts", ct: ct);
        }
        catch (RequestConflictException ex)
        {
            // Undo the uncommitted marker (only when WE wrote it — a conflict inside
            // the append itself leaves nothing to withdraw), then stay LOUD: the
            // pointer stays in 01, the budget stays exhausted, and every subsequent
            // pass re-tries the archive until a human intervenes (move/rename the
            // occupying quarantine file).
            if (markerWritten)
                await _store.UndoLastLogEventAsync(dataPath, marker, ct);

            _logger.LogError(
                "request {Id}: archive CONFLICT — {Detail} (manual intervention required: " +
                "the _failed slot is occupied)", requestId, ex.Message);
            return new ProposeOutcome(requestId, taskType, ProposeOutcomeStatus.Failed,
                failures, Archived: false, Detail: $"archive conflict: {ex.Message}");
        }

        _logger.LogWarning(
            "request {Id}: proposal budget exhausted ({Attempts}/{Max}) — pointer moved to _failed (manual retry only)",
            requestId, failures, _options.MaxProposeAttempts);
        return new ProposeOutcome(requestId, taskType, ProposeOutcomeStatus.Failed,
            failures, Archived: true, Detail: detail);
    }

    // -- retry counter helpers (the log IS the counter) --------------------------------------------------------

    /// <summary>
    /// Detects the MANUAL-RETRY requeue (§6.10: _failed pointers are moved back by a
    /// human): a <c>proposal.archived</c> event exists and no <c>proposal.requeued</c>
    /// follows it while the pointer sits in 01 → the move-back happened. Logs the
    /// requeue (actor <c>user</c> — the retry was triggered by the user; the proposer
    /// only observes it) so the failure counter resets. A stray archived event whose
    /// move never committed (crash between marker and move — review 10D-m6 makes both
    /// ride ONE commit, so the window is small) resets the counter too — harmless: the
    /// next failure re-archives, and the alternative would wedge the request forever.
    /// </summary>
    /// <returns>True when a requeue marker was appended (the caller must re-read the log).</returns>
    private async Task<bool> HandleManualRequeueAsync(
        string dataPath, IReadOnlyList<RequestLogEvent> log, CancellationToken ct)
    {
        var lastArchived = -1;
        var lastRequeued = -1;
        for (var i = 0; i < log.Count; i++)
        {
            if (log[i].Event == "proposal.archived") lastArchived = i;
            else if (log[i].Event == "proposal.requeued") lastRequeued = i;
        }

        if (lastArchived < 0 || lastRequeued > lastArchived)
            return false; // no archive, or a requeue already followed it

        await _store.AppendLogEventAsync(dataPath,
            RequestLogEvent.ProposalRequeued(_clock(),
                "pointer manually moved back from _failed — manual retry, failure counter reset"),
            commitMessage: $"requests: requeue {Path.GetFileName(dataPath)} (manual retry)",
            commit: true, ct: ct);
        _logger.LogInformation(
            "request {Path}: manual retry detected — failure counter reset", dataPath);
        return true;
    }

    /// <summary>
    /// The attempt count: <c>proposal.failed</c> events AFTER the last
    /// <c>proposal.requeued</c> marker (no marker = all of them).
    /// </summary>
    private static int CountFailures(IReadOnlyList<RequestLogEvent> log)
    {
        var lastRequeued = -1;
        for (var i = 0; i < log.Count; i++)
            if (log[i].Event == "proposal.requeued")
                lastRequeued = i;

        var count = 0;
        for (var i = lastRequeued + 1; i < log.Count; i++)
            if (log[i].Event == "proposal.failed")
                count++;
        return count;
    }

    /// <summary>True for vault-path-safe folder names (defensive — the scan builds paths).</summary>
    private static bool IsPathSafeSegment(string name) =>
        name.Length > 0 &&
        !name.Contains('/') && !name.Contains('\\') && !name.Contains(':') &&
        name is not "." and not "..";
}
