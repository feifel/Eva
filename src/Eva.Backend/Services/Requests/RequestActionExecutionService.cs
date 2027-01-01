using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Concurrent;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// Wave 5a: DIRECT execution of ONE proposed action of a <c>ToDo</c> request — the
/// execution seam behind the chat confirmation ("ok, please do this" runs ONLY the
/// conversation-bound pending action, §5.5/§6.8) and the reminder scheduler's fire.
///
/// <para><b>Semantics (deliberate):</b> the action flips proposed → executed/failed
/// and the outcome is booked onto <c>action-NN.md</c> + <c>log.jsonl</c> (ONE commit)
/// — but the REQUEST's stage does NOT move: sibling proposals stay proposed (the
/// confirmation executes ONLY the bound action; subset-approval would reject them and
/// a request-level approve would complete the todo request — both wrong here). The
/// user keeps reviewing/approving the rest through Tab 5 like any proposed request.</para>
///
/// <para><b>Discipline (§6.8):</b> single-flight per (taskType, requestId, actionId) —
/// a second concurrent call gets <see cref="ActionExecutionStatus.Conflict"/>; the
/// handler leg runs OUTSIDE the pipeline transition gate (bounded backoff sleeps must
/// not serialize user transitions). The outcome write-back is ONE gated commit through
/// <see cref="RequestPipelineService.BookActionOutcomeAsync"/>, which re-validates
/// under the gate (action still <c>proposed</c>, request not discarded) — this service's
/// single-flight does NOT share with the 03-scanner executor's scan gate, so a late
/// booker is superseded: the booking is skipped with an honest warning (the side effect
/// already happened — never clobber, review MAJOR-2).</para>
/// </summary>
public sealed class RequestActionExecutionService
{
    private readonly RequestVaultStore _store;
    private readonly RequestRepository _repository;
    private readonly RequestPipelineService _pipeline;
    private readonly RequestExecutorService _executor;
    private readonly ILogger<RequestActionExecutionService> _logger;

    /// <summary>§6.8 single-flight — one in-flight execution per action.</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _inFlight = new(StringComparer.Ordinal);

    public RequestActionExecutionService(
        RequestVaultStore store,
        RequestRepository repository,
        RequestPipelineService pipeline,
        RequestExecutorService executor,
        ILogger<RequestActionExecutionService>? logger = null)
    {
        _store = store;
        _repository = repository;
        _pipeline = pipeline;
        _executor = executor;
        _logger = logger ?? NullLogger<RequestActionExecutionService>.Instance;
    }

    /// <summary>
    /// Executes one proposed action directly. Statuses mirror the legacy
    /// <see cref="ActionExecutionService"/>: NotFound (unknown request/action),
    /// Conflict (not proposed / in flight), Completed (the outcome is booked).
    /// </summary>
    public async Task<ActionExecutionResult> ExecuteAsync(
        string taskType, string requestId, string actionId, CancellationToken ct = default)
    {
        var flightKey = $"{taskType}/{requestId}/{actionId}";
        var gate = _inFlight.GetOrAdd(flightKey, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, ct))
        {
            return Conflict("this action is being executed right now (single-flight, §6.8)");
        }

