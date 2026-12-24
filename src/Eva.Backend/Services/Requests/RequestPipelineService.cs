using System.Text;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Requests;

/// <summary>Manual-intake input (POST /api/requests — the manual adapter path, §6.10).</summary>
public sealed record CreateRequestInput(
    string TaskType,
    string Subject,
    string? Body,
    string? Priority,
    string? ExternalId,
    IReadOnlyList<string>? Participants);

/// <summary>One proposed action (the deterministic proposal core — the LLM proposer of
/// Phase 10C fills this from the model; 10B ships the transition itself).</summary>
public sealed record ProposeActionInput(string Skill, string? Summary, string? Payload = null);

/// <summary>Full request view (GET /api/requests/{id}): state + actions + the durable
/// event trail + the human-readable description.</summary>
public sealed record RequestDetailView(
    RequestRecord Request,
    IReadOnlyList<RequestActionRecord> Actions,
    IReadOnlyList<RequestLogEvent> Log,
    string? RequestMarkdown);

/// <summary>
/// Request pipeline state machine (§6.10/SPECS2 §4) — the in-process heart of the
/// pipeline (the four-process split of SPECS2 is NOT adopted, §16: Collector/Proposer/
/// ReviewApp/Executor run here, API/scheduler-driven, vault-first writes).
///
/// Transitions (validated — illegal steps are rejected with
/// <see cref="RequestConflictException"/>, never half-applied):
/// <code>
///   requested → proposed   (ProposeAsync — proposer; LLM leg arrives in 10C)
///   proposed  → approved   (ApproveAsync — ReviewApp, action subset)
///   proposed  → rejected   (RejectAsync — ReviewApp, whole request, data kept)
///   approved  → completed  (ExecuteApprovedAsync — executor; real skill execution in 10C)
///   approved  → failed     (executor permanent failure — 10C)
///   failed    → approved   (manual retry via ReviewApp, §6.10 — 10C+)
/// </code>
/// 10B discipline: <see cref="ExecuteApprovedAsync"/> accepts ONLY <c>approved</c> —
/// the <c>failed</c> retry flow (failed → approved → execute) arrives with the 10C
/// executor; see the method doc for the SPECS2 §7.3 rationale.
///
/// Discipline (binding, mirrors the todo/wiki services):
/// <list type="bullet">
///   <item>Vault first, cache after — a cache failure never invalidates the vault
///     (§6.7); logged, the cache rebuilds on the next reconciliation.</item>
///   <item>One Git commit per transition (user-paced, never tick-paced).</item>
///   <item>Every mutation emits a <c>request-updated</c> SSE event (kind ∈ created |
///     proposed | approved | rejected | completed | action_refined).</item>
///   <item>One gate serializes mutations — single-writer per workflow folder (§6.10).</item>
/// </list>
/// </summary>
public sealed class RequestPipelineService
{
    /// <summary>Upper bound of data folders the cache-miss vault fallback scans.</summary>
    public const int MaxVaultScanFolders = 500;

    private readonly RequestVaultStore _store;
    private readonly RequestRepository _repository;
    private readonly EvaEventHub _events;
    private readonly RequestOptions _options;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ILogger<RequestPipelineService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public RequestPipelineService(
        RequestVaultStore store,
        RequestRepository repository,
        EvaEventHub events,
        RequestOptions? options = null,
        Func<DateTimeOffset>? clock = null,
        ILogger<RequestPipelineService>? logger = null)
    {
        _store = store;
        _repository = repository;
        _events = events;
        _options = options ?? new RequestOptions();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _logger = logger ?? NullLogger<RequestPipelineService>.Instance;
    }

    /// <summary>Payload of the <c>request-updated</c> SSE event.</summary>
    public sealed record RequestUpdatedPayload(string Kind, string Id, string TaskType);

    /// <summary>True when the E2E seam is enabled (§13, config-gated, default off).</summary>
    public bool E2eEnabled => _options.E2eEnabled;

    /// <summary>
    /// The binding transition table (§6.10/SPECS2 §4). Exposed for tests and for the
    /// executor's idempotence checks — every service transition validates through it.
    /// </summary>
    public static bool CanTransition(RequestStatus from, RequestStatus to) => (from, to) switch
    {
        (RequestStatus.Requested, RequestStatus.Proposed) => true,
        (RequestStatus.Proposed, RequestStatus.Approved) => true,
        (RequestStatus.Proposed, RequestStatus.Rejected) => true,
        (RequestStatus.Approved, RequestStatus.Completed) => true,
        (RequestStatus.Approved, RequestStatus.Failed) => true,
        (RequestStatus.Failed, RequestStatus.Approved) => true, // manual retry (§6.10)
        _ => false,
    };

    // -- creation (manual intake) ------------------------------------------------------------------

