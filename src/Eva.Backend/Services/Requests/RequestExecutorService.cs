using System.Collections.Concurrent;
using System.Text;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Skills;
using Eva.Backend.Services.Storage.Vault;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Requests;

internal sealed class RequestExecutionDataException(string message) : Exception(message);

/// <summary>
/// One execution leg's result — the handler ran OUTSIDE the pipeline gate (side effects
/// and bounded backoff sleeps must not serialize the workflow); the pipeline applies it
/// under the gate via <see cref="RequestPipelineService.ApplyExecutionAsync"/>.
/// <paramref name="RetryDetails"/> carries the errors of the FAILED-AND-RETRIED attempts
/// (all but the terminal one — the terminal error rides <see cref="ResultText"/>); the
/// pipeline turns them into <c>action.retry</c> audit lines. <paramref name="BodyResolvedDetails"/>
/// carries one audit detail per field the execution-time body fallback injected
/// (§6.8/§6.10 — <see cref="RequestActionBodyFallback"/>); the pipeline turns them into
/// <c>action.body_resolved</c> audit lines (null/empty when the fallback did not fire).
/// </summary>
public sealed record ExecutionLegResult(
    RequestActionStatus Status,
    string ResultText,
    IReadOnlyList<string> RetryDetails,
    IReadOnlyList<string>? BodyResolvedDetails = null);

/// <summary>What one executor pass over a pointer did.</summary>
public enum ExecuteOutcomeStatus
{
    /// <summary>The leg succeeded — the action is <c>executed</c>, the pointer is gone.</summary>
    Executed,
    /// <summary>The leg failed permanently — the action is <c>failed</c>, the pointer is gone.</summary>
    Failed,
    /// <summary>The pointer could not be processed — booked against the dead-letter budget.</summary>
    ProcessingFailed,
    /// <summary>The processing budget is exhausted — the pointer moved to <c>_deadletter/</c>.</summary>
    DeadLettered,
    /// <summary>Nothing to do — the pointer is gone, the state changed externally, or the
    /// action was already terminal (idempotence).</summary>
    Skipped,
}

/// <summary>Outcome of one executor pass over a single action pointer.</summary>
public sealed record ExecuteOutcome(
    string RequestId,
    string TaskType,
    string ActionId,
    ExecuteOutcomeStatus Status,
    /// <summary>Handler attempts made (0 when nothing ran).</summary>
    int Attempts,
    string? Detail,
    /// <summary>The updated request record (when an apply ran).</summary>
    RequestRecord? Record);

/// <summary>
/// The real executor (§6.10/SPECS2 §7 — reader of <c>03-ApprovedActions</c>, in-process):
/// for every action pointer it resolves the skill contract at RUN TIME
/// (<see cref="SkillDiscoveryService.FindAsync"/> — "adding a skill = adding a folder",
/// §6.10), bridges the action into the <see cref="ActionProposal"/> form of the
/// registered §6.8 handler (thin: Summary → Title, Payload → Body + flat YAML Context —
/// handler validation stays authoritative) and executes it with SPECS2 §7.3 failure
/// handling: transient failures retry with exponential backoff, max
/// <see cref="MaxActionAttempts"/> attempts per action per run; permanent failure writes
/// <c>status: failed</c> + the error into the action file's Result section.
///
/// Execution discipline: the HANDLER LEG runs outside the pipeline gate (a 15 s backoff
/// sleep must not block user transitions; requests execute with bounded parallelism),
/// the gated half is <see cref="RequestPipelineService.ApplyExecutionAsync"/> — it
/// re-validates pointer/action state under the gate, so an external change between leg
/// and apply surfaces as a 409 (superseded), never a clobber. Idempotence: an action
/// that is already <c>executed</c>/<c>failed</c> is never re-run — a leftover pointer is
/// cleaned up, a moved/removed pointer is skipped.
///
/// Pointer rules (SPECS2 §7.3): the action pointer is deleted once the action is
/// terminal; the REQUEST finalizes when no approved action remains — all-executed →
/// <c>completed</c>, ≥1 failed → <c>failed</c> (the data folder stays as the permanent
/// audit record; <see cref="RequestPipelineService.RetryFailedRequestAsync"/> is the
/// manual retry). Pointers that repeatedly fail PROCESSING (corrupt/unreadable action
/// files, contradicting state — not action failures) move to
/// <c>03-ApprovedActions/_deadletter/</c> once <see cref="DeadLetterAfter"/>
/// <c>action.processing_failed</c> events have ACCUMULATED for them (the count lives in
/// log.jsonl — sidecar-free, the proposer's counter precedent; it is CUMULATIVE —
/// never reset by successful runs or a manual requeue, review 10D-m5).
///
/// The trigger: <see cref="RequestExecutorLoopService"/> (BackgroundService +
/// PeriodicTimer, <c>requests:executeScanSeconds</c> default 10) ticks
/// <see cref="ScanAndExecuteAsync"/> (single-flight — a busy scan is skipped, never
/// queued), and the E2E-gated endpoint drives single requests.
/// </summary>
public sealed class RequestExecutorService
{
    /// <summary>
    /// Max handler attempts per action per run (SPECS2 §7.3: "max 5 attempts per action
    /// per run"). The counter is the in-run attempt loop — after a crash the action is
    /// still <c>approved</c> with its pointer in 03 and starts fresh; a permanent
    /// failure is terminal (<c>failed</c>) until a manual retry. The
    /// <c>action.retry</c> log events are the audit trail, not the counter.
    /// </summary>
    public const int MaxActionAttempts = 5;