        try
        {
            // -- load (OUTSIDE the pipeline gate — the handler leg may sleep) ----------
            var dataPath = await ResolveDataPathAsync(taskType, requestId, ct);
            if (dataPath is null)
                return NotFound($"request '{requestId}' not found");

            var record = await LoadRecordAsync(taskType, requestId, dataPath, ct);
            if (record is null)
                return NotFound($"request '{requestId}' not found");

            var action = await _store.ReadActionAsync(dataPath, actionId, ct);
            if (action is null)
                return NotFound($"action '{actionId}' not found in request '{requestId}'");
            if (action.Status != RequestActionStatus.Proposed)
                return Conflict($"action '{actionId}' is {RequestVocabulary.ToWire(action.Status)} — " +
                               "only proposed actions can be executed directly");

            // -- handler leg (retries + backoff inside the executor bridge) --------------
            var leg = await _executor.ExecuteLegAsync(record, action, ct);
            var outcomeText = leg.Status == RequestActionStatus.Executed
                ? leg.ResultText
                : leg.ResultText is { Length: > 0 } err
                    ? err
                    : "the handler reported failure without an error message";

            // -- book the outcome through the GATED pipeline seam (review MAJOR-2) ----
            // Under the transition gate the record + action are reloaded and
            // re-validated (action still proposed, request not discarded). The
            // per-action single-flight here does NOT share with the executor's scan
            // gate, so a late booker (the 03-scanner loop consumed/approved the
            // action, or a discard rejected it, while the leg ran) is SUPERSEDED:
            // the booking is skipped — the side effect already happened, so report
            // it honestly and let the vault state win (never clobber).
            var booked = await _pipeline.BookActionOutcomeAsync(
                taskType, requestId, action.Id, leg.Status, outcomeText,
                leg.BodyResolvedDetails, ct);
            if (!booked)
            {
                _logger.LogWarning(
                    "direct execution {Status} of {TaskType}/{RequestId}/{ActionId} was " +
                    "superseded before booking — the side effect already happened; " +
                    "the vault state wins",
                    leg.Status, taskType, requestId, actionId);
            }

            _logger.LogInformation(
                "direct execution {Status} of {TaskType}/{RequestId}/{ActionId} (booked={Booked})",
                leg.Status, taskType, requestId, actionId, booked);

            return new ActionExecutionResult(
                ActionExecutionStatus.Completed,
                ConflictReason: null,
                TodoId: record.Id,
                TodoTitle: record.Subject,
                ActionId: action.Id,
                ActionTitle: action.Summary,
                HandlerId: action.Skill,
                Success: leg.Status == RequestActionStatus.Executed,
                OutcomeText: leg.Status == RequestActionStatus.Executed ? outcomeText : null,
                Error: leg.Status == RequestActionStatus.Executed ? null : outcomeText);
        }
        finally
        {
            gate.Release();
            // Drop the entry when idle — the dictionary must not grow unbounded.
            if (gate.CurrentCount == 1)
                _inFlight.TryRemove(flightKey, out _);
        }
    }

    // -- lookup seams (Wave 5a: chat confirmation + reminder sweep) -------------------------

    /// <summary>What the chat confirmation needs to know about the action BOUND to a
    /// conversation: the mirror row (id/request/skill/summary) + the vault-first action
    /// record (payload — the mirror carries no payload column) + the request subject.</summary>
    public sealed record BoundActionInfo(
        RequestActionRow Row,
        RequestActionRecord? Action,
        string? RequestSubject)
    {
        /// <summary>True when the action file could not be read (vault glitch) — the
        /// caller decides whether the mirror data alone suffices.</summary>
        public bool PayloadMissing => Action is null;
    }

    /// <summary>
    /// The most recent PROPOSED action of <paramref name="taskType"/> whose payload
    /// carries <c>conversationId</c> = <paramref name="conversationId"/> (§5.5 chat
    /// binding — the mirror's conversation_id column is populated from the payload at
    /// mirror time). Vault-first payload read; a vault glitch degrades to the mirror
    /// row (never hides the binding).
    /// </summary>
    public async Task<BoundActionInfo?> FindBoundActionAsync(
        string taskType, string conversationId, CancellationToken ct = default)
    {
        var row = await _repository.FindActionByConversationAsync(taskType, conversationId, ct);
        if (row is null)
            return null;

        RequestActionRecord? action = null;
        string? subject = null;
        var dataPath = await ResolveDataPathAsync(taskType, row.RequestId, ct);
        if (dataPath is not null)
        {
            action = await _store.ReadActionAsync(dataPath, row.Id, ct);
            var record = await LoadRecordAsync(taskType, row.RequestId, dataPath, ct);
            subject = record?.Subject;
        }

        return new BoundActionInfo(row, action, subject);
    }

    /// <summary>
    /// Vault-first read of ONE action (payload included) — the reminder sweep parses
    /// <c>dueAt</c> from it. Null when the request or the action file is gone.
    /// </summary>
    public async Task<RequestActionRecord?> ReadActionRecordAsync(
        string taskType, string requestId, string actionId, CancellationToken ct = default)
    {
        var dataPath = await ResolveDataPathAsync(taskType, requestId, ct);
        return dataPath is null ? null : await _store.ReadActionAsync(dataPath, actionId, ct);
    }

    // -- resolution helpers ------------------------------------------------------------------------

    /// <summary>The data folder via the pointer (any stage) or the cache row.</summary>
    private async Task<string?> ResolveDataPathAsync(string taskType, string requestId, CancellationToken ct)
    {
        var pointer = await _store.FindPointerAsync(taskType, requestId, ct);
        if (pointer is not null)
            return pointer.Value.DataPath;

        var row = await _repository.GetAsync(taskType, requestId, ct);
        return row?.Path;
    }

    private async Task<RequestRecord?> LoadRecordAsync(
        string taskType, string requestId, string dataPath, CancellationToken ct)
    {
        var text = await _store.ReadDataFileAsync(dataPath, "metadata.json", ct);
        if (text is null)
            return null;
        return RequestMetadataFile.Parse(text, taskType, dataPath);
    }

    private static ActionExecutionResult NotFound(string reason) => new(
        ActionExecutionStatus.NotFound, reason,
        TodoId: string.Empty, TodoTitle: null, ActionId: string.Empty,
        ActionTitle: null, HandlerId: string.Empty,
        Success: false, OutcomeText: null, Error: reason);

    private static ActionExecutionResult Conflict(string reason) => new(
        ActionExecutionStatus.Conflict, reason,
        TodoId: string.Empty, TodoTitle: null, ActionId: string.Empty,
        ActionTitle: null, HandlerId: string.Empty,
        Success: false, OutcomeText: null, Error: reason);
}