    /// <summary>
    /// Creates a request (the manual-intake path, §6.10): validates input, writes the
    /// data folder + the <c>01-Requests</c> pointer in ONE commit, mirrors the cache and
    /// emits <c>request-updated</c>. The externalId defaults to <c>manual:&lt;uuid&gt;</c>
    /// (the §6.10 namespaced dedup key — the collector-side .seen.json dedup lands in
    /// 10E).
    /// </summary>
    public async Task<RequestRecord> CreateAsync(CreateRequestInput input, CancellationToken ct = default)
    {
        var taskType = TaskTypeNames.EnsureValid(input.TaskType);
        if (string.IsNullOrWhiteSpace(input.Subject))
            throw new ArgumentException("subject is required");
        if (input.Subject.Length > RequestLimits.MaxSubjectLength)
            throw new ArgumentException($"subject exceeds {RequestLimits.MaxSubjectLength} characters");
        if (input.Body is { Length: > RequestLimits.MaxBodyLength })
            throw new ArgumentException($"body exceeds {RequestLimits.MaxBodyLength} characters");
        var priority = RequestVocabulary.NormalizePriority(input.Priority);

        var participants = NormalizeParticipants(input.Participants);
        var externalId = string.IsNullOrWhiteSpace(input.ExternalId)
            ? "manual:" + Guid.NewGuid().ToString("N")
            : input.ExternalId.Trim();
        if (externalId.Length > RequestLimits.MaxExternalIdLength)
            throw new ArgumentException($"externalId exceeds {RequestLimits.MaxExternalIdLength} characters");

        await _gate.WaitAsync(ct);
        try
        {
            var now = _clock();
            var record = new RequestRecord(
                Id: string.Empty, // the store allocates yyyy-MM-dd-#####
                TaskType: taskType,
                ExternalId: externalId,
                Source: new RequestSource("manual", externalId, null),
                CreatedAt: now,
                Status: RequestStatus.Requested,
                Priority: priority,
                // One-line from birth (review 10C-MINOR-2): the Subject rides a header
                // line in request.md and the proposal prompt — newlines would inject lines.
                Subject: RequestText.OneLine(input.Subject),
                Participants: participants,
                DataPath: string.Empty);

            var (created, dataPath, _) = await _store.CreateRequestAsync(record, input.Body, ct);
            _logger.LogInformation(
                "request {Id} created ({TaskType}, priority {Priority})", created.Id, taskType, priority);

            await MirrorRequestAsync(created, ct);
            Publish("created", created);
            return created;
        }
        catch
        {
            await AbortTransitionAsync("create", "<new>");
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    // -- reads -----------------------------------------------------------------------------------------

    /// <summary>
    /// Filtered, paginated list (newest-first). Null/whitespace filters are absent
    /// (Phase-4 rule); invalid status values throw <see cref="ArgumentException"/> (400).
    /// </summary>
    public async Task<IReadOnlyList<RequestRow>> ListAsync(
        string? taskType,
        string? status,
        int offset,
        int limit,
        CancellationToken ct = default)
    {
        var normalizedTaskType = string.IsNullOrWhiteSpace(taskType) ? null : taskType.Trim();
        if (normalizedTaskType is not null)
            normalizedTaskType = TaskTypeNames.EnsureValid(normalizedTaskType);

        string? normalizedStatus = null;
        if (!string.IsNullOrWhiteSpace(status))
            normalizedStatus = RequestVocabulary.ToWire(RequestVocabulary.ParseStatus(status));

        return await _repository.QueryAsync(normalizedTaskType, normalizedStatus,
            Math.Max(0, offset), Math.Clamp(limit, 1, 200), ct);
    }

    /// <summary>
    /// One request with its actions, the durable event trail and the description.
    /// Cache first; a cache miss falls back to a bounded vault scan (self-healing the
    /// mirror row). Null when the request exists nowhere.
    /// </summary>
    public async Task<RequestDetailView?> GetAsync(
        string taskType, string id, CancellationToken ct = default)
    {
        taskType = TaskTypeNames.EnsureValid(taskType);
        if (!RequestIds.IsValid(id))
            return null;

        var row = await _repository.GetAsync(taskType, id, ct);
        if (row is null)
        {
            var found = await FindInVaultAsync(taskType, id, ct);
            if (found is null)
                return null;
            await MirrorRequestAsync(found, ct);
            row = new RequestRow(
                found.Id, found.TaskType, found.DataPath, found.ExternalId,
                RequestVocabulary.ToWire(found.Status), found.Priority, found.Subject,
                found.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                found.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        }

        var actions = await LoadActionsAsync(row.Path, ct);
        var log = await _store.ReadLogAsync(row.Path, ct);
        var markdown = await _store.ReadDataFileAsync(row.Path, "request.md", ct);

        var record = await LoadRecordAsync(row, ct);
        return record is null ? null : new RequestDetailView(record, actions, log, markdown);
    }

    // -- transitions: requested → proposed -------------------------------------------------------------

    /// <summary>
    /// Proposer transition (requested → proposed): writes <c>proposal.md</c> + one
    /// <c>action-NN.md</c> per proposed action (status <c>proposed</c>), appends
    /// <c>proposal.created</c> to the log, flips the metadata status and MOVES the
    /// pointer 01 → 02 — all in ONE commit. The LLM proposer (<see cref="RequestProposerService"/>)
    /// calls this with model-generated actions (naming the model in <paramref name="model"/>);
    /// the E2E seam calls it with a deterministic single-action default (§13).
    /// </summary>
    public async Task<RequestRecord> ProposeAsync(
        string taskType,
        string requestId,
        IReadOnlyList<ProposeActionInput> actions,
        string? model = null,
        CancellationToken ct = default)
    {
        if (actions is null || actions.Count == 0)
            throw new ArgumentException("at least one action is required");
        if (actions.Count > RequestLimits.MaxActions)
            throw new ArgumentException($"too many actions (max {RequestLimits.MaxActions})");
        foreach (var action in actions)
        {
            if (string.IsNullOrWhiteSpace(action.Skill))
                throw new ArgumentException("every action needs a skill");
            if (action.Summary is { Length: > RequestLimits.MaxSummaryLength })
                throw new ArgumentException($"action summary exceeds {RequestLimits.MaxSummaryLength} characters");
            if (action.Payload is { Length: > RequestLimits.MaxPayloadLength })
                throw new ArgumentException($"action payload exceeds {RequestLimits.MaxPayloadLength} characters");
        }

        await _gate.WaitAsync(ct);
        try
        {
            var (record, dataPath) = await LoadTransitionContextAsync(taskType, requestId, ct);
            EnsureStatus(record, RequestStatus.Requested, "propose");

            var now = _clock();
            var written = new List<RequestActionRecord>(actions.Count);
            for (var i = 0; i < actions.Count; i++)
            {
                var action = actions[i];
                var actionId = RequestActionFile.BuildId(i + 1);
                var actionRecord = new RequestActionRecord(
                    actionId, action.Skill.Trim(), RequestActionStatus.Proposed,
                    action.Summary?.Trim(), action.Payload,
                    null, null, null);
                await _store.WriteActionAsync(dataPath, actionRecord,
                    commitMessage: string.Empty, commit: false, ct: ct);
                written.Add(actionRecord);
            }

            await _store.WriteDataFileAsync(dataPath, "proposal.md",
                SerializeProposal(now, written, model), ct);
            await _store.AppendLogEventAsync(dataPath,
                RequestLogEvent.Proposed(now, written.Select(a => a.Id).ToList()),
                commitMessage: string.Empty, commit: false, ct: ct);
            await UpdateStatusAsync(record, dataPath, RequestStatus.Proposed,
                commit: false, ct: ct);

            // The pointer move is the transition boundary — its commit carries every
            // uncommitted write above (§6.7: one commit per transition).
            await _store.MovePointerAsync(record.TaskType, record.Id,
                RequestStage.Requested, RequestStage.Proposed,
                $"requests: propose {record.Id}", ct: ct);

            var updated = record with { Status = RequestStatus.Proposed };
            _logger.LogInformation("request {Id} proposed ({Actions} actions)",
                record.Id, written.Count);
            await MirrorRequestAsync(updated, ct);
            await MirrorActionsAsync(updated, written, ct);
            Publish("proposed", updated);
            return updated;
        }
        catch
        {
            // Compensating boundary (10B backlog): a transition that throws AFTER
            // uncommitted writes must not leave the vault working tree dirty —
            // dangling writes would ride an unrelated future commit and break
            // "one commit per transition". See AbortTransitionAsync.
            await AbortTransitionAsync("propose", requestId);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    // -- transitions: proposed → approved / rejected ------------------------------------------------------

    /// <summary>
    /// ReviewApp transition (proposed → approved): approves a SUBSET of the proposed
    /// actions (or all when <paramref name="actionIds"/> is null/empty), sets
    /// <c>status: approved</c> + <c>approvedAt</c> on each, appends
    /// <c>request.approved</c>, flips the metadata status, replaces the 02 pointer with
    /// one <c>&lt;id&gt;-action-NN.ptr</c> per approved action in 03 — one commit
    /// boundary. Rejected action files stay in the data folder with their status.
    /// </summary>
    public async Task<RequestRecord> ApproveAsync(
        string taskType,
        string requestId,
        IReadOnlyList<string>? actionIds,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var (record, dataPath) = await LoadTransitionContextAsync(taskType, requestId, ct);
            EnsureStatus(record, RequestStatus.Proposed, "approve");

            var existing = await LoadActionsAsync(dataPath, ct);
            var proposed = existing.Where(a => a.Status == RequestActionStatus.Proposed).ToList();
            if (proposed.Count == 0)
                throw new RequestConflictException(
                    $"request '{requestId}' has no proposed actions to approve");

            var selected = actionIds is { Count: > 0 }
                ? proposed.Where(a => actionIds.Contains(a.Id, StringComparer.Ordinal)).ToList()
                : proposed;
            if (selected.Count == 0)
                throw new RequestConflictException(
                    $"none of the requested action ids ({string.Join(", ", actionIds!)}) " +
                    "is a proposed action of this request");
            var unknown = actionIds?.Where(id => !proposed.Any(p =>
                    string.Equals(p.Id, id, StringComparison.Ordinal))).ToList();
            if (unknown is { Count: > 0 })
                throw new ArgumentException(
                    $"unknown action ids: {string.Join(", ", unknown)} (expected proposed actions of this request)");

            var now = _clock();
            var approved = new List<RequestActionRecord>(selected.Count);
            foreach (var action in selected)
            {
                var updatedAction = action with
                {
                    Status = RequestActionStatus.Approved,
                    ApprovedAt = now,
                };
                await _store.WriteActionAsync(dataPath, updatedAction,
                    commitMessage: string.Empty, commit: false, ct: ct);
                approved.Add(updatedAction);
            }

            await _store.AppendLogEventAsync(dataPath,
                RequestLogEvent.Approved(now, approved.Select(a => a.Id).ToList()),
                commitMessage: string.Empty, commit: false, ct: ct);
            await UpdateStatusAsync(record, dataPath, RequestStatus.Approved,
                commit: false, ct: ct);

            // New action pointers first (uncommitted), then the 02 pointer deletion —
            // its commit is the transition boundary carrying everything above.
            foreach (var action in approved)
            {
                await _store.WritePointerAsync(record.TaskType, RequestStage.Approved,
                    ActionPointerName(record, action), dataPath, ct);
            }
            await _store.DeletePointerAsync(record.TaskType, RequestStage.Proposed,
                record.Id + RequestVaultStore.PointerExtension,
                $"requests: approve {record.Id}", ct: ct);

            var updated = record with { Status = RequestStatus.Approved };
            _logger.LogInformation("request {Id} approved ({Actions} actions)",
                record.Id, approved.Count);
            await MirrorRequestAsync(updated, ct);
            // Re-read AFTER the flips — the pre-transition list carries stale statuses.
            await MirrorActionsAsync(updated, await LoadActionsAsync(dataPath, ct), ct);
            Publish("approved", updated);
            return updated;
        }
        catch
        {
            await AbortTransitionAsync("approve", requestId);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// ReviewApp transition (proposed → rejected): every still-proposed action flips to
    /// <c>rejected</c>, the 02 pointer is DELETED (data folder kept — the permanent
    /// audit record), <c>request.rejected</c> is logged, the metadata status flips —
    /// one commit boundary.
    /// </summary>
    public async Task<RequestRecord> RejectAsync(
        string taskType, string requestId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var (record, dataPath) = await LoadTransitionContextAsync(taskType, requestId, ct);
            EnsureStatus(record, RequestStatus.Proposed, "reject");

            var existing = await LoadActionsAsync(dataPath, ct);
            var now = _clock();
            var rejectedIds = new List<string>();
            foreach (var action in existing)
            {
                if (action.Status != RequestActionStatus.Proposed)
                    continue;
                await _store.WriteActionAsync(dataPath,
                    action with { Status = RequestActionStatus.Rejected },
                    commitMessage: string.Empty, commit: false, ct: ct);
                rejectedIds.Add(action.Id);
            }

            await _store.AppendLogEventAsync(dataPath,
                RequestLogEvent.Rejected(now, rejectedIds),
                commitMessage: string.Empty, commit: false, ct: ct);
            await UpdateStatusAsync(record, dataPath, RequestStatus.Rejected,
                commit: false, ct: ct);

            // Pointer deletion (data kept) is the transition boundary.
            await _store.DeletePointerAsync(record.TaskType, RequestStage.Proposed,
                record.Id + RequestVaultStore.PointerExtension,
                $"requests: reject {record.Id}", ct: ct);

            var updated = record with { Status = RequestStatus.Rejected };
            _logger.LogInformation("request {Id} rejected", record.Id);
            await MirrorRequestAsync(updated, ct);
            // Re-read AFTER the flips — the pre-transition list carries stale statuses.
            await MirrorActionsAsync(updated, await LoadActionsAsync(dataPath, ct), ct);
            Publish("rejected", updated);
            return updated;
        }
        catch
        {
            await AbortTransitionAsync("reject", requestId);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    // -- ReviewApp refine (no state transition) -----------------------------------------------------------

    /// <summary>
    /// Refine an action (edit → rewrite of <c>action-NN.md</c>): only PROPOSED actions
    /// are editable (approved/executed/rejected files are frozen). Summary/payload are
    /// rewritten conflict-checked, <c>action.refined</c> is logged — one commit.
    /// </summary>
    public async Task<RequestActionRecord> RefineActionAsync(
        string taskType,
        string requestId,
        string actionId,
        string? summary,
        string? payload,
        CancellationToken ct = default)
    {
        if (summary is null && payload is null)
            throw new ArgumentException("summary or payload is required");
        if (summary is { Length: > RequestLimits.MaxSummaryLength })
            throw new ArgumentException($"summary exceeds {RequestLimits.MaxSummaryLength} characters");
        if (payload is { Length: > RequestLimits.MaxPayloadLength })
            throw new ArgumentException($"payload exceeds {RequestLimits.MaxPayloadLength} characters");

        await _gate.WaitAsync(ct);
        try
        {
            var (record, dataPath) = await LoadTransitionContextAsync(taskType, requestId, ct);
            var action = await _store.ReadActionAsync(dataPath, actionId, ct)
                         ?? throw new RequestConflictException(
                             $"action '{actionId}' does not exist in request '{requestId}'");
            if (action.Status != RequestActionStatus.Proposed)
                throw new RequestConflictException(
                    $"action '{actionId}' is {RequestVocabulary.ToWire(action.Status)} — " +
                    "only proposed actions can be refined");

            var updated = action with
            {
                // One-line normalization (review 10C-MINOR-2, same defect class as
                // the proposal parser): a refined multi-line summary would inject
                // real sections into action-NN.md on re-parse — collapse to spaces.
                Summary = summary is null ? action.Summary : RequestText.OneLine(summary),
                Payload = payload ?? action.Payload,
            };

            var now = _clock();
            await _store.AppendLogEventAsync(dataPath,
                RequestLogEvent.ActionRefined(now, actionId),
                commitMessage: string.Empty, commit: false, ct: ct);
            // The action rewrite is the transition boundary (one commit).
            var written = await _store.WriteActionAsync(dataPath, updated,
                $"requests: refine {record.Id}/{actionId}", commit: true, ct: ct);

            _logger.LogInformation("request {Id} action {Action} refined", record.Id, actionId);
            await MirrorActionsAsync(record, [written], ct);
            Publish("action_refined", record);
            return written;
        }
        catch
        {
            await AbortTransitionAsync("refine", $"{requestId}/{actionId}");
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    // -- executor seam: approved → completed / failed ------------------------------------------------------

    /// <summary>
    /// Executor transition (approved → completed): runs every still-approved action and
    /// flips it to <c>executed</c> (executedAt + Result), logs <c>action.executed</c>
    /// per action plus <c>request.completed</c>, deletes the 03 action pointers (no
    /// 04-Completed folder — §6.10) and flips the metadata status.
    ///
    /// 10B discipline (review MINOR-4): the entry state is ONLY <c>approved</c>. The
    /// transition table keeps <c>failed → approved</c> (manual retry), but SPECS2 §7.3
    /// puts the retry on the ReviewApp side: a permanently failed request keeps its
    /// pointer in 03 until a human re-approves — nothing sets <c>failed</c> in 10B yet,
    /// and accepting <c>failed</c> here would execute the actions and then die at the
    /// completion step (<c>CanTransition(Failed, Completed)</c> is false by design →
    /// 409 AFTER the side effects). The failed → approved retry step arrives with the
    /// 10C executor; until then a <c>failed</c> request is refused with 409.
    ///
    /// 10B ships the DETERMINISTIC seam only: no skill resolution, no handler
    /// invocation, no external side effects — the real executor (Skill.md Validation
    /// rules + Safety, implementedBy → handler registry, retry/backoff, dead letter)
    /// arrives in Phase 10C and rides this same transition. The E2E gate
    /// (<c>requests:e2e:enabled</c>, default off) exposes it so the QA harness can run
    /// the whole pipeline (§13, voicetodo:e2e precedent).
    /// </summary>
    public async Task<RequestRecord> ExecuteApprovedAsync(
        string taskType, string requestId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var (record, dataPath) = await LoadTransitionContextAsync(taskType, requestId, ct);
            // ONLY approved (review MINOR-4 — see the method doc): never execute from
            // failed; the completion step could not commit that state (409 after the
            // actions already ran).
            if (record.Status != RequestStatus.Approved)
                throw RequestConflict(record, "execute");

            var existing = await LoadActionsAsync(dataPath, ct);
            var approvedActions = existing.Where(a => a.Status == RequestActionStatus.Approved).ToList();
            if (approvedActions.Count == 0)
                throw new RequestConflictException(
                    $"request '{requestId}' has no approved actions to execute");

            var now = _clock();
            foreach (var action in approvedActions)
            {
                var executed = action with
                {
                    Status = RequestActionStatus.Executed,
                    ExecutedAt = now,
                    Result = "Executed via the deterministic pipeline path — no external " +
                             "side effects (real skill execution arrives in Phase 10C).",
                };
                await _store.WriteActionAsync(dataPath, executed,
                    commitMessage: string.Empty, commit: false, ct: ct);
                await _store.AppendLogEventAsync(dataPath,
                    RequestLogEvent.ActionExecuted(now, action.Id, "success",
                        "deterministic executor seam (10B) — skill execution lands in 10C"),
                    commitMessage: string.Empty, commit: false, ct: ct);

                // Pointer deletion per action — each deletion commits (execution-paced,
                // bounded by the action count; the single-action case is exactly one
                // commit, §6.10 "the executor deletes the pointer once all actions are
                // terminal").
                await _store.DeletePointerAsync(record.TaskType, RequestStage.Approved,
                    ActionPointerName(record, action),
                    $"requests: execute {record.Id}/{action.Id}", ct: ct);
            }

            await UpdateStatusAsync(record, dataPath, RequestStatus.Completed,
                commit: false, ct: ct);
            await _store.AppendLogEventAsync(dataPath, RequestLogEvent.Completed(_clock()),
                commitMessage: string.Empty, commit: false, ct: ct);
            // Final commit boundary (carries the completion log + metadata).
            await _store.CommitAsync($"requests: complete {record.Id}", ct);

            var updated = record with { Status = RequestStatus.Completed };
            _logger.LogInformation("request {Id} completed ({Actions} actions executed)",
                record.Id, approvedActions.Count);
            await MirrorRequestAsync(updated, ct);
            // Re-read AFTER the flips — the pre-transition list carries stale statuses.
            await MirrorActionsAsync(updated, await LoadActionsAsync(dataPath, ct), ct);
            Publish("completed", updated);
            return updated;
        }
        catch
        {
            await AbortTransitionAsync("execute", requestId);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    // -- helpers ------------------------------------------------------------------------------------------------

    /// <summary>
    /// Compensating boundary for a FAILED transition (10B backlog — "uncommitted writes
    /// after a throw"). A transition writes its artifacts uncommitted and commits at the
    /// pointer-move/delete boundary; if anything throws in between, those writes would
    /// dangle in the working tree and ride an unrelated future commit — breaking the
    /// "one commit per transition" invariant and leaving the vault inspectable as a
    /// half-transition. The compensation COMMITS the pending writes under an abort
    /// message instead of rolling them back (delete/revert): the pointer never moved
    /// (the boundary did not fire) and the pointer location is the status authority
    /// (§6.10), so the committed partial artifacts (proposal.md, action stubs, log
    /// lines, status flips) are inert data the next successful pass overwrites — and
    /// the audit trail keeps the attempt. Best-effort by design: a failing abort flush
    /// is logged (the startup reconcile still commits anything left) and NEVER masks
    /// the original exception. No-op on a clean tree.
    /// </summary>
    private async Task AbortTransitionAsync(string operation, string requestId)
    {
        try
        {
            // CancellationToken.None — the flush is best-effort and must not be skipped
            // by the very cancellation that interrupted the transition.
            await _store.CommitAsync(
                $"requests: abort {operation} {requestId} — transition failed, pending writes committed");
            _logger.LogWarning(
                "transition '{Operation}' {RequestId} failed after durable writes — " +
                "committed them as an abort so the working tree stays clean",
                operation, requestId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "abort flush failed for '{Operation}' {RequestId} — the working tree may hold " +
                "uncommitted writes (the startup reconcile commits them)", operation, requestId);
        }
    }

    /// <summary>Loads the record + its data-folder path, validating the id format.</summary>
    private async Task<(RequestRecord Record, string DataPath)> LoadTransitionContextAsync(
        string taskType, string requestId, CancellationToken ct)
    {
        taskType = TaskTypeNames.EnsureValid(taskType);
        if (!RequestIds.IsValid(requestId))
            throw new RequestConflictException($"'{requestId}' is not a valid request id");

        var row = await _repository.GetAsync(taskType, requestId, ct);
        if (row is null)
        {
            var found = await FindInVaultAsync(taskType, requestId, ct);
            if (found is null)
                throw new RequestConflictException($"request '{requestId}' not found");
            row = ToRow(found);
        }

        // The pointer location is authoritative (§6.10): a stale cache row must never
        // drive a transition the pointers contradict.
        var pointer = await _store.FindPointerAsync(row.TaskType, row.Id, ct);
        var record = await LoadRecordAsync(row, ct)
                     ?? throw new RequestConflictException(
                         $"request '{requestId}' data folder is missing or unreadable");
        if (pointer is not null)
            record = record with { Status = StatusOfStage(pointer.Value.Stage) };
        return (record, row.Path);
    }

    /// <summary>
    /// Verifies the record is in the state this operation requires (409 otherwise).
    /// <paramref name="expected"/> is the required FROM state — the TO transition is
    /// validated through <see cref="CanTransition"/> in <see cref="UpdateStatusAsync"/>
    /// (checking CanTransition here would test the pair against itself and always fail).
    /// </summary>
    private static void EnsureStatus(RequestRecord record, RequestStatus expected, string operation)
    {
        if (record.Status != expected)
            throw new RequestConflictException(
                $"request '{record.Id}' cannot be {operation}ed from status " +
                $"'{RequestVocabulary.ToWire(record.Status)}' (expected '{RequestVocabulary.ToWire(expected)}')");
    }

    private static RequestConflictException RequestConflict(RequestRecord record, string operation) =>
        new($"request '{record.Id}' cannot be {operation}d from status " +
            $"'{RequestVocabulary.ToWire(record.Status)}'");

    /// <summary>
    /// The action pointer file name in 03-ApprovedActions: <c>&lt;id&gt;-action-NN.ptr</c>
    /// (the .ptr extension is load-bearing — FindPointerAsync, the id-allocation scan and
    /// the cache rebuild only see *.ptr files).
    ///
    /// The action id may come from a frontmatter-EDITED action-NN.md (the vault is
    /// user-accessible) — never <c>int.Parse</c> an unvalidated id (review 10B-MINOR-5:
    /// a FormatException/ArgumentOutOfRangeException there would surface as a 500 in
    /// approve/execute). An invalid id is a corrupt vault record → 409-shaped conflict.
    /// </summary>
    private static string ActionPointerName(RequestRecord record, RequestActionRecord action)
    {
        if (!TryActionNumber(action.Id, out var number))
            throw new RequestConflictException(
                $"action '{action.Id}' of request '{record.Id}' has no valid action-NN id — " +
                "the action file's frontmatter is corrupt or externally edited; fix it in the vault");
        return record.Id +
               RequestIds.ActionSuffix(number) +
               RequestVaultStore.PointerExtension;
    }

    /// <summary>True when <paramref name="actionId"/> is a canonical <c>action-NN</c>
    /// (NN = 01..99) — the only ids that may address a pointer file or a data-folder
    /// action slot.</summary>
    private static bool TryActionNumber(string actionId, out int number)
    {
        number = 0;
        return actionId.Length == "action-NN".Length &&
               actionId.StartsWith("action-", StringComparison.Ordinal) &&
               RequestIds.IsActionNumber(actionId[7..]) &&
               int.TryParse(actionId[7..], System.Globalization.NumberStyles.None,
                   System.Globalization.CultureInfo.InvariantCulture, out number) &&
               number is >= 1 and <= 99;
    }

    /// <summary>Flips the metadata status (conflict-checked RMW).</summary>
    private async Task UpdateStatusAsync(
        RequestRecord record, string dataPath, RequestStatus status,
        bool commit, CancellationToken ct)
    {
        if (!CanTransition(record.Status, status))
            throw new RequestConflictException(
                $"illegal transition {RequestVocabulary.ToWire(record.Status)} → " +
                $"{RequestVocabulary.ToWire(status)} for request '{record.Id}'");

        await _store.UpdateMetadataAsync(dataPath,
            r => r with { Status = status },
            commitMessage: commit ? $"requests: status {record.Id} → {RequestVocabulary.ToWire(status)}" : string.Empty,
            commit: commit, ct: ct);
    }

    /// <summary>Loads the durable record for a cache row (null when unreadable).</summary>
    private async Task<RequestRecord?> LoadRecordAsync(RequestRow row, CancellationToken ct)
    {
        var metadata = await _store.ReadDataFileAsync(row.Path, "metadata.json", ct);
        if (metadata is null)
            return null;
        var record = RequestMetadataFile.Parse(metadata, row.TaskType, row.Path);
        return record;
    }

    /// <summary>Loads every action-NN.md of a data folder (NN order).</summary>
    private async Task<IReadOnlyList<RequestActionRecord>> LoadActionsAsync(string dataPath, CancellationToken ct)
    {
        var actions = new List<RequestActionRecord>();
        for (var n = 1; n <= 99; n++)
        {
            var actionId = RequestActionFile.BuildId(n);
            if (await _store.ReadActionAsync(dataPath, actionId, ct) is { } action)
                actions.Add(action);
        }
        return actions;
    }

    private static RequestStatus StatusOfStage(RequestStage stage) => stage switch
    {
        RequestStage.Proposed => RequestStatus.Proposed,
        RequestStage.Approved => RequestStatus.Approved,
        _ => RequestStatus.Requested,
    };

    private static RequestRow ToRow(RequestRecord record) => new(
        record.Id, record.TaskType, record.DataPath, record.ExternalId,
        RequestVocabulary.ToWire(record.Status), record.Priority, record.Subject,
        record.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        record.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// Bounded vault fallback for a cache miss: scans <c>requests/*/Data/*/*/*/</c> for a
    /// folder named <paramref name="id"/> (capped at <see cref="MaxVaultScanFolders"/>)
    /// and self-heals the mirror row when found.
    /// </summary>
    private async Task<RequestRecord?> FindInVaultAsync(
        string taskType, string id, CancellationToken ct)
    {
        // Scoped to the task type — ids are unique only per type (§6.10), so scanning
        // everything would be ambiguous. taskType was validated by EnsureValid upstream.
        var dataRoot = Path.Combine(
            _store.RootPath, RequestVaultStore.RootDirectory, taskType, "Data");
        if (!Directory.Exists(dataRoot))
            return null;

        // The data folder is named with the SEQUENCE part of the id (id[11..]); the
        // full id lives in metadata.json — only an exact id match is accepted.
        var sequence = id[11..];
        var scanned = 0;
        foreach (var candidate in EnumerateDataFolders(dataRoot).Take(MaxVaultScanFolders))
        {
            scanned++;
            if (!string.Equals(Path.GetFileName(candidate), sequence, StringComparison.Ordinal))
                continue;

            var metadataPath = Path.Combine(candidate, "metadata.json");
            if (!File.Exists(metadataPath))
                continue;
            try
            {
                var record = RequestMetadataFile.Parse(
                    await File.ReadAllTextAsync(metadataPath, ct),
                    taskType,
                    Path.GetRelativePath(_store.RootPath, candidate)
                        .Replace(Path.DirectorySeparatorChar, '/'));
                if (record is not null &&
                    string.Equals(record.Id, id, StringComparison.Ordinal))
                {
                    _logger.LogInformation(
                        "request {Id} found in the vault (cache miss) — cache row self-healed", id);
                    return record;
                }
            }
            catch (IOException)
            {
                // unreadable — keep scanning
            }
        }
        return null;
    }

    private static IEnumerable<string> EnumerateDataFolders(string dataRoot)
    {
        foreach (var dateDir in Directory.EnumerateDirectories(dataRoot))
        foreach (var monthDir in Directory.EnumerateDirectories(dateDir))
        foreach (var dayDir in Directory.EnumerateDirectories(monthDir))
        foreach (var folder in Directory.EnumerateDirectories(dayDir))
            yield return folder;
    }

    // -- cache mirror + SSE --------------------------------------------------------------------------------------

    /// <summary>Cache mirror AFTER the durable write — failure never invalidates the vault (§6.7).</summary>
    private async Task MirrorRequestAsync(RequestRecord record, CancellationToken ct)
    {
        try
        {
            await _repository.UpsertAsync(ToRow(record), ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "cache mirror failed for request {Id} — vault stays authoritative, cache rebuilds on reconciliation",
                record.Id);
        }
    }

    private async Task MirrorActionsAsync(
        RequestRecord record, IReadOnlyList<RequestActionRecord> actions, CancellationToken ct)
    {
        try
        {
            foreach (var action in actions)
            {
                await _repository.UpsertActionAsync(new RequestActionRow(
                    action.Id, record.TaskType, record.Id, action.Skill,
                    RequestVocabulary.ToWire(action.Status),
                    action.Summary,
                    action.ApprovedAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                    action.ExecutedAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                    action.Result), ct);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "cache mirror failed for actions of request {Id} — vault stays authoritative", record.Id);
        }
    }

    private void Publish(string kind, RequestRecord record) =>
        _events.Publish(new ServerEvent(
            "request-updated",
            new RequestUpdatedPayload(kind, record.Id, record.TaskType),
            DateTimeOffset.UtcNow));

    private static IReadOnlyList<string> NormalizeParticipants(IReadOnlyList<string>? participants)
    {
        if (participants is null || participants.Count == 0)
            return [];
        if (participants.Count > RequestLimits.MaxParticipants)
            throw new ArgumentException($"too many participants (max {RequestLimits.MaxParticipants})");

        var result = new List<string>(participants.Count);
        foreach (var participant in participants)
        {
            if (string.IsNullOrWhiteSpace(participant))
                continue;
            var trimmed = participant.Trim();
            if (trimmed.Length > RequestLimits.MaxParticipantLength)
                throw new ArgumentException($"participant exceeds {RequestLimits.MaxParticipantLength} characters");
            if (!result.Contains(trimmed, StringComparer.Ordinal))
                result.Add(trimmed);
        }
        return result;
    }

    /// <summary>Renders <c>proposal.md</c> (§3.5): frontmatter + the proposed action list.</summary>
    private static string SerializeProposal(
        DateTimeOffset proposedAt, IReadOnlyList<RequestActionRecord> actions, string? model)
    {
        var sb = new StringBuilder();
        sb.Append("---\n");
        sb.Append("proposedAt: ").Append(proposedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        // Provenance (§3.5 model: <model-id>) — the LLM path names its provider model,
        // the deterministic seam keeps the 10B marker.
        sb.Append("model: ").Append(string.IsNullOrWhiteSpace(model)
            ? "deterministic-pipeline-core"
            : model.Trim()).Append('\n');
        sb.Append("confidence: high\n");
        sb.Append("---\n");
        sb.Append('\n').Append("## Proposed Actions").Append('\n');
        foreach (var action in actions)
        {
            sb.Append('\n').Append("### ").Append(action.Id).Append('\n');
            sb.Append("- **skill:** ").Append(action.Skill).Append('\n');
            sb.Append("- **summary:** ").Append(action.Summary ?? "(none)").Append('\n');
        }
        return sb.ToString();
    }
}