    /// <summary>
    /// Dead-letter budget: the TOTAL number of <c>action.processing_failed</c> events
    /// per action pointer after which the pointer moves to
    /// <c>03-ApprovedActions/_deadletter/</c> (decision: 3 — the same magnitude as the
    /// proposer budget <see cref="RequestOptions.MaxProposeAttempts"/>; processing
    /// failures are vault integrity problems, not transient ones, so they must not
    /// linger for long). The count is CUMULATIVE (review 10D-m5 — the log count never
    /// resets): successful action runs do not decrement it, and a manually requeued
    /// pointer re-quarantines on its next processing failure once the budget is spent.
    /// </summary>
    public const int DeadLetterAfter = 3;

    /// <summary>
    /// Bounded parallelism ACROSS requests (the lead's example bound): the scan keeps at
    /// most this many request groups in flight; each request's pointers run sequentially.
    /// Vault writes serialize on the pipeline gate regardless (single-writer, §6.10) —
    /// the bound caps the scan's fan-out and the handler-leg concurrency.
    /// </summary>
    public const int MaxParallelRequests = 4;

    /// <summary>Upper bound of action pointers one scan pass processes (bounded fan-out).</summary>
    public const int MaxScanPerPass = 100;

    /// <summary>Exponential backoff base — delays between attempts 1→2→4→8 s (≤ 15 s per action).</summary>
    private static readonly TimeSpan BackoffBase = TimeSpan.FromSeconds(1);

    private readonly RequestVaultStore _store;
    private readonly RequestPipelineService _pipeline;
    private readonly SkillDiscoveryService _discovery;
    private readonly ActionHandlerRegistry _registry;
    private readonly RequestOptions _options;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly ILogger<RequestExecutorService> _logger;

    /// <summary>
    /// Single-flight guard for <see cref="ScanAndExecuteAsync"/>: a busy scan is
    /// SKIPPED (never queued) — the loop service ticks into this.
    /// </summary>
    private readonly SemaphoreSlim _scanGate = new(1, 1);

    // An action-file write can fail after the handler has already returned. Retry
    // the local apply, not the external side effect, while this host stays alive.
    private readonly ConcurrentDictionary<(string TaskType, string RequestId, string ActionId), PendingLeg> _pendingLegs = new();
    private sealed record PendingLeg(string DataPath, string? ActionHash, DateTimeOffset FinishedAt, ExecutionLegResult Result);

    public RequestExecutorService(
        RequestVaultStore store,
        RequestPipelineService pipeline,
        SkillDiscoveryService discovery,
        ActionHandlerRegistry registry,
        RequestOptions? options = null,
        Func<DateTimeOffset>? clock = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        ILogger<RequestExecutorService>? logger = null)
    {
        _store = store;
        _pipeline = pipeline;
        _discovery = discovery;
        _registry = registry;
        _options = options ?? new RequestOptions();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _delay = delay ?? Task.Delay;
        _logger = logger ?? NullLogger<RequestExecutorService>.Instance;
    }

    /// <summary>True when the E2E seam is enabled (§13, config-gated, default off).</summary>
    public bool E2eEnabled => _options.E2eEnabled;

    // -- single pointer --------------------------------------------------------------------------------

    /// <summary>
    /// Processes ONE action pointer (<c>&lt;requestId&gt;-action-NN</c> stem, no
    /// extension): leg execution (resolution + handler with backoff) followed by the
    /// gated apply. Never throws for executor-level failures (the outcome IS the result);
    /// <see cref="RequestConflictException"/> from state contradictions propagates as an
    /// outcome, vault-level errors propagate to the scan's per-pointer catch.
    /// </summary>
    public async Task<ExecuteOutcome> ExecutePointerAsync(
        string taskType, string pointerStem, CancellationToken ct = default)
    {
        taskType = TaskTypeNames.EnsureValid(taskType);
        if (!TrySplitPointerStem(pointerStem, out var requestId, out var actionId))
            throw new ArgumentException(
                $"'{pointerStem}' is not a valid action pointer stem (<requestId>-action-NN)");

        var key = (taskType, requestId, actionId);
        var pointerName = pointerStem + RequestVaultStore.PointerExtension;

        // -- locate the pointer (its location is the workflow authority, §6.10) ----------------
        (RequestStage Stage, string PointerPath, string DataPath)? pointer;
        string? dataPath = null;
        try
        {
            pointer = await _store.FindPointerAsync(taskType, requestId, ct);
            if (pointer?.Stage == RequestStage.Approved)
                dataPath = await _store.ReadApprovedPointerTargetAsync(taskType, pointerName, ct);
        }
        catch (Services.Storage.Vault.VaultException ex)
        {
            // The pointer's target cannot be resolved (resolves outside the data root,
            // or the data folder is gone — ResolvePointer refuses both). A PROCESSING
            // failure, not an action failure: dataPath is untrusted/unknown → the
            // pipeline's immediate dead-letter path quarantines the pointer (un-loggable
            // — no trustworthy data folder to count against).
            _pendingLegs.TryRemove(key, out _);
            return await ProcessingFailureAsync(taskType, requestId, pointerName,
                dataPath: null, actionId,
                $"pointer unresolvable: {ex.Message}", ct);
        }

        if (pointer is null || (pointer.Value.Stage == RequestStage.Approved && dataPath is null))
        {
            _pendingLegs.TryRemove(key, out _);
            return Skipped(requestId, taskType, actionId, "no pointer — already consumed or moved");
        }
        if (pointer.Value.Stage != RequestStage.Approved)
        {
            _pendingLegs.TryRemove(key, out _);
            return Skipped(requestId, taskType, actionId,
                $"pointer is in {RequestVaultStore.FolderFor(pointer.Value.Stage)} — not the executor's stage");
        }

        // -- the action file must exist and be approved (idempotence + state gate) --------------
        RequestActionRecord? action;
        try
        {
            action = await _store.ReadActionAsync(dataPath!, actionId, ct);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or IOException or UnauthorizedAccessException))
        {
            // Unreadable/corrupt action file — a PROCESSING failure, not an action failure.
            _pendingLegs.TryRemove(key, out _);
            return await ProcessingFailureAsync(taskType, requestId, pointerName, dataPath,
                actionId, $"action file unreadable: {ex.Message}", ct);
        }

        if (action is null)
        {
            _pendingLegs.TryRemove(key, out _);
            return await ProcessingFailureAsync(taskType, requestId, pointerName, dataPath,
                actionId, "action file missing", ct);
        }

        if (action.Status is RequestActionStatus.Executed or RequestActionStatus.Failed)
        {
            // Terminal action files are durable evidence that no handler should run.
            // Finish the audit and metadata under the pipeline gate before deletion.
            RequestRecord? recovered;
            try
            {
                recovered = await _pipeline.RecoverTerminalActionAsync(taskType, requestId, actionId, dataPath!, ct);
            }
            catch (RequestExecutionDataException ex)
            {
                _pendingLegs.TryRemove(key, out _);
                return await ProcessingFailureAsync(taskType, requestId, pointerName, dataPath, actionId, ex.Message, ct);
            }
            catch (RequestConflictException ex)
            {
                _pendingLegs.TryRemove(key, out _);
                return Skipped(requestId, taskType, actionId, $"recovery superseded: {ex.Message}");
            }
            _pendingLegs.TryRemove(key, out _);
            return new ExecuteOutcome(requestId, taskType, actionId, ExecuteOutcomeStatus.Skipped, 0,
                recovered is null ? "no pointer — already consumed or moved" :
                    $"action already '{RequestVocabulary.ToWire(action.Status)}' — orphan pointer reconciled",
                recovered);
        }

        if (action.Status != RequestActionStatus.Approved)
        {
            _pendingLegs.TryRemove(key, out _);
            return await ProcessingFailureAsync(taskType, requestId, pointerName, dataPath,
                actionId, $"action is '{RequestVocabulary.ToWire(action.Status)}' — only approved actions execute", ct);
        }

        // -- the leg (OUTSIDE the pipeline gate) ---------------------------------------------------
        var record = await LoadRecordAsync(taskType, dataPath!, ct);
        if (record is null || record.Id != requestId || record.TaskType != taskType)
        {
            _pendingLegs.TryRemove(key, out _);
            return await ProcessingFailureAsync(taskType, requestId, pointerName, dataPath,
                actionId, "metadata.json missing, unparseable or mismatched", ct);
        }

        if (_pendingLegs.TryGetValue(key, out var pending) &&
            (pending.DataPath != dataPath || pending.ActionHash != action.Hash))
            return await HoldIncompatibleLegAsync("approved action changed after handler completed — not re-executing");

        var replaying = pending is not null;
        if (pending is null)
        {
            var result = await ExecuteLegAsync(record, action, ct);
            pending = new PendingLeg(dataPath!, action.Hash, _clock(), result);
            _pendingLegs[key] = pending;
        }
        var leg = pending.Result;

        // -- the gated apply (re-validates pointer/action state under the gate) -----------------
        try
        {
            var updated = await _pipeline.ApplyExecutionAsync(taskType, requestId, actionId, leg, ct,
                expectedActionHash: action.Hash, expectedDataPath: dataPath, resultAt: pending.FinishedAt);
            _pendingLegs.TryRemove(key, out _);
            var attempts = replaying ? 0 : leg.RetryDetails.Count + 1;
            return leg.Status == RequestActionStatus.Executed
                ? new ExecuteOutcome(requestId, taskType, actionId, ExecuteOutcomeStatus.Executed,
                    attempts, leg.ResultText, updated)
                : new ExecuteOutcome(requestId, taskType, actionId, ExecuteOutcomeStatus.Failed,
                    attempts, leg.ResultText, updated);
        }
        catch (RequestConflictException ex)
        {
            var currentTarget = await _store.ReadApprovedPointerTargetAsync(taskType, pointerName, ct);
            if (currentTarget is not null &&
                (await _store.ReadActionAsync(currentTarget, actionId, ct))?.Status == RequestActionStatus.Approved)
                return await HoldIncompatibleLegAsync(ex.Message);

            _pendingLegs.TryRemove(key, out _);
            // The state changed between leg and apply (a parallel pass, a human edit) —
            // the side effect already ran; the vault state wins (never clobber).
            _logger.LogWarning(
                "request {Id}/{Action}: apply superseded — {Detail}", requestId, actionId, ex.Message);
            return Skipped(requestId, taskType, actionId, $"superseded: {ex.Message}");
        }
        catch (RequestExecutionDataException ex)
        {
            return await HoldIncompatibleLegAsync(ex.Message);
        }

        async Task<ExecuteOutcome> HoldIncompatibleLegAsync(string detail)
        {
            // Keep the finished leg quarantined in memory while the still-approved
            // file accumulates processing failures; the next scan must not run it.
            var outcome = await ProcessingFailureAsync(taskType, requestId, pointerName, dataPath, actionId, detail, ct);
            if (outcome.Status == ExecuteOutcomeStatus.DeadLettered)
                _pendingLegs.TryRemove(key, out _);
            return outcome;
        }
    }

    /// <summary>
    /// Processes every action pointer of one request SEQUENTIALLY (the lead's
    /// parallelism rule: sequential per request). Returns the last applied record —
    /// <see cref="RequestConflictException"/> when the request has no approved action
    /// pointers at all (nothing to execute).
    /// </summary>
    public async Task<RequestRecord> ExecuteRequestAsync(
        string taskType, string requestId, CancellationToken ct = default)
    {
        taskType = TaskTypeNames.EnsureValid(taskType);
        if (!RequestIds.IsValid(requestId))
            throw new RequestConflictException($"'{requestId}' is not a valid request id");

        // Same single-flight as the scan (review 10D-m3): the E2E endpoint and the
        // loop's scan must never run the same pointers concurrently. A busy scan
        // makes this WAIT for the current pass (the scan's own ticks skip instead
        // of queueing) — the endpoint serializes behind it instead of double-
        // executing an action pointer mid-flight.
        await _scanGate.WaitAsync(ct);
        try
        {
            var stems = await ListActionPointerStemsAsync(taskType, requestId);
            if (stems.Count == 0)
                throw new RequestConflictException(
                    $"request '{requestId}' has no approved action pointers in " +
                    $"{RequestVaultStore.ApprovedFolder}");

            RequestRecord? last = null;
            foreach (var stem in stems)
            {
                ct.ThrowIfCancellationRequested();
                var outcome = await ExecutePointerAsync(taskType, stem, ct);
                if (outcome.Record is not null)
                    last = outcome.Record;
            }

            return last ?? throw new RequestConflictException(
                $"request '{requestId}' has no executable action pointers " +
                "(all pointers were consumed or superseded)");
        }
        finally
        {
            _scanGate.Release();
        }
    }

    // -- scan (the loop's unit of work) ------------------------------------------------------------------

    /// <summary>
    /// One scan pass: processes the action pointers in <c>03-ApprovedActions</c> across
    /// all task types, grouped per request — collection STOPS at
    /// <see cref="MaxScanPerPass"/> pointers (the remainder rides the next tick —
    /// bounded fan-out, §8; review 10D-M1) — sequential within a request, at most
    /// <see cref="MaxParallelRequests"/> request groups in flight. The
    /// <c>_deadletter</c> subfolder is NOT descended into
    /// (quarantine = manual retry only). Skips individual pointers on failure — one
    /// broken pointer never sinks the pass.
    /// </summary>
    public async Task<IReadOnlyList<ExecuteOutcome>> ScanAndExecuteAsync(CancellationToken ct = default)
    {
        // Single-flight: a busy scan is skipped, never queued.
        if (!await _scanGate.WaitAsync(0, ct))
        {
            _logger.LogDebug("executor scan already running — this tick is skipped");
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

    private async Task<IReadOnlyList<ExecuteOutcome>> ScanCoreAsync(CancellationToken ct)
    {
        var outcomes = new List<ExecuteOutcome>();
        var requestsRoot = Path.Combine(_store.RootPath, RequestVaultStore.RootDirectory);
        if (!Directory.Exists(requestsRoot))
            return outcomes;

        // Group the 03 pointers per request (ordinal — deterministic pass order).
        // Capped at MaxScanPerPass (review 10D-M1): collection STOPS at the cap and
        // the remaining pointers ride the NEXT tick — a huge backlog must not fan out
        // without bound (§8 bounded work per tick).
        var groups = new List<(string TaskType, string RequestId, List<string> Stems)>();
        var collected = 0;
        var capped = false;
        foreach (var taskTypeDir in Directory.EnumerateDirectories(requestsRoot)
                     .OrderBy(d => d, StringComparer.Ordinal))
        {
            if (capped)
                break;
            ct.ThrowIfCancellationRequested();
            var taskType = Path.GetFileName(taskTypeDir);
            if (!IsPathSafeSegment(taskType) || !TaskTypeNames.IsValid(taskType))
                continue; // stray/foreign folder — the collector never produces it (10C-NIT-6)

            var pointerDir = Path.Combine(taskTypeDir, "Workflow", RequestVaultStore.ApprovedFolder);
            if (!Directory.Exists(pointerDir))
                continue;

            foreach (var file in Directory.EnumerateFiles(pointerDir, "*" + RequestVaultStore.PointerExtension)
                         .OrderBy(f => f, StringComparer.Ordinal))
            {
                if (collected >= MaxScanPerPass)
                {
                    capped = true;
                    break;
                }

                var stem = Path.GetFileNameWithoutExtension(file);
                if (!TrySplitPointerStem(stem, out var requestId, out _))
                    continue; // not an action pointer (stray file) — skip

                var group = groups.FirstOrDefault(g =>
                    g.TaskType == taskType && g.RequestId == requestId);
                if (group.Stems is null)
                {
                    groups.Add((taskType, requestId, [stem]));
                }
                else
                {
                    group.Stems.Add(stem);
                }

                collected++;
            }
        }

        // Bounded parallelism across requests; sequential within a request.
        using var parallelism = new SemaphoreSlim(MaxParallelRequests);
        var tasks = groups
            .Where(g => g.Stems.Count > 0)
            .Select(g => RunGroupAsync(g, parallelism, outcomes, ct))
            .ToList();
        await Task.WhenAll(tasks);

        return outcomes;
    }

    private async Task RunGroupAsync(
        (string TaskType, string RequestId, List<string> Stems) group,
        SemaphoreSlim parallelism,
        List<ExecuteOutcome> outcomes,
        CancellationToken ct)
    {
        await parallelism.WaitAsync(ct);
        try
        {
            foreach (var stem in group.Stems)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var outcome = await ExecutePointerAsync(group.TaskType, stem, ct);
                    lock (outcomes)
                        outcomes.Add(outcome);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // One broken pointer never sinks the pass — log and continue.
                    _logger.LogWarning(ex,
                        "scan: pointer '{TaskType}/{Stem}' failed — skipped", group.TaskType, stem);
                }
            }
        }
        finally
        {
            parallelism.Release();
        }
    }

    // -- the leg (resolution + handler with backoff) ---------------------------------------------------------

    /// <summary>
    /// Runs the handler leg for one approved action: resolves the skill at RUN TIME
    /// (§6.10), bridges it into the §6.8 <see cref="ActionProposal"/> form and executes
    /// it with exponential-backoff retries (max <see cref="MaxActionAttempts"/> attempts
    /// per run, SPECS2 §7.3). Unresolvable skill / unregistered handler = immediate
    /// permanent failure (deterministic — retrying cannot help). NoAction (the built-in
    /// sentinel) succeeds without a handler call.
    /// </summary>
    public async Task<ExecutionLegResult> ExecuteLegAsync(
        RequestRecord record, RequestActionRecord action, CancellationToken ct)
    {
        var skill = await _discovery.FindAsync(action.Skill, ct);
        if (skill is null)
            return new ExecutionLegResult(RequestActionStatus.Failed,
                $"skill '{action.Skill}' not discovered — the skill folder was removed, renamed " +
                "or its contract is corrupt (fix the vault or re-propose)", []);

        if (string.Equals(skill.ImplementedBy, SkillRecord.NoActionImplementedBy, StringComparison.OrdinalIgnoreCase))
            return new ExecutionLegResult(RequestActionStatus.Executed,
                "NoAction — nothing to execute (built-in sentinel skill)", []);

        if (!_registry.TryResolve(skill.ImplementedBy, out _))
            return new ExecutionLegResult(RequestActionStatus.Failed,
                $"skill '{skill.Name}' resolves to unregistered handler '{skill.ImplementedBy}' " +
                "(§6.8 handler missing)", []);

        // Execution-time body fallback (§6.8/§6.10): an EMPTY body-like field resolves
        // the sibling request.md's body — BEFORE the bridge builds the proposal, so the
        // handler receives the resolved value (handler validation stays authoritative;
        // the persisted action file is never rewritten).
        var (bridgedAction, bodyResolutions) = await ApplyBodyFallbackAsync(record, action, skill, ct);
        var proposal = BuildProposal(record, bridgedAction, skill);
        var retryDetails = new List<string>();
        for (var attempt = 1; attempt <= MaxActionAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var outcome = await _registry.ExecuteAsync(proposal, ct);

            if (outcome.Success)
                return new ExecutionLegResult(RequestActionStatus.Executed,
                    outcome.ResultText ?? "executed", retryDetails, bodyResolutions);

            var error = outcome.Error ?? "handler reported failure without an error message";
            if (attempt < MaxActionAttempts)
            {
                retryDetails.Add(error);
                _logger.LogWarning(
                    "request {Id}/{Action}: attempt {Attempt}/{Max} failed — {Error} (backoff)",
                    record.Id, action.Id, attempt, MaxActionAttempts, error);
                await _delay(BackoffDelay(attempt), ct);
            }
            else
            {
                _logger.LogError(
                    "request {Id}/{Action}: {Max} attempts exhausted — {Error}",
                    record.Id, action.Id, MaxActionAttempts, error);
                return new ExecutionLegResult(RequestActionStatus.Failed, error, retryDetails,
                    bodyResolutions);
            }
        }

        // Unreachable — the loop always returns on the last attempt.
        throw new InvalidOperationException("executor leg loop exited without an outcome");
    }

    // -- execution-time body fallback (§6.8/§6.10) --------------------------------------------------------

    /// <summary>
    /// Minimum gap between two "body source missing" warnings of the SAME action (the
    /// log-throttle discipline — the <c>RequestCollectorService.UnavailableLogInterval</c>
    /// precedent): a failed action whose request.md carries no body must not warn at
    /// the scan-tick cadence. A successful injection REMOVES the entry.
    /// </summary>
    public static readonly TimeSpan BodySourceWarningInterval = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _bodyFallbackWarnings =
        new(StringComparer.Ordinal);

    /// <summary>
    /// The execution-time body fallback (§6.8/§6.10): when the approved action's payload
    /// leaves a BODY-LIKE skill field (schema type <c>textarea</c>/<c>markdown</c> —
    /// <see cref="RequestActionBodyFallback.IsBodyLike"/>) empty, the sibling
    /// <c>request.md</c> of the action's OWN data folder resolves the field's value.
    /// Returns the bridged action (the ORIGINAL when the fallback does not fire — a
    /// filled value rides the byte-identical payload path) plus one audit detail per
    /// injected field (<c>field=&lt;key&gt; bytes=&lt;n&gt;[ truncated]</c> — the leg
    /// result carries them into the <c>action.body_resolved</c> log events).
    ///
    /// <para><b>Honesty rules:</b> missing/unreadable/body-less request.md → the fields
    /// stay EMPTY and the handler's existing behavior applies (throttled warning, never
    /// a crash); the injected value is capped so it can NEVER cause a validation
    /// failure the action would not have had (per-handler body cap + schema
    /// <c>maxLength</c> + exact fit for whole-body handlers).</para>
    /// </summary>
    private async Task<(RequestActionRecord Action, IReadOnlyList<string> Resolutions)> ApplyBodyFallbackAsync(
        RequestRecord record, RequestActionRecord action, SkillRecord skill, CancellationToken ct)
    {
        var schema = SkillSchemaResolver.Resolve(skill);
        if (schema is null)
            return (action, []); // no field schema — no marker to trust (free-form payload)

        var targets = schema.Where(RequestActionBodyFallback.IsBodyLike).ToList();
        if (targets.Count == 0)
            return (action, []); // no body-like field — nothing to resolve

        // The current payload values — the SAME tolerant parse the bridge uses.
        var (fields, _) = Frontmatter.Parse("---\n" + (action.Payload ?? string.Empty) + "\n---");
        targets = targets
            .Where(field => !fields.TryGetValue(field.Key, out var value) ||
                            string.IsNullOrWhiteSpace(value))
            .ToList();
        if (targets.Count == 0)
            return (action, []); // every body-like field is FILLED — payload rides untouched

        // Resolve the sibling request.md of the action's OWN data folder (the folder
        // action-NN.md lives in — the request the action belongs to).
        string? body;
        try
        {
            var markdown = await _store.ReadDataFileAsync(record.DataPath, "request.md", ct);
            body = markdown is null ? null : RequestDescriptionFile.TryParseBody(markdown);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or Services.Storage.Vault.VaultException)
        {
            // Unreadable — degrade honestly: the field stays empty, the handler's
            // existing behavior applies (never a crash).
            WarnBodySourceMissingThrottled(record, action, targets, ex);
            return (action, []);
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            WarnBodySourceMissingThrottled(record, action, targets, exception: null);
            return (action, []);
        }

        var handlerCap = RequestActionBodyFallback.HandlerBodyCap(skill.ImplementedBy);
        var totalCap = RequestActionBodyFallback.TotalPayloadCap(skill.ImplementedBy);
        var resolutions = new List<string>();
        var injections = new List<(string Key, string Value)>();

        foreach (var field in targets)
        {
            if (RequestActionBodyFallback.CountKeyLines(action.Payload, field.Key) > 1)
                continue; // duplicate key lines — the bridge's parse reads the LAST match;
                          // injecting the first would be ineffective + a false audit event
                          // (malformed payload → honest empty, review m1)

            var cap = field.MaxLength is { } maxLength && maxLength < handlerCap
                ? maxLength
                : handlerCap;
            if (cap <= RequestLimits.BodyTruncationMarker.Length)
                continue; // a cap too small to carry the truncation marker — leave empty

            var value = RequestActionBodyFallback.CapWithMarker(body, cap, out var truncated);
            if (totalCap is { } total)
            {
                if (!RequestActionBodyFallback.TryFitTotalPayload(
                        action.Payload, field.Key, value, total, out var fitted, out truncated))
                    continue; // does not fit the whole-body cap — leave the field empty
                value = fitted;
            }

            injections.Add((field.Key, value));
            resolutions.Add($"field={field.Key} bytes={Encoding.UTF8.GetByteCount(value)}" +
                            (truncated ? " truncated" : string.Empty));
        }

        if (resolutions.Count == 0)
            return (action, []);

        _bodyFallbackWarnings.TryRemove(BodyFallbackWarningKey(record, action), out _);
        return (action with { Payload = RequestActionBodyFallback.Inject(action.Payload, injections) },
            resolutions);
    }

    private void WarnBodySourceMissingThrottled(
        RequestRecord record, RequestActionRecord action,
        List<SkillFieldDefinition> targets, Exception? exception)
    {
        var key = BodyFallbackWarningKey(record, action);
        var now = _clock();
        if (_bodyFallbackWarnings.TryGetValue(key, out var last) &&
            now - last < BodySourceWarningInterval)
            return;
        _bodyFallbackWarnings[key] = now;

        _logger.LogWarning(exception,
            "request {TaskType}/{RequestId}/{ActionId}: body-like field(s) [{Fields}] are empty and " +
            "request.md carries no body — executing with the fields empty (the handler's own " +
            "validation applies)",
            record.TaskType, record.Id, action.Id,
            string.Join(", ", targets.Select(f => f.Key)));
    }

    private static string BodyFallbackWarningKey(RequestRecord record, RequestActionRecord action) =>
        $"{record.TaskType}/{record.Id}/{action.Id}";

    /// <summary>
    /// The THIN bridge into the §6.8 handler form (handler validation stays
    /// authoritative): Summary → Title, the raw payload → Body, and the payload's flat
    /// YAML key/value lines → Context (tolerant parse — junk degrades to "no keys" and
    /// the handler reports the missing key as a failed outcome). No synthesis, no
    /// validation, no defaults beyond what the handlers themselves define.
    /// </summary>
    private static ActionProposal BuildProposal(
        RequestRecord record, RequestActionRecord action, SkillRecord skill) =>
        new(
            Id: $"{record.Id}/{action.Id}",
            HandlerId: skill.ImplementedBy,
            Title: action.Summary ?? string.Empty,
            Body: action.Payload,
            Context: ParsePayloadContext(action.Payload));

    private static readonly IReadOnlyDictionary<string, string> EmptyContext =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private static IReadOnlyDictionary<string, string> ParsePayloadContext(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return EmptyContext;

        // Frontmatter.Parse is the vault's tolerant key: value reader — feed it the
        // payload as a fenced block (nested/unknown shapes degrade to empty fields).
        var (fields, _) = Frontmatter.Parse("---\n" + payload + "\n---");
        if (fields.Count == 0)
            return EmptyContext;
        return new Dictionary<string, string>(fields, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Exponential backoff: 1 s → 2 s → 4 s → 8 s between the five attempts.</summary>
    private static TimeSpan BackoffDelay(int failedAttempt) =>
        BackoffBase * Math.Pow(2, failedAttempt - 1);

    // -- processing failures (dead-letter budget) ------------------------------------------------------------

    /// <summary>
    /// Books a PROCESSING failure (corrupt/unreadable action file, contradicting state —
    /// NOT an action failure) through the pipeline's gated dead-letter bookkeeping.
    /// </summary>
    private async Task<ExecuteOutcome> ProcessingFailureAsync(
        string taskType, string requestId, string pointerName, string? dataPath,
        string actionId, string detail, CancellationToken ct)
    {
        bool deadLettered;
        try
        {
            deadLettered = await _pipeline.RecordProcessingFailureAsync(
                taskType, requestId, pointerName, dataPath, actionId, detail, ct);
        }
        catch (RequestConflictException ex)
        {
            // The dead-letter target is occupied / the pointer moved — LOUD, not silent
            // (10C-NIT-3 discipline): the pointer stays in 03, the count keeps growing,
            // every subsequent pass retries the quarantine and logs again until a human
            // intervenes.
            _logger.LogError(
                "pointer '{Pointer}': dead-letter CONFLICT — {Detail} " +
                "(manual intervention required: move/rename the occupying quarantine file)",
                pointerName, ex.Message);
            deadLettered = false;
        }

        return deadLettered
            ? new ExecuteOutcome(requestId, taskType, actionId, ExecuteOutcomeStatus.DeadLettered,
                0, detail, null)
            : new ExecuteOutcome(requestId, taskType, actionId, ExecuteOutcomeStatus.ProcessingFailed,
                0, detail, null);
    }

    private static ExecuteOutcome Skipped(
        string requestId, string taskType, string actionId, string detail) =>
        new(requestId, taskType, actionId, ExecuteOutcomeStatus.Skipped, 0, detail, null);

    // -- helpers ------------------------------------------------------------------------------------------------

    /// <summary>
    /// Splits an action pointer stem (<c>&lt;requestId&gt;-action-NN</c>) — the request id
    /// AND the action suffix must both be canonical (§6.10 id format).
    /// </summary>
    private static bool TrySplitPointerStem(string stem, out string requestId, out string actionId)
    {
        requestId = string.Empty;
        actionId = string.Empty;
        var marker = "-action-";
        var index = stem.LastIndexOf(marker, StringComparison.Ordinal);
        if (index <= 0)
            return false;

        requestId = stem[..index];
        actionId = "action-" + stem[(index + marker.Length)..];
        return RequestIds.IsValid(requestId) && RequestActionFile.IsCanonicalActionId(actionId);
    }

    private async Task<IReadOnlyList<string>> ListActionPointerStemsAsync(string taskType, string requestId)
    {
        var stems = new List<string>();
        var pointerDir = Path.Combine(
            _store.RootPath, RequestVaultStore.RootDirectory, taskType, "Workflow",
            RequestVaultStore.ApprovedFolder);
        if (!Directory.Exists(pointerDir))
            return stems;

        foreach (var file in Directory.EnumerateFiles(pointerDir, requestId + "-action-*" + RequestVaultStore.PointerExtension)
                     .OrderBy(f => f, StringComparer.Ordinal))
        {
            var stem = Path.GetFileNameWithoutExtension(file);
            if (TrySplitPointerStem(stem, out var foundRequest, out _) &&
                string.Equals(foundRequest, requestId, StringComparison.Ordinal))
                stems.Add(stem);
        }

        return stems;
    }

    /// <summary>Reads the durable metadata record (null when missing/unparseable).</summary>
    private async Task<RequestRecord?> LoadRecordAsync(
        string taskType, string dataPath, CancellationToken ct)
    {
        var metadata = await _store.ReadDataFileAsync(dataPath, "metadata.json", ct);
        return metadata is null
            ? null
            : RequestMetadataFile.Parse(metadata, taskType, dataPath);
    }

    /// <summary>True for vault-path-safe folder names (defensive — the scan builds paths).</summary>
    private static bool IsPathSafeSegment(string name) =>
        name.Length > 0 &&
        !name.Contains('/') && !name.Contains('\\') && !name.Contains(':') &&
        name is not "." and not "..";
}
