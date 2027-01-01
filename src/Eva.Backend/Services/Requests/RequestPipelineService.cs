using System.Text;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Worklog;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Requests;

/// <summary>Manual-intake input (POST /api/requests — the manual adapter path, §6.10).</summary>
/// <param name="Source">Provenance for the created request (§6.10
/// <c>metadata.json source{kind,reference,url}</c>). Null (the manual-intake and the
/// pre-10D-2a default) → <c>source.kind = "manual"</c>, <c>reference = externalId</c>.
/// The 10D-2a producers (voice extraction, wiki drafts, todo follow-ups) pass their
/// own kind/reference so the <c>sourceRef</c> list filter can address them.</param>
/// <param name="CreatedAt">Received/created time override (Phase 10E-a collector: an
/// adapter that knows the event time — e.g. the graph adapter's message receive time —
/// passes it so the request lands under the RECEIVED day's id sequence (§6.10
/// per-task-type-per-day). Null → the pipeline's clock ("now").</param>
public sealed record CreateRequestInput(
    string TaskType,
    string Subject,
    string? Body,
    string? Priority,
    string? ExternalId,
    IReadOnlyList<string>? Participants,
    RequestSource? Source = null,
    DateTimeOffset? CreatedAt = null,
    // -- Wave 5a: the `todo` metadata extension (taskType "ToDo" producers only) --------
    string? TodoDue = null,
    bool? TodoDone = null,
    string? TodoProject = null,
    string? TodoAttachmentKind = null,
    string? TodoAttachmentMimeType = null,
    long? TodoAttachmentSizeBytes = null,
    string? TodoAttachmentName = null);

/// <summary>One proposed action (the deterministic proposal core — the LLM proposer of
/// Phase 10C fills this from the model; 10B ships the transition itself).</summary>
public sealed record ProposeActionInput(string Skill, string? Summary, string? Payload = null);

/// <summary>Full request view (GET /api/requests/{id}): state + actions + the durable
/// event trail + the human-readable description. Wave 5b (§5.5 per-file detail tabs):
/// the RAW <c>metadata.json</c> and <c>proposal.md</c> contents ride along (null when
/// the file does not exist yet — a requested-only request has no proposal.md).
/// Wave 12 (Phase 8): <see cref="Attachments"/> projects the request's attachment
/// folder (name/size/MIME/kind — request-RELATIVE paths only, §9).</summary>
public sealed record RequestDetailView(
    RequestRecord Request,
    IReadOnlyList<RequestActionRecord> Actions,
    IReadOnlyList<RequestLogEvent> Log,
    string? RequestMarkdown,
    string? MetadataJson = null,
    string? ProposalMarkdown = null,
    IReadOnlyList<RequestAttachmentInfo>? Attachments = null);

/// <summary>One attachment of a request's data folder (Wave 12 Phase 8 projection).
/// <see cref="Path"/> is REQUEST-relative (<c>attachments/&lt;name&gt;</c>) — never an
/// absolute vault path (§9). <see cref="Kind"/> is <c>file</c> or <c>skipped</c>
/// (the oversized-write placeholder note).</summary>
public sealed record RequestAttachmentInfo(
    string Name,
    string Path,
    long SizeBytes,
    string MimeType,
    string Kind,
    bool Skipped);

/// <summary>
/// Request pipeline state machine (§6.10/SPECS2 §4) — the in-process heart of the
/// pipeline (the four-process split of SPECS2 is NOT adopted, §16: Collector/Proposer/
/// ReviewApp/Executor run here, API/scheduler-driven, vault-first writes).
///
/// Transitions (validated — illegal steps are rejected with
/// <see cref="RequestConflictException"/>, never half-applied):
/// <code>
///   requested → proposed   (ProposeAsync — proposer; LLM leg arrived in 10C)
///   proposed  → approved   (ApproveAsync — ReviewApp, action subset)
///   proposed  → rejected   (RejectAsync — ReviewApp, whole request, data kept)
///   approved  → completed  (ApplyExecutionAsync — real executor, Phase 10D-1)
///   approved  → failed     (ApplyExecutionAsync — ≥1 action failed permanently, SPECS2 §7.3)
///   failed    → approved   (RetryFailedRequestAsync — manual retry via ReviewApp, §6.10)
/// </code>
/// Execution discipline (10D-1): the handler legs run OUTSIDE the gate in
/// <see cref="RequestExecutorService"/> (bounded backoff sleeps must not serialize the
/// workflow); <see cref="ApplyExecutionAsync"/> is the gated, conflict-checked apply —
/// it re-validates the pointer/action state before writing, so an external change in
/// between surfaces as a 409, never a clobber.
///
/// Discipline (binding, mirrors the todo/wiki services):
/// <list type="bullet">
///   <item>Vault first, cache after — a cache failure never invalidates the vault
///     (§6.7); logged, the cache rebuilds on the next reconciliation.</item>
///   <item>One Git commit per transition (user-paced, never tick-paced).</item>
///   <item>Every mutation emits a <c>request-updated</c> SSE event (kind ∈ created |
///     proposed | approved | rejected | completed | failed | retried |
///     action_refined | action_executed | action_failed).</item>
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

    /// <summary>Wave 12 (Phase 6): skill discovery — the typed refine/add paths validate
    /// a skill against the task type and its machine-readable field schema
    /// (<see cref="Services.Skills.SkillSchemaResolver"/>). NULL (test rigs that never
    /// touch typed editing) degrades to free-form: skill names pass through unvalidated.</summary>
    private readonly Services.Skills.SkillDiscoveryService? _skills;

    /// <summary>§6.1 Wave 3a: ReviewApp transitions (approve/reject/refine/retry)
    /// are user interactions — each logs an `interaction` entry (optional test seam).</summary>
    private readonly WorklogInteractionLogger? _interaction;

    /// <summary>
    /// In-process transition observers (Phase 10E-c seam — the SSE hub is client-facing
    /// only, so a transition had NO server-side consumer hook). Fired SYNCHRONOUSLY
    /// inside the transition gate, right after the SSE publish — a subscriber must stay
    /// cheap and never throw (the invocation is catch-all protected: a failing observer
    /// can never break a committed transition). Heavy work is TRIGGERED from here and
    /// awaited elsewhere (see RequestBacklogCounterService, which fire-and-forgets a
    /// single-flight counter refresh).
    /// </summary>
    public event Action<RequestUpdatedPayload>? Updated;

    public RequestPipelineService(
        RequestVaultStore store,
        RequestRepository repository,
        EvaEventHub events,
        RequestOptions? options = null,
        Func<DateTimeOffset>? clock = null,
        ILogger<RequestPipelineService>? logger = null,
        WorklogInteractionLogger? interaction = null,
        Services.Skills.SkillDiscoveryService? skills = null)
    {
        _store = store;
        _repository = repository;
        _events = events;
        _options = options ?? new RequestOptions();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _logger = logger ?? NullLogger<RequestPipelineService>.Instance;
        _interaction = interaction;
        _skills = skills;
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
        // Wave 5a (todo discard, §16): a ToDo request in the REQUESTED state can be
        // rejected directly — the todo facade's DELETE maps onto it (a born-requested
        // todo the user discards never earned a proposal; rejecting the 01 pointer is
        // the discard, the data folder stays as the audit record).
        (RequestStatus.Requested, RequestStatus.Rejected) => true,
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
    /// <param name="actor">
    /// The <c>log.jsonl</c> actor of the <c>request.created</c> line (§6.10 actor list).
    /// Null → the store's default (<c>collector</c>). The manual-intake ENDPOINT passes
    /// <see cref="RequestLogEvent.ActorUser"/> explicitly (a human action — lead decision
    /// 10E-a review); the Phase 10E-a collector passes
    /// <see cref="RequestLogEvent.ActorCollector"/> explicitly.
    /// </param>
    public async Task<RequestRecord> CreateAsync(
        CreateRequestInput input,
        CancellationToken ct = default,
        string? actor = null)
    {
        var (taskType, priority, participants, externalId) = ValidateCreateInput(input);

        await _gate.WaitAsync(ct);
        try
        {
            var now = input.CreatedAt ?? _clock();
            var record = new RequestRecord(
                Id: string.Empty, // the store allocates yyyy-MM-dd-#####
                TaskType: taskType,
                ExternalId: externalId,
                Source: input.Source ?? new RequestSource("manual", externalId, null),
                CreatedAt: now,
                Status: RequestStatus.Requested,
                Priority: priority,
                // One-line from birth (review 10C-MINOR-2): the Subject rides a header
                // line in request.md and the proposal prompt — newlines would inject lines.
                Subject: RequestText.OneLine(input.Subject),
                Participants: participants,
                DataPath: string.Empty,
                TodoDue: input.TodoDue,
                TodoDone: input.TodoDone,
                TodoProject: input.TodoProject,
                TodoAttachmentKind: input.TodoAttachmentKind,
                TodoAttachmentMimeType: input.TodoAttachmentMimeType,
                TodoAttachmentSizeBytes: input.TodoAttachmentSizeBytes,
                TodoAttachmentName: input.TodoAttachmentName);

            var (created, dataPath, _) = await _store.CreateRequestAsync(record, input.Body, ct, actor);
            _logger.LogInformation(
                "request {Id} created ({TaskType}, priority {Priority})", created.Id, taskType, priority);

            await MirrorRequestAsync(created, input.Body, ct);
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

    /// <summary>
    /// Producer path (Phase 10D-2a): creates a request BORN-PROPOSED — data folder
    /// (metadata status=proposed from birth, request.md, log.jsonl with
    /// <c>request.created</c> + <c>proposal.created</c>), the action-NN.md files,
    /// proposal.md and the <c>02-AiActionProposals</c> pointer, all in ONE commit
    /// (<see cref="RequestVaultStore.CreateProposedRequestAsync"/>). Bypasses the
    /// requested→proposed proposer loop on purpose: the producer already knows its
    /// action (its own extraction), and a crash between a plain create and a separate
    /// propose would leave a 01-orphan the generic proposer would re-propose with the
    /// WRONG skill. Mirrors the cache + emits <c>request-updated</c> (kind
    /// <c>proposed</c>) — ONE event for the whole transition.
    /// <paramref name="proposalMarkdown"/> optionally REPLACES the standard action-list
    /// <c>proposal.md</c> with the producer's own content (Wave 6, §16 WorkLogSubmission:
    /// "proposal.md = AI cleanup") — the action-NN.md files always carry the actions.
    /// <paramref name="fixedSequence"/> pins the id sequence (Wave 6: the daily worklog
    /// submission is fixed at 00000 — §16); null keeps the general per-day allocation.
    /// </summary>
    public async Task<RequestRecord> CreateWithProposalAsync(
        CreateRequestInput input,
        IReadOnlyList<ProposeActionInput> actions,
        string? model = null,
        string? proposalMarkdown = null,
        int? fixedSequence = null,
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

        var (taskType, priority, participants, externalId) = ValidateCreateInput(input);

        await _gate.WaitAsync(ct);
        try
        {
            // m2 (Wave-6 review): honor the producer's CreatedAt like CreateAsync:185
            // does — the WorkLogSubmission collector's day anchor and the pipeline
            // clock can straddle UTC midnight across the 15 s LLM leg; without this
            // the request files under the NEXT day's folder and the next day's pass
            // silently skips it ("folder exists").
            var now = input.CreatedAt ?? _clock();
            var record = new RequestRecord(
                Id: string.Empty, // the store allocates yyyy-MM-dd-#####
                TaskType: taskType,
                ExternalId: externalId,
                Source: input.Source ?? new RequestSource("manual", externalId, null),
                CreatedAt: now,
                Status: RequestStatus.Proposed, // born-proposed — the store pins it
                Priority: priority,
                Subject: RequestText.OneLine(input.Subject),
                Participants: participants,
                DataPath: string.Empty,
                TodoDue: input.TodoDue,
                TodoDone: input.TodoDone,
                TodoProject: input.TodoProject,
                TodoAttachmentKind: input.TodoAttachmentKind,
                TodoAttachmentMimeType: input.TodoAttachmentMimeType,
                TodoAttachmentSizeBytes: input.TodoAttachmentSizeBytes,
                TodoAttachmentName: input.TodoAttachmentName);

            var (created, _, written) = await _store.CreateProposedRequestAsync(
                record, input.Body, actions, model, proposalMarkdown, fixedSequence, ct);
            _logger.LogInformation(
                "request {Id} created+proposed ({TaskType}, {Actions} actions, model {Model})",
                created.Id, taskType, written.Count, model ?? "(default)");

            await MirrorRequestAsync(created, input.Body, ct);
            await MirrorActionsAsync(created, written, ct);
            Publish("proposed", created);
            return created;
        }
        catch
        {
            await AbortTransitionAsync("create-with-proposal", "<new>");
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Shared create-input validation (manual intake AND the born-proposed producer
    /// path): task type, subject/body limits, priority, participants, externalId.
    /// </summary>
    private static (string TaskType, string Priority, IReadOnlyList<string> Participants, string ExternalId)
        ValidateCreateInput(CreateRequestInput input)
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

        return (taskType, priority, participants, externalId);
    }

    // -- reads -----------------------------------------------------------------------------------------

    /// <summary>
    /// Filtered, paginated list (newest-first). Null/whitespace filters are absent
    /// (Phase-4 rule); invalid status values throw <see cref="ArgumentException"/> (400).
    /// <paramref name="sourceRef"/> matches <c>metadata.json source.reference</c>
    /// exactly (Phase 10D-2a — the 10D-2b review bands address requests by their source
    /// reference, e.g. a todo id or a transcript id).
    /// </summary>
    public async Task<IReadOnlyList<RequestRow>> ListAsync(
        string? taskType,
        string? status,
        string? sourceRef,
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

        var normalizedSourceRef = string.IsNullOrWhiteSpace(sourceRef) ? null : sourceRef.Trim();

        return await _repository.QueryAsync(normalizedTaskType, normalizedStatus, normalizedSourceRef,
            Math.Max(0, offset), Math.Clamp(limit, 1, 200), ct);
    }

    /// <summary>
    /// Action rows for a LIST page (Phase 10D-2b): the TODO band, the per-row strips
    /// and Tab 5's rows render each request's proposed actions — ONE bulk cache query
    /// per page (never per row), grouped by the (task_type, request_id) key. The cache
    /// mirror is the source for list views by design (the DETAIL view keeps the
    /// vault-first self-heal); a missing mirror degrades to an empty action list,
    /// exactly like a request without actions.
    /// </summary>
    public async Task<IReadOnlyDictionary<(string TaskType, string RequestId), IReadOnlyList<RequestActionRow>>> GetActionsForAsync(
        IReadOnlyList<RequestRow> rows, CancellationToken ct = default)
    {
        if (rows.Count == 0)
            return new Dictionary<(string, string), IReadOnlyList<RequestActionRow>>();

        var actions = await _repository.GetActionsByKeysAsync(
            rows.Select(r => (r.TaskType, r.Id)).ToList(), ct);
        return actions
            // Wave 12 (Phase 6A): removed actions stay audit records but leave EVERY
            // live view — the list row strips must not show them either.
            .Where(a => !a.Removed)
            .GroupBy(a => (a.TaskType, a.RequestId))
            .ToDictionary(g => g.Key, g => (IReadOnlyList<RequestActionRow>)g.ToList());
    }

    /// <summary>
    /// Wave 12 (Phase 2 — the paged contract): <c>GET /api/requests/page</c>.
    /// <paramref name="statusFilter"/> is <c>all</c> (no status filter), <c>pending</c>
    /// (requested|proposed|approved|failed) or <c>done</c> (completed|rejected).
    /// <paramref name="pageSize"/> defaults to 100 and is clamped to [1, 100];
    /// <paramref name="page"/> is 1-based (clamped to ≥ 1). FILTER-BEFORE-PAGINATE:
    /// the count reflects the full filtered set, the rows the requested window.
    /// </summary>
    public async Task<(IReadOnlyList<RequestRow> Rows, int TotalCount)> PageAsync(
        string? taskType,
        string? statusFilter,
        int page,
        int pageSize,
        string? sourceRef = null,
        CancellationToken ct = default)
    {
        var normalizedTaskType = string.IsNullOrWhiteSpace(taskType) ? null : taskType.Trim();
        if (normalizedTaskType is not null)
            normalizedTaskType = TaskTypeNames.EnsureValid(normalizedTaskType);

        IReadOnlyList<string>? statuses = (statusFilter ?? "all").Trim().ToLowerInvariant() switch
        {
            "" or "all" => null,
            "pending" => ["requested", "proposed", "approved", "failed"],
            "done" => ["completed", "rejected"],
            _ => throw new ArgumentException(
                $"unknown page status filter '{statusFilter}' (expected all, pending or done)"),
        };

        var normalizedSourceRef = string.IsNullOrWhiteSpace(sourceRef) ? null : sourceRef.Trim();
        var size = Math.Clamp(pageSize <= 0 ? 100 : pageSize, 1, 100);
        var pageNumber = Math.Max(1, page);

        var totalCount = await _repository.CountAsync(normalizedTaskType, statuses, normalizedSourceRef, ct);
        var rows = await _repository.QueryPagedAsync(
            normalizedTaskType, statuses, normalizedSourceRef,
            (pageNumber - 1) * size, size, ct);
        return (rows, totalCount);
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

            // Wave 5a: the self-heal carries the body too (the /api/todos list reads it
            // from the mirror) — a missing/unreadable request.md degrades to NULL.
            string? foundBody = null;
            try
            {
                if (await _store.ReadDataFileAsync(found.DataPath, "request.md", ct) is { } markdownText)
                    foundBody = RequestDescriptionFile.TryParseBody(markdownText);
            }
            catch (IOException) { /* degrade to NULL — the vault stays authoritative */ }
            await MirrorRequestAsync(found, foundBody, ct);
            row = new RequestRow(
                found.Id, found.TaskType, found.DataPath, found.ExternalId,
                RequestVocabulary.ToWire(found.Status), found.Priority, found.Subject,
                found.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                found.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                found.Source.Reference,
                foundBody,
                found.Source.Kind,
                found.TodoDue, found.TodoDone, found.TodoProject,
                found.TodoAttachmentKind, found.TodoAttachmentMimeType,
                found.TodoAttachmentSizeBytes, found.TodoAttachmentName);
        }

        var actions = await LoadActionsAsync(row.Path, ct);
        var log = await _store.ReadLogAsync(row.Path, ct);
        var markdown = await _store.ReadDataFileAsync(row.Path, "request.md", ct);

        // Wave 5b (§5.5): the raw metadata.json + proposal.md for the per-file detail
        // tabs — read-only projections of the existing data folder (null when the file
        // does not exist: a requested-only request has no proposal.md yet).
        var metadataJson = await _store.ReadDataFileAsync(row.Path, "metadata.json", ct);
        var proposalMarkdown = await _store.ReadDataFileAsync(row.Path, "proposal.md", ct);

        // Wave 12 (Phase 6A): removed actions leave the live Actions tab — the
        // action-NN.md file + the log.jsonl trail stay as the audit record.
        // Wave 12 (Phase 8): the attachment folder is projected alongside.
        var attachments = await ProjectAttachmentsAsync(row.Path, ct);

        var record = await LoadRecordAsync(row, ct);
        return record is null
            ? null
            : new RequestDetailView(record, actions.Where(a => !a.Removed).ToList(),
                log, markdown, metadataJson, proposalMarkdown, attachments);
    }

    /// <summary>
    /// Wave 12 (Phase 8): projects the request's <c>attachments/</c> folder — one
    /// entry per file (name, size, MIME guess, <c>file</c>/<c>skipped</c> kind).
    /// Paths are REQUEST-relative (<c>attachments/&lt;name&gt;</c>), never absolute
    /// (§9). A missing/unreadable folder degrades to an EMPTY list (attachments are
    /// optional; the detail view must not fail over them).
    /// </summary>
    private async Task<IReadOnlyList<RequestAttachmentInfo>> ProjectAttachmentsAsync(
        string dataPath, CancellationToken ct)
    {
        var attachmentsDir = Path.Combine(_store.RootPath,
            dataPath.Replace('/', Path.DirectorySeparatorChar),
            Services.Requests.RequestAttachments.FolderName);
        try
        {
            if (!Directory.Exists(attachmentsDir))
                return [];

            var entries = new List<RequestAttachmentInfo>();
            foreach (var filePath in Directory.EnumerateFiles(attachmentsDir)
                         .OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal))
            {
                var name = Path.GetFileName(filePath);
                var skipped = name.EndsWith(RequestAttachments.SkippedExtension, StringComparison.Ordinal);
                long size;
                try { size = new FileInfo(filePath).Length; }
                catch (IOException) { continue; }

                entries.Add(new RequestAttachmentInfo(
                    name,
                    $"{RequestAttachments.FolderName}/{name}",
                    size,
                    GuessMimeType(skipped
                        ? name[..(name.Length - RequestAttachments.SkippedExtension.Length)]
                        : name),
                    skipped ? "skipped" : "file",
                    skipped));
            }
            return entries;
        }
        catch (IOException)
        {
            return []; // degrade — the vault stays authoritative
        }
    }

    /// <summary>Small extension→MIME table for the attachment projection (unknown
    /// extensions ride application/octet-stream — the download route sends the same
    /// guess as Content-Type).</summary>
    internal static string GuessMimeType(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".txt" or ".md" or ".markdown" => "text/plain",
            ".json" or ".jsonl" => "application/json",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".pdf" => "application/pdf",
            ".csv" => "text/csv",
            _ => "application/octet-stream",
        };
    }

    /// <summary>
    /// Wave 12 (Phase 8): resolves an attachment DOWNLOAD target — validates the task
    /// type, the request id and the attachment NAME (flat file only: no traversal
    /// segments, no absolute paths, no subfolders, no leading dots — the collector's
    /// sanitizer guarantees the on-disk shape), then resolves strictly inside the
    /// request's <c>attachments/</c> folder through the shared executor-side validator
    /// (<see cref="RequestAttachments.ValidateAttachmentPath"/> — no traversal, no
    /// absolute paths, resolved-target containment; §6.10/§9). Null when the request
    /// or the file does not exist (the endpoint maps it to 404);
    /// <see cref="ArgumentException"/> on a hostile name (400). The returned path is
    /// for the file stream ONLY — the API never exposes an absolute vault path.
    /// </summary>
    public async Task<string?> ResolveAttachmentPathAsync(
        string taskType, string requestId, string name, CancellationToken ct)
    {
        taskType = TaskTypeNames.EnsureValid(taskType);
        if (!RequestIds.IsValid(requestId))
            return null;

        if (string.IsNullOrWhiteSpace(name) ||
            name is "." or ".." ||
            name[0] == '.' ||
            name.Contains('/') || name.Contains('\\') || name.Contains(':') ||
            Path.IsPathRooted(name))
            throw new ArgumentException($"'{name}' is not a valid attachment name");

        var detail = await GetAsync(taskType, requestId, ct);
        if (detail is null)
            return null;

        var relative = $"{RequestAttachments.FolderName}/{name}";
        string vaultRelative;
        try
        {
            vaultRelative = RequestAttachments.ValidateAttachmentPath(_store.Vault, detail.Request.DataPath, relative);
        }
        catch (Services.Storage.Vault.VaultException)
        {
            return null; // anything escaping the attachments folder is a 404, never a 500
        }

        var full = Path.Combine(_store.RootPath,
            vaultRelative.Replace('/', Path.DirectorySeparatorChar));
        return File.Exists(full) ? full : null;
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
                RequestVaultStore.SerializeProposal(now, written, model), ct);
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
            await MirrorRequestAsync(updated, null, ct);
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
    /// boundary.
    ///
    /// <para><b>Subset semantics (review MAJOR):</b> when an explicit subset is
    /// approved, the REMAINING proposed actions are flipped to <c>rejected</c> in this
    /// SAME transition (logged as <c>action.declined</c>). They cannot be left
    /// <c>proposed</c>: the request has moved to approved→completed, and every
    /// per-action transition (approve / reject / refine) requires the proposed status —
    /// so leftovers would be orphaned and unresolvable forever. A whole-request approve
    /// (null/empty ids) selects everything and leaves no remainder.</para>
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
            // Wave 12 (Phase 6A): removed actions leave the approval subset — their
            // audit record (file + log trail) survives, the decision does not include them.
            var proposed = existing
                .Where(a => a.Status == RequestActionStatus.Proposed && !a.Removed)
                .ToList();
            if (proposed.Count == 0)
                throw new RequestConflictException(
                    $"request '{requestId}' has no proposed actions to approve");

            List<RequestActionRecord> selected;
            if (actionIds is { Count: > 0 })
            {
                selected = proposed.Where(a => actionIds.Contains(a.Id, StringComparer.Ordinal)).ToList();
                if (selected.Count == 0)
                    throw new RequestConflictException(
                        $"none of the requested action ids ({string.Join(", ", actionIds!)}) " +
                        "is a proposed action of this request");
                var unknown = actionIds.Where(id => !proposed.Any(p =>
                        string.Equals(p.Id, id, StringComparison.Ordinal))).ToList();
                if (unknown.Count > 0)
                    throw new ArgumentException(
                        $"unknown action ids: {string.Join(", ", unknown)} (expected proposed actions of this request)");
            }
            else
            {
                // Wave 12 (Phase 7): no explicit subset → the PERSISTED selection
                // (selected: frontmatter, default true). Unselected proposed actions
                // are declined in the SAME transition below.
                selected = proposed.Where(a => a.Selected).ToList();
                if (selected.Count == 0)
                    throw new RequestConflictException(
                        $"request '{requestId}' has no SELECTED proposed actions to approve " +
                        "(select at least one action, or approve with an explicit subset)");
            }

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

            // Subset/selection approve (review MAJOR + Wave 12 Phase 7): EVERY still-
            // proposed action outside the approved set flips to rejected in this SAME
            // transition — they would otherwise stay orphaned forever (request →
            // approved→completed; per-action transitions require proposed). This now
            // covers both paths: an explicit actionIds subset AND the persisted-
            // selection default (whole-request approve of all selected actions).
            var declined = proposed.Where(p => !selected.Any(s => s.Id == p.Id)).ToList();
            if (declined.Count > 0)
            {
                foreach (var action in declined)
                {
                    await _store.WriteActionAsync(dataPath,
                        action with { Status = RequestActionStatus.Rejected },
                        commitMessage: string.Empty, commit: false, ct: ct);
                }
                await _store.AppendLogEventAsync(dataPath,
                    RequestLogEvent.ActionDeclined(now, declined.Select(a => a.Id).ToList()),
                    commitMessage: string.Empty, commit: false, ct: ct);
            }

            // Wave 12 (Phase 5A): the accepted-actions snapshot — ONE JSONL line for
            // the COMPLETE final decision (approved + declined, proposal-time id
            // mapping), carried by the transition commit (the 02-pointer deletion
            // below). Append-only; separate from proposal.md and the action files;
            // future-learning record only (no model consumes it in this wave, §16).
            await WriteAcceptedSnapshotAsync(record, dataPath, now, proposed, approved, ct);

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
            await MirrorRequestAsync(updated, null, ct);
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
    /// Wave 12 (Phase 5A): writes ONE <c>accepted-actions.jsonl</c> line for a
    /// completed approval decision — the COMPLETE final decision (approved + declined),
    /// one entry per proposed action in proposal order. The proposal-time id mapping
    /// comes from the proposal.md machine block (<see cref="RequestVaultStore.ParseProposalActions"/>);
    /// a legacy proposal without the block falls back to the first <c>proposed</c>
    /// log event (the proposal-time action list). An action matching neither is
    /// honestly recorded with a null <c>ProposalActionId</c> — never a wrong guess.
    /// UNCOMMITTED: the approve transition's 02-pointer deletion carries the commit.
    /// </summary>
    private async Task WriteAcceptedSnapshotAsync(
        RequestRecord record, string dataPath, DateTimeOffset now,
        IReadOnlyList<RequestActionRecord> proposed,
        IReadOnlyList<RequestActionRecord> approved,
        CancellationToken ct)
    {
        var approvedIds = approved.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);

        HashSet<string>? proposalIds = null;
        var proposalMarkdown = await _store.ReadDataFileAsync(dataPath, "proposal.md", ct);
        var proposalEntries = RequestVaultStore.ParseProposalActions(proposalMarkdown);
        if (proposalEntries is { Count: > 0 })
        {
            proposalIds = proposalEntries.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        }
        else
        {
            // Legacy fallback: the first `proposal.created` log event names the
            // proposal-time ids (RequestLogEvent.Proposed).
            try
            {
                var log = await _store.ReadLogAsync(dataPath, ct);
                var first = log.FirstOrDefault(l =>
                    l.Event == "proposal.created" && l.Actions is { Count: > 0 });
                if (first is not null)
                    proposalIds = first.Actions!.ToHashSet(StringComparer.Ordinal);
            }
            catch (IOException) { /* degrade — no proposal-time mapping */ }
        }

        var snapshot = new AcceptedActionsSnapshot(
            now, record.Id, record.TaskType, now,
            proposed.Select(a => new AcceptedActionSnapshotEntry(
                a.Id,
                proposalIds is not null && proposalIds.Contains(a.Id) ? a.Id : null,
                a.Skill,
                a.Summary,
                a.Payload,
                approvedIds.Contains(a.Id),
                approvedIds.Contains(a.Id) ? "approved" : "declined")).ToList());

        await _store.AppendAcceptedActionsAsync(dataPath,
            AcceptedActionsFile.Serialize(snapshot), ct);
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
            // Wave 5a: Requested is rejectable too (the todo-discard path — a todo that
            // never earned a proposal can still be deleted by the user).
            if (record.Status != RequestStatus.Proposed && record.Status != RequestStatus.Requested)
                throw new RequestConflictException(
                    $"request '{requestId}' is {RequestVocabulary.ToWire(record.Status)} — only proposed/requested requests can be rejected");
            var wasRequested = record.Status == RequestStatus.Requested;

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

            // Pointer deletion (data kept) is the transition boundary — the pointer's
            // CURRENT stage decides which folder it lives in (01 for requested, 02 for
            // proposed; Wave 5a todo-discard path).
            await _store.DeletePointerAsync(record.TaskType,
                wasRequested ? RequestStage.Requested : RequestStage.Proposed,
                record.Id + RequestVaultStore.PointerExtension,
                $"requests: reject {record.Id}", ct: ct);

            var updated = record with { Status = RequestStatus.Rejected };
            _logger.LogInformation("request {Id} rejected", record.Id);
            await MirrorRequestAsync(updated, null, ct);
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

    // -- Wave 5a: the todo-facade seams (SPECS.md §16 — todos ARE ToDo requests) ----------

    /// <summary>
    /// The todo EDIT path (PATCH /api/todos + the todo.create extend): metadata RMW
    /// (subject + the <c>todo</c> extension) and the <c>request.md</c> body rewrite in
    /// ONE commit. The body rewrite PRESERVES a trailing <c>## Attachments</c> section
    /// (AppendReferencesAsync owns it). Null arguments leave the field unchanged;
    /// <paramref name="mutateTodo"/> rewrites the <c>todo</c> extension (due/done/
    /// project — the user-verification flag lives HERE, orthogonal to the lifecycle).
    /// Emits <c>request-updated</c> kind <c>updated</c>.
    /// </summary>
    public async Task<RequestRecord> PatchRequestAsync(
        string taskType,
        string requestId,
        string? subject,
        string? body,
        Func<RequestRecord, RequestRecord>? mutateTodo,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var (record, dataPath) = await LoadTransitionContextAsync(taskType, requestId, ct);

            // 1. metadata.json — subject + todo extension (UNCOMMITTED: the commit
            //    boundary is step 3, ONE commit per edit).
            var updated = record;
            if (subject is not null || mutateTodo is not null)
            {
                updated = await _store.UpdateMetadataAsync(
                    dataPath,
                    r =>
                    {
                        var m = mutateTodo?.Invoke(r) ?? r;
                        return subject is null ? m : m with { Subject = subject };
                    },
                    commitMessage: string.Empty,
                    commit: false,
                    ct: ct);
            }

            // 2. request.md body — regenerate the description, re-attaching the
            //    attachments section verbatim (the folder stays self-contained).
            if (body is not null)
            {
                var existing = await _store.ReadDataFileAsync(dataPath, "request.md", ct);
                var attachments = ExtractAttachmentsSection(existing);
                var content = RequestDescriptionFile.Serialize(updated, body);
                if (attachments is not null)
                    content += "\n" + attachments;
                await _store.WriteDataFileAsync(dataPath, "request.md", content, ct);
            }

            // 3. The commit boundary carries every uncommitted write above.
            await _store.CommitAsync($"requests: patch {requestId}", ct);

            await MirrorRequestAsync(updated, body, ct);
            Publish("updated", updated);
            _logger.LogInformation("request {Id} patched", requestId);
            return updated;
        }
        catch
        {
            await AbortTransitionAsync("patch", requestId);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The <c>## Attachments</c> section of a request.md (null when absent) —
    /// the body rewrite re-appends it verbatim after the regenerated body.</summary>
    private static string? ExtractAttachmentsSection(string? requestMd)
    {
        if (string.IsNullOrEmpty(requestMd))
            return null;
        var marker = "\n## Attachments";
        var index = requestMd.IndexOf(marker, StringComparison.Ordinal);
        return index < 0 ? null : requestMd[index..].TrimStart('\n');
    }

    /// <summary>
    /// Attaches ONE proposed action to a <c>ToDo</c> request WITHOUT a stage transition
    /// (Wave 5a — the manual action API + the migration's carry-over): valid while the
    /// request is <c>requested</c> or <c>proposed</c>; the action file lands in the next
    /// free <c>action-NN</c> slot, <c>proposal.created</c> is logged, ONE commit,
    /// <c>request-updated</c> kind <c>updated</c>. (The proposal GUARANTEE of a fresh
    /// todo rides the born-proposed/propose paths — this seam adds to an existing one.)
    /// Wave 12 (Phase 6A): the HTTP add-action route passes <paramref name="fields"/>
    /// (typed — validated against the skill schema, serialized into the flat-YAML
    /// payload) and <paramref name="logActionAdded"/> (<c>action.added</c> instead of
    /// <c>proposed</c> — a human review decision, §6.10 actor user).
    /// </summary>
    public async Task<RequestActionRecord> AttachActionAsync(
        string taskType,
        string requestId,
        ProposeActionInput action,
        CancellationToken ct = default,
        IReadOnlyDictionary<string, System.Text.Json.JsonElement>? fields = null,
        bool logActionAdded = false)
    {
        if (string.IsNullOrWhiteSpace(action.Skill))
            throw new ArgumentException("an action needs a skill");
        if (fields is not null && action.Payload is not null)
            throw new ArgumentException(
                "provide either 'fields' (typed) or 'payload' (raw compatibility), not both");
        if (action.Summary is { Length: > RequestLimits.MaxSummaryLength })
            throw new ArgumentException($"action summary exceeds {RequestLimits.MaxSummaryLength} characters");
        if (action.Payload is { Length: > RequestLimits.MaxPayloadLength })
            throw new ArgumentException($"action payload exceeds {RequestLimits.MaxPayloadLength} characters");

        await _gate.WaitAsync(ct);
        try
        {
            var (record, dataPath) = await LoadTransitionContextAsync(taskType, requestId, ct);
            if (record.Status != RequestStatus.Requested && record.Status != RequestStatus.Proposed)
                throw new RequestConflictException(
                    $"request '{requestId}' is {RequestVocabulary.ToWire(record.Status)} — " +
                    "actions can only be attached to requested/proposed requests");

            // Wave 12 (Phase 6A): the skill must exist and apply to the task type
            // (400-shaped ArgumentException); discovery-null rigs degrade to
            // pass-through (documented above). Typed fields validate against the
            // resolved skill's effective field schema.
            var skillName = action.Skill.Trim();
            Services.Skills.SkillRecord? skillRecord = null;
            if (_skills is not null)
                skillRecord = await FindSkillForValidationAsync(skillName, taskType, ct);

            string? payload = action.Payload;
            if (fields is not null)
            {
                var schema = skillRecord is null
                    ? null
                    : Services.Skills.SkillSchemaResolver.Resolve(skillRecord);
                var effective = schema is not null
                    ? Services.Skills.SkillFieldValidator.Validate(schema, fields)
                    : Services.Skills.SkillFieldValidator.StringifyFreeForm(fields);
                payload = BuildValidatedPayload(effective);
            }

            var existing = await LoadActionsAsync(dataPath, ct);
            if (existing.Count >= RequestLimits.MaxActions)
                throw new RequestConflictException(
                    $"request '{requestId}' already carries the maximum of {RequestLimits.MaxActions} actions");

            // Next free slot — action ids are filename-pinned (10C review).
            var next = 1;
            foreach (var existingAction in existing)
            {
                if (RequestActionFile.IsCanonicalActionId(existingAction.Id) &&
                    int.TryParse(existingAction.Id[7..], out var slot) && slot >= next)
                    next = slot + 1;
            }

            var now = _clock();
            var written = new RequestActionRecord(
                RequestActionFile.BuildId(next), skillName, RequestActionStatus.Proposed,
                action.Summary?.Trim(), payload, null, null, null);
            await _store.WriteActionAsync(dataPath, written,
                commitMessage: string.Empty, commit: false, ct: ct);
            await _store.AppendLogEventAsync(dataPath,
                logActionAdded
                    ? RequestLogEvent.ActionAdded(now, written.Id)
                    : RequestLogEvent.Proposed(now, [written.Id]),
                commitMessage: string.Empty, commit: false, ct: ct);
            await _store.CommitAsync($"requests: attach action to {requestId}", ct);

            await MirrorActionsAsync(record, [written], ct);
            // Wave 12 (review m4): a distinct kind — the UI refreshes on every
            // request-updated regardless, and the interaction logger picks the
            // structural review decisions up from here.
            Publish("action_added", record);
            _logger.LogInformation("action {Action} attached to request {Id}", written.Id, requestId);
            return written;
        }
        catch
        {
            await AbortTransitionAsync("attach-action", requestId);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Discards a request from EVERY view without a legal transition chain (Wave 5a
    /// todo DELETE): flips the status to <c>rejected</c> from ANY state (terminal
    /// requests included — the state machine has no edge for them, but a discarded
    /// todo must vanish from the todo list), rejects still-proposed actions, deletes
    /// any remaining pointer and logs <c>request.rejected</c> (actor user). Idempotent
    /// when already rejected. The data folder stays as the permanent audit record.
    /// </summary>
    public async Task<RequestRecord> DiscardAsync(
        string taskType, string requestId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var (record, dataPath) = await LoadTransitionContextAsync(taskType, requestId, ct);
            if (record.Status == RequestStatus.Rejected)
                return record; // idempotent — already discarded

            var now = _clock();
            var existing = await LoadActionsAsync(dataPath, ct);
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
                new RequestLogEvent(now, RequestLogEvent.ActorUser, "request.rejected",
                    Actions: rejectedIds, Detail: "discarded by the user"),
                commitMessage: string.Empty, commit: false, ct: ct);
            await UpdateStatusAsync(record, dataPath, RequestStatus.Rejected,
                commit: false, ct: ct);

            // EVERY pointer of the request goes (an approved request carries one per
            // approved action — a stale 03 pointer would let the executor run actions
            // of a discarded request). The pointer deletion is the commit boundary;
            // when none existed (terminal), DeleteAllPointersAsync flushes anyway.
            await _store.DeleteAllPointersAsync(taskType, requestId,
                $"requests: discard {requestId}", ct);

            var updated = record with { Status = RequestStatus.Rejected };
            _logger.LogInformation("request {Id} discarded (todo delete)", requestId);
            await MirrorRequestAsync(updated, null, ct);
            await MirrorActionsAsync(updated, await LoadActionsAsync(dataPath, ct), ct);
            Publish("rejected", updated);
            return updated;
        }
        catch
        {
            await AbortTransitionAsync("discard", requestId);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Wave 5a (review MAJOR-2): the GATED booking seam for DIRECT action execution —
    /// <see cref="RequestActionExecutionService"/> runs the handler leg OUTSIDE the
    /// transition gate (bounded backoff sleeps must not serialize user transitions)
    /// and books the outcome through here (chat confirmation + the reminder sweep).
    /// Under the gate the record + action are reloaded FRESH and re-validated: the
    /// action is still <c>proposed</c> AND the request was not discarded
    /// (<c>rejected</c>) in between — the same re-validate discipline as
    /// <see cref="ApplyExecutionAsync"/>. Then the action file + the audit trail are
    /// written and committed as ONE transition, mirrored and published.
    /// SUPERSEDED — the action already left <c>proposed</c> (the 03-scanner executor
    /// loop consumed it, a discard rejected it, a parallel pass booked it) or the
    /// request vanished → <c>false</c> WITHOUT booking: the side effect already
    /// happened, the caller must warn honestly and the vault state wins (never
    /// clobber — the same honesty as the legacy ActionExecutionService's lost-log
    /// path). Direct single-flight is PER SERVICE and does NOT share with the
    /// executor's scan gate, so this re-validation is what makes a late booker
    /// harmless. <paramref name="bodyResolvedDetails"/> carries the execution-time
    /// body-fallback audit details (§6.8/§6.10 — one <c>action.body_resolved</c> line
    /// per injected field, same transition commit).
    /// </summary>
    public async Task<bool> BookActionOutcomeAsync(
        string taskType,
        string requestId,
        string actionId,
        RequestActionStatus status,
        string resultText,
        IReadOnlyList<string>? bodyResolvedDetails = null,
        CancellationToken ct = default)
    {
        if (status is not (RequestActionStatus.Executed or RequestActionStatus.Failed))
            throw new ArgumentException("only terminal outcomes (executed/failed) can be booked");
        taskType = TaskTypeNames.EnsureValid(taskType);
        if (!RequestIds.IsValid(requestId))
            throw new RequestConflictException($"'{requestId}' is not a valid request id");
        if (!TryActionNumber(actionId, out _))
            throw new RequestConflictException($"'{actionId}' is not a valid action id");

        await _gate.WaitAsync(ct);
        try
        {
            (RequestRecord Record, string DataPath) loaded;
            try
            {
                loaded = await LoadTransitionContextAsync(taskType, requestId, ct);
            }
            catch (RequestConflictException ex)
            {
                // The request vanished between the leg and the booking — nothing to
                // book against. The side effect already happened: warn honestly.
                _logger.LogWarning(ex,
                    "booking superseded — request {TaskType}/{RequestId} not found (gone mid-execution)",
                    taskType, requestId);
                return false;
            }

            var (record, dataPath) = loaded;
            if (record.Status == RequestStatus.Rejected)
            {
                _logger.LogWarning(
                    "booking skipped — request {TaskType}/{RequestId} was discarded while the " +
                    "direct execution was in flight (the side effect already happened)",
                    taskType, requestId);
                return false;
            }

            var action = await _store.ReadActionAsync(dataPath, actionId, ct);
            if (action is null || action.Status != RequestActionStatus.Proposed)
            {
                _logger.LogWarning(
                    "booking skipped — action {TaskType}/{RequestId}/{ActionId} is '{State}' " +
                    "(not proposed — superseded; the side effect already happened)",
                    taskType, requestId, actionId,
                    action is null ? "missing" : RequestVocabulary.ToWire(action.Status));
                return false;
            }

            var now = _clock();
            // Execution-time body-fallback audit (§6.8/§6.10): one action.body_resolved
            // per injected field — ahead of the terminal event, same ONE transition commit.
            foreach (var detail in bodyResolvedDetails ?? [])
                await _store.AppendLogEventAsync(dataPath,
                    RequestLogEvent.BodyResolved(now, actionId, detail),
                    commitMessage: string.Empty, commit: false, ct: ct);
            var booked = action with
            {
                Status = status,
                ExecutedAt = now,
                Result = resultText,
            };
            await _store.WriteActionAsync(dataPath, booked,
                commitMessage: string.Empty, commit: false, ct: ct);
            await _store.AppendLogEventAsync(dataPath,
                status == RequestActionStatus.Executed
                    ? RequestLogEvent.ActionExecuted(now, actionId, resultText, "attempts=1")
                    : RequestLogEvent.ActionFailed(now, actionId, resultText, attempts: 1),
                commitMessage: string.Empty, commit: false, ct: ct);
            // The commit carries action write + audit trail (ONE transition).
            await _store.CommitAsync(
                $"requests: {RequestVocabulary.ToWire(status)} {actionId} of {requestId}", ct);

            await MirrorActionsAsync(record, [booked], ct);
            Publish(status == RequestActionStatus.Executed ? "action_executed" : "action_failed", record);
            _logger.LogInformation(
                "direct execution outcome booked: {TaskType}/{RequestId}/{ActionId} → {Status}",
                taskType, requestId, actionId, RequestVocabulary.ToWire(status));
            return true;
        }
        catch
        {
            await AbortTransitionAsync("book-outcome", $"{requestId}/{actionId}");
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
        string? skill = null,
        IReadOnlyDictionary<string, System.Text.Json.JsonElement>? fields = null,
        CancellationToken ct = default)
    {
        if (summary is null && payload is null && fields is null && skill is null)
            throw new ArgumentException("summary, fields, payload or skill is required");
        if (fields is not null && payload is not null)
            throw new ArgumentException(
                "provide either 'fields' (typed — validated against the skill schema) " +
                "or 'payload' (raw compatibility), not both");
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

            // Wave 12 (Phase 6): the skill change validates against the task type, the
            // typed fields validate against the skill's machine-readable field schema
            // and serialize into the existing flat-YAML payload format.
            var (newSkill, newPayload) = await ResolveRefinedPayloadAsync(
                taskType, action, skill, fields, payload, ct);

            var updated = action with
            {
                // One-line normalization (review 10C-MINOR-2, same defect class as
                // the proposal parser): a refined multi-line summary would inject
                // real sections into action-NN.md on re-parse — collapse to spaces.
                Summary = summary is null ? action.Summary : RequestText.OneLine(summary),
                Payload = newPayload ?? action.Payload,
                Skill = newSkill,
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

    /// <summary>
    /// Wave 12 (Phase 6): resolves the refined skill + payload. Skill change →
    /// resolved against discovery and validated against the task type (unknown skill /
    /// not applicable → <see cref="ArgumentException"/> → 400; a skill change on an
    /// approved/executed action never reaches here — the caller's proposed-only gate
    /// rejects it first). Typed <paramref name="fields"/> → validated against the
    /// skill's effective field schema (<see cref="Services.Skills.SkillSchemaResolver"/>)
    /// and serialized through <see cref="RequestActionPayload.Build"/>; a skill
    /// WITHOUT a schema degrades to free-form stringification. Raw
    /// <paramref name="payload"/> rides through unchanged (compatibility mode).
    /// Null <paramref name="skills"/> discovery (test rigs) degrades to pass-through.
    /// </summary>
    private async Task<(string NewSkill, string? NewPayload)> ResolveRefinedPayloadAsync(
        string taskType,
        RequestActionRecord action,
        string? skill,
        IReadOnlyDictionary<string, System.Text.Json.JsonElement>? fields,
        string? payload,
        CancellationToken ct)
    {
        var newSkill = action.Skill;
        Services.Skills.SkillRecord? skillRecord = null;

        if (skill is not null)
        {
            newSkill = skill.Trim();
            if (newSkill.Length == 0)
                throw new ArgumentException("skill must not be empty");
            skillRecord = await FindSkillForValidationAsync(newSkill, taskType, ct);
        }

        if (fields is not null)
        {
            // The fields validate against the EFFECTIVE skill (the new one when the
            // refine changes it, otherwise the action's current skill).
            if (skillRecord is null && (skill is not null || _skills is not null))
                skillRecord = await FindSkillForValidationAsync(newSkill, taskType, ct);

            var schema = skillRecord is null
                ? null
                : Services.Skills.SkillSchemaResolver.Resolve(skillRecord);
            var effective = schema is not null
                ? Services.Skills.SkillFieldValidator.Validate(schema, fields)
                : Services.Skills.SkillFieldValidator.StringifyFreeForm(fields);
            return (newSkill, BuildValidatedPayload(effective));
        }

        return (newSkill, payload);
    }

    /// <summary>Serializes a validated typed-field set into the flat-YAML payload
    /// (nullability adapter — the validator produces string values, the payload
    /// builder accepts nullable pairs).</summary>
    private static string? BuildValidatedPayload(IReadOnlyDictionary<string, string> values) =>
        RequestActionPayload.Build(values.Select(p =>
            new KeyValuePair<string, string?>(p.Key, p.Value)));

    /// <summary>Resolves + validates a skill name for a task-type-bound refine/add:
    /// unknown skill → <see cref="ArgumentException"/>; a skill that does not apply to
    /// the task type (no exact match, no <c>[*]</c> wildcard — <see cref="Services.Skills.SkillRecord.AppliesTo"/>)
    /// → <see cref="ArgumentException"/>. Null when discovery is not configured
    /// (the test-rig degrade path — production DI always registers it).</summary>
    private async Task<Services.Skills.SkillRecord?> FindSkillForValidationAsync(
        string name, string taskType, CancellationToken ct)
    {
        if (_skills is null)
            return null;

        var skill = await _skills.FindAsync(name, ct)
            ?? throw new ArgumentException($"unknown skill '{name}'");
        if (!skill.AppliesTo(taskType))
            throw new ArgumentException(
                $"skill '{name}' does not apply to task type '{taskType}' " +
                $"(declared task types: {string.Join(", ", skill.TaskTypes)})");
        return skill;
    }

    // -- Wave 12 (Phase 6A/7): the ReviewApp selection + remove transitions ---------------------------------

    /// <summary>
    /// Wave 12 (Phase 7): persists the ReviewApp checkbox state (<c>selected:</c>
    /// frontmatter of the action-NN.md — default true, missing/legacy reads as true).
    /// PROPOSED actions only (the selection steers the next approval; an approved/
    /// executed action can no longer be unselected — <see cref="RequestConflictException"/>).
    /// One commit; no log event (selection is review state, not an audit decision);
    /// mirrors the cache + emits <c>request-updated</c> (kind <c>action_selected</c>).
    /// </summary>
    public async Task<RequestActionRecord> SetActionSelectedAsync(
        string taskType,
        string requestId,
        string actionId,
        bool selected,
        CancellationToken ct = default)
    {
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
                    "only proposed actions carry a selection");
            if (action.Removed)
                throw new RequestConflictException(
                    $"action '{actionId}' was removed — it carries no selection anymore");

            if (action.Selected == selected)
                return action; // idempotent — nothing to write

            var updated = action with { Selected = selected };
            // The action rewrite is the transition boundary (one commit).
            var written = await _store.WriteActionAsync(dataPath, updated,
                $"requests: select {record.Id}/{actionId}", commit: true, ct: ct);

            _logger.LogInformation("request {Id} action {Action} selected={Selected}",
                record.Id, actionId, selected);
            await MirrorActionsAsync(record, [written], ct);
            Publish("action_selected", record);
            return written;
        }
        catch
        {
            await AbortTransitionAsync("select-action", $"{requestId}/{actionId}");
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Wave 12 (Phase 6A): removes a PROPOSED action from the live set — the
    /// <c>removed:</c> frontmatter flag flips (the action-NN.md file STAYS as the
    /// audit record; no history rewrite, no renumbering). The removed action leaves
    /// the Actions tab, the approval subset and every live-action view.
    /// <c>action.removed</c> is logged (actor user); one commit; SSE kind
    /// <c>action_removed</c>. Removing after approval/execution → conflict.
    /// </summary>
    public async Task<RequestActionRecord> RemoveActionAsync(
        string taskType,
        string requestId,
        string actionId,
        CancellationToken ct = default)
    {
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
                    "only proposed actions can be removed");
            if (action.Removed)
                return action; // idempotent — already removed

            var updated = action with { Removed = true };
            var now = _clock();
            await _store.AppendLogEventAsync(dataPath,
                RequestLogEvent.ActionRemoved(now, actionId),
                commitMessage: string.Empty, commit: false, ct: ct);
            // The action rewrite is the transition boundary (one commit).
            var written = await _store.WriteActionAsync(dataPath, updated,
                $"requests: remove action {record.Id}/{actionId}", commit: true, ct: ct);

            _logger.LogInformation("request {Id} action {Action} removed from the live set",
                record.Id, actionId);
            await MirrorActionsAsync(record, [written], ct);
            Publish("action_removed", record);
            return written;
        }
        catch
        {
            await AbortTransitionAsync("remove-action", $"{requestId}/{actionId}");
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    // -- executor transitions (Phase 10D-1 — real execution, SPECS2 §7.3) -------------------------------

    /// <summary>
    /// Applies one execution leg under the transition gate. The executor ran the handler
    /// OUTSIDE the gate (side effects must not block user transitions; bounded backoff
    /// sleeps must not serialize the workflow); this is the gated half: it reloads the
    /// record + action FRESH and re-validates (pointer still in 03, action still
    /// approved, request still approved — an external change in between surfaces as a
    /// 409 conflict, never a clobber), writes the action file
    /// (<c>executed</c>/<c>failed</c> + executedAt + Result), appends the audit trail
    /// (<c>action.retry</c> lines + the terminal <c>action.executed</c>/<c>action.failed</c>),
    /// deletes the action pointer (its commit is the transition boundary — ONE commit per
    /// transition, §6.10) and FINALIZES the request when no approved action remains:
    /// all-executed → <c>completed</c>, ≥1 failed → <c>failed</c> (SPECS2 §7.3 — the data
    /// folder stays as the permanent audit record; <see cref="RetryFailedRequestAsync"/>
    /// re-creates the pointers for the manual retry). Mirrors the cache + emits
    /// <c>request-updated</c> (kind <c>action_executed</c>/<c>action_failed</c>, plus
    /// <c>completed</c>/<c>failed</c> on finalize).
    /// </summary>
    public async Task<RequestRecord> ApplyExecutionAsync(
        string taskType,
        string requestId,
        string actionId,
        ExecutionLegResult leg,
        CancellationToken ct = default,
        string? expectedActionHash = null,
        string? expectedDataPath = null,
        DateTimeOffset? resultAt = null)
    {
        taskType = TaskTypeNames.EnsureValid(taskType);
        if (!RequestIds.IsValid(requestId))
            throw new RequestConflictException($"'{requestId}' is not a valid request id");
        if (!TryActionNumber(actionId, out _))
            throw new RequestConflictException($"'{actionId}' is not a valid action id");

        await _gate.WaitAsync(ct);
        try
        {
            var (record, dataPath) = await LoadTransitionContextAsync(taskType, requestId, ct);
            if (record.Status != RequestStatus.Approved)
                throw RequestConflict(record, "apply execution for");

            // The action pointer must still sit in 03 — its location is the workflow
            // authority (§6.10): a parallel pass or a human may have moved/deleted it.
            var pointerName = ActionPointerNameFor(record.Id, actionId);
            var pointerTarget = await _store.ReadApprovedPointerTargetAsync(taskType, pointerName, ct);
            if (pointerTarget is null)
                throw new RequestConflictException(
                    $"action pointer '{pointerName}' is not in {RequestVaultStore.ApprovedFolder} — " +
                    "the action was already applied or moved (superseded)");
            if (pointerTarget != dataPath || (expectedDataPath is not null && expectedDataPath != pointerTarget))
                throw new RequestExecutionDataException($"approved pointer '{pointerName}' changed after the handler ran");

            var action = await _store.ReadActionAsync(dataPath, actionId, ct)
                ?? throw new RequestConflictException(
                    $"action '{actionId}' of request '{record.Id}' is missing — the data folder changed externally");
            if (action.Status != RequestActionStatus.Approved)
                throw new RequestConflictException(
                    $"action '{actionId}' is '{RequestVocabulary.ToWire(action.Status)}' — " +
                    "only approved actions may be applied (superseded)");
            if (expectedActionHash is not null && action.Hash != expectedActionHash)
                throw new RequestExecutionDataException($"approved action '{actionId}' changed after the handler ran");

            var now = resultAt ?? _clock();
            var applied = leg.Status == RequestActionStatus.Executed
                ? action with
                {
                    Status = RequestActionStatus.Executed,
                    ExecutedAt = now,
                    Result = leg.ResultText,
                }
                : action with
                {
                    Status = RequestActionStatus.Failed,
                    Result = leg.ResultText,
                };
            await _store.WriteExecutionActionAsync(dataPath, applied, ct);

            // Audit trail: the execution-time body-fallback events first (the injection
            // happened BEFORE the handler ran), then the transient attempts, then the
            // terminal event — all uncommitted; the pointer deletion below is the commit
            // boundary.
            foreach (var detail in leg.BodyResolvedDetails ?? [])
                await _store.AppendLogEventAsync(dataPath,
                    RequestLogEvent.BodyResolved(now, actionId, detail),
                    commitMessage: string.Empty, commit: false, ct: ct);

            for (var i = 0; i < leg.RetryDetails.Count; i++)
                await _store.AppendLogEventAsync(dataPath,
                    RequestLogEvent.ActionRetry(now, actionId, i + 1,
                        RequestExecutorService.MaxActionAttempts, leg.RetryDetails[i]),
                    commitMessage: string.Empty, commit: false, ct: ct);

            if (leg.Status == RequestActionStatus.Executed)
                await _store.AppendLogEventAsync(dataPath,
                    RequestLogEvent.ActionExecuted(now, actionId, leg.ResultText,
                        $"attempts={leg.RetryDetails.Count + 1}"),
                    commitMessage: string.Empty, commit: false, ct: ct);
            else
                await _store.AppendLogEventAsync(dataPath,
                    RequestLogEvent.ActionFailed(now, actionId, leg.ResultText,
                        leg.RetryDetails.Count + 1),
                    commitMessage: string.Empty, commit: false, ct: ct);

            return await FinishExecutionAsync(record, dataPath, applied, pointerName, now, recovering: false, ct);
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

    /// <summary>Replays only local bookkeeping for a terminal action whose pointer survived.</summary>
    internal async Task<RequestRecord?> RecoverTerminalActionAsync(
        string taskType, string requestId, string actionId, string expectedDataPath, CancellationToken ct)
    {
        var pointerName = ActionPointerNameFor(requestId, actionId);
        await _gate.WaitAsync(ct);
        try
        {
            var dataPath = await _store.ReadApprovedPointerTargetAsync(taskType, pointerName, ct);
            if (dataPath is null)
                return null; // another pass consumed it
            if (!string.Equals(dataPath, expectedDataPath, StringComparison.Ordinal))
                throw new RequestConflictException($"action pointer '{pointerName}' changed before recovery");

            var metadata = await _store.ReadDataFileAsync(dataPath, "metadata.json", ct);
            var record = metadata is null ? null : RequestMetadataFile.Parse(metadata, taskType, dataPath);
            if (record is null || record.Id != requestId || record.TaskType != taskType ||
                record.Status is not (RequestStatus.Approved or RequestStatus.Completed or RequestStatus.Failed))
                throw new RequestExecutionDataException($"terminal action pointer '{pointerName}' has missing or invalid metadata.json");

            var action = await _store.ReadActionAsync(dataPath, actionId, ct);
            if (action is null || !IsExecutionTerminal(action))
                throw new RequestConflictException($"action pointer '{pointerName}' no longer identifies a terminal action eligible for recovery");

            return await FinishExecutionAsync(record, dataPath, action, pointerName, _clock(), recovering: true, ct);
        }
        catch (Exception ex) when (ex is not RequestExecutionDataException)
        {
            await AbortTransitionAsync("recover-execution", requestId);
            throw;
        }
        finally { _gate.Release(); }
    }

    private async Task<RequestRecord> FinishExecutionAsync(
        RequestRecord record, string dataPath, RequestActionRecord action, string pointerName,
        DateTimeOffset now, bool recovering, CancellationToken ct)
    {
        var actions = await LoadActionsAsync(dataPath, ct);
        var finalizing = !actions.Any(a => a.Status == RequestActionStatus.Approved);
        var failedIds = actions.Where(a => a.Status == RequestActionStatus.Failed).Select(a => a.Id).ToArray();
        var finalStatus = failedIds.Length == 0 ? RequestStatus.Completed : RequestStatus.Failed;
        if (record.Status != RequestStatus.Approved && (!finalizing || record.Status != finalStatus))
            throw new RequestExecutionDataException($"request '{record.Id}' has terminal metadata.json inconsistent with its actions");

        if (recovering || finalizing)
        {
            var log = await _store.ReadLogAsync(dataPath, ct);
            foreach (var terminal in finalizing ? actions.Where(IsExecutionTerminal) : [action])
            {
                var eventName = terminal.Status == RequestActionStatus.Executed ? "action.executed" : "action.failed";
                if (CurrentExecutionLog(log, terminal.Id).Any(e => e.Event == eventName && e.Action == terminal.Id))
                    continue;

                // The durable action file is proof of its outcome. Don't invent retry
                // counts/timing that weren't durably recorded before the interruption.
                await _store.AppendLogEventAsync(dataPath,
                    new RequestLogEvent(terminal.ExecutedAt ?? now, RequestLogEvent.ActorExecutor,
                        eventName, Action: terminal.Id, Result: terminal.Result, Detail: "recovered from terminal action record"),
                    commitMessage: string.Empty, commit: false, ct: ct);
            }

            if (finalizing)
            {
                var finalEvent = finalStatus == RequestStatus.Failed
                    ? RequestLogEvent.RequestFailed(now, failedIds)
                    : RequestLogEvent.Completed(now);
                if (!CurrentExecutionLog(log, actionId: null).Any(e => e.Event == finalEvent.Event))
                    await _store.AppendLogEventAsync(dataPath, finalEvent, commitMessage: string.Empty, commit: false, ct: ct);
                if (record.Status == RequestStatus.Approved)
                    await UpdateStatusAsync(record, dataPath, finalStatus, commit: false, ct: ct);
            }
        }

        var updated = finalizing ? record with { Status = finalStatus } : record;
        await MirrorRequestAsync(updated, null, ct);
        await MirrorActionsAsync(updated, actions, ct);
        // Keep the pointer until audit, final metadata and cache are written. If any
        // of those writes fails, the next scan can repair them without calling a handler.
        await _store.DeletePointerAsync(record.TaskType, RequestStage.Approved, pointerName,
            $"requests: {(recovering ? "recover execution" : "execute")} {record.Id}/{action.Id}", ct: ct);
        Publish(action.Status == RequestActionStatus.Executed ? "action_executed" : "action_failed", updated);
        if (finalizing)
            Publish(updated.Status == RequestStatus.Failed ? "failed" : "completed", updated);
        return updated;
    }

    private static bool IsExecutionTerminal(RequestActionRecord action) =>
        action.Status is RequestActionStatus.Executed or RequestActionStatus.Failed;

    // A previous failed attempt cannot satisfy the audit requirement for the action
    // selected in a later manual retry. A retry of another action doesn't reset this one.
    private static IEnumerable<RequestLogEvent> CurrentExecutionLog(IReadOnlyList<RequestLogEvent> log, string? actionId) =>
        log.Reverse().TakeWhile(e => !((e.Event is "request.approved" or "request.retried") &&
            (actionId is null || e.Actions?.Contains(actionId, StringComparer.Ordinal) == true)));

    /// <summary>
    /// Books a pointer the executor could not PROCESS at all (corrupt/unreadable action
    /// file, contradicting state — NOT an action failure; SPECS2 §7.3: "a global
    /// _deadletter/ folder per workflow stage catches pointers that repeatedly fail
    /// processing"). The count of <c>action.processing_failed</c> events for this action
    /// IS the budget (the log is the counter — metadata.json stays verbatim, SPECS2
    /// §3.3): once <see cref="RequestExecutorService.DeadLetterAfter"/> occurrences have
    /// ACCUMULATED — CUMULATIVE, the count never resets (review 10D-m5) — the pointer
    /// moves into <c>03-ApprovedActions/_deadletter/</c>.
    /// A missing data folder (un-loggable — writing log.jsonl there would recreate a
    /// half-folder) quarantines IMMEDIATELY.
    /// </summary>
    /// <returns>True when the pointer is now in <c>_deadletter/</c>.</returns>
    public async Task<bool> RecordProcessingFailureAsync(
        string taskType,
        string requestId,
        string pointerFileName,
        string? dataPath,
        string? actionId,
        string detail,
        CancellationToken ct = default)
    {
        taskType = TaskTypeNames.EnsureValid(taskType);
        if (!RequestIds.IsValid(requestId))
            throw new RequestConflictException($"'{requestId}' is not a valid request id");
        // Defense-in-depth (review 10D-m4): the name steers the quarantine move's vault
        // paths — re-validate the canonical shape at this public boundary.
        if (!RequestVaultStore.IsCanonicalActionPointerFileName(pointerFileName))
            throw new RequestConflictException(
                $"'{pointerFileName}' is not a canonical action pointer file name " +
                $"(<requestId>-action-NN{RequestVaultStore.PointerExtension})");

        await _gate.WaitAsync(ct);
        try
        {
            // Un-loggable = no data folder to append to (gone entirely): quarantine
            // immediately — writing log.jsonl into a missing folder would recreate a
            // half-folder without its metadata.json.
            if (dataPath is null ||
                !Directory.Exists(Path.Combine(_store.RootPath,
                    dataPath.Replace('/', Path.DirectorySeparatorChar))))
            {
                await _store.MovePointerToDeadLetterAsync(taskType, pointerFileName,
                    $"requests: dead-letter {pointerFileName} (unprocessable — no data folder)", ct: ct);
                _logger.LogError(
                    "pointer '{Pointer}': unprocessable (no data folder) — moved to _deadletter immediately",
                    pointerFileName);
                return true;
            }

            var log = await _store.ReadLogAsync(dataPath, ct);
            var count = log.Count(e => e.Event == "action.processing_failed" &&
                (actionId is null || string.Equals(e.Action, actionId, StringComparison.Ordinal))) + 1;

            await _store.AppendLogEventAsync(dataPath,
                RequestLogEvent.ActionProcessingFailed(_clock(), actionId, count, detail),
                commitMessage: string.Empty, commit: false, ct: ct);

            if (count >= RequestExecutorService.DeadLetterAfter)
            {
                // The move's commit carries the processing-failed log line above.
                await _store.MovePointerToDeadLetterAsync(taskType, pointerFileName,
                    $"requests: dead-letter {pointerFileName} after {count} processing failures", ct: ct);
                _logger.LogError(
                    "pointer '{Pointer}': dead-lettered after {Count} processing failures — {Detail}",
                    pointerFileName, count, detail);
                return true;
            }

            // One commit per processing failure (proposer RecordFailureAsync
            // precedent — user-paced, rare).
            await _store.CommitAsync(
                $"requests: processing failed {requestId} ({count}/{RequestExecutorService.DeadLetterAfter})", ct: ct);
            _logger.LogWarning(
                "pointer '{Pointer}': processing failure {Count}/{DeadLetter} — {Detail}",
                pointerFileName, count, RequestExecutorService.DeadLetterAfter, detail);
            return false;
        }
        catch
        {
            await AbortTransitionAsync("deadletter", requestId);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Manual retry of a FAILED request (§6.10/SPECS2 §4 <c>failed → approved</c> —
    /// the 10D-2 ReviewApp seam): every failed action flips back to <c>approved</c>
    /// (executedAt/Result reset — the re-run writes them fresh), <c>request.retried</c>
    /// is logged, the request status returns to <c>approved</c>, and the action pointers
    /// are RE-CREATED in <c>03-ApprovedActions</c> (the terminal transition deleted
    /// them) — ONE commit. The executor picks the pointers up on its next scan;
    /// <see cref="RequestExecutorService.ExecuteRequestAsync"/> runs them on demand.
    /// </summary>
    public async Task<RequestRecord> RetryFailedRequestAsync(
        string taskType,
        string requestId,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var (record, dataPath) = await LoadTransitionContextAsync(taskType, requestId, ct);
            EnsureStatus(record, RequestStatus.Failed, "retry");

            var existing = await LoadActionsAsync(dataPath, ct);
            var failed = existing.Where(a => a.Status == RequestActionStatus.Failed).ToList();
            if (failed.Count == 0)
                throw new RequestConflictException(
                    $"request '{requestId}' has no failed actions to retry");

            var now = _clock();
            foreach (var action in failed)
                await _store.WriteActionAsync(dataPath,
                    action with
                    {
                        Status = RequestActionStatus.Approved,
                        ApprovedAt = now,
                        ExecutedAt = null,
                        Result = null,
                    },
                    commitMessage: string.Empty, commit: false, ct: ct);

            await _store.AppendLogEventAsync(dataPath,
                RequestLogEvent.Retried(now, failed.Select(a => a.Id).ToList()),
                commitMessage: string.Empty, commit: false, ct: ct);
            await UpdateStatusAsync(record, dataPath, RequestStatus.Approved,
                commit: false, ct: ct);

            // Re-create the action pointers (the terminal transition deleted them) —
            // then ONE commit boundary (there is no pointer deletion to ride on).
            foreach (var action in failed)
                await _store.WritePointerAsync(record.TaskType, RequestStage.Approved,
                    ActionPointerNameFor(record.Id, action.Id), dataPath, ct);
            await _store.CommitAsync($"requests: retry {record.Id} ({failed.Count} action(s))", ct: ct);

            var updated = record with { Status = RequestStatus.Approved };
            _logger.LogInformation(
                "request {Id} retried ({Actions} failed actions re-queued for execution)",
                record.Id, failed.Count);
            await MirrorRequestAsync(updated, null, ct);
            // Re-read AFTER the flips — the pre-transition list carries stale statuses.
            await MirrorActionsAsync(updated, await LoadActionsAsync(dataPath, ct), ct);
            Publish("retried", updated);
            return updated;
        }
        catch
        {
            await AbortTransitionAsync("retry", requestId);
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
            row = ToRow(found, null); // transitions never re-mirror the body (COALESCE keeps it)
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
                $"request '{record.Id}' cannot be {PastTense(operation)} from status " +
                $"'{RequestVocabulary.ToWire(record.Status)}' (expected '{RequestVocabulary.ToWire(expected)}')");
    }

    /// <summary>
    /// B1 (Wave-7a fixes): proper past-tense verbs in the 409/400 messages — the old
    /// <c>{operation}ed</c> suffix produced "proposeed"/"approoved"/"retryed".
    /// </summary>
    private static string PastTense(string operation) => operation switch
    {
        "propose" => "proposed",
        "approve" => "approved",
        "retry" => "retried",
        "reject" => "rejected",
        "refine" => "refined",
        "execute" => "executed",
        _ => operation + "ped",
    };

    private static RequestConflictException RequestConflict(RequestRecord record, string operation) =>
        new($"request '{record.Id}' cannot be {operation}d from status " +
            $"'{RequestVocabulary.ToWire(record.Status)}'");

    private static string ActionPointerName(RequestRecord record, RequestActionRecord action) =>
        ActionPointerNameFor(record.Id, action.Id);

    /// <summary>
    /// The action pointer file name in 03-ApprovedActions for an id pair:
    /// <c>&lt;requestId&gt;-action-NN.ptr</c> (the .ptr extension is load-bearing —
    /// FindPointerAsync, the id-allocation scan and the cache rebuild only see *.ptr
    /// files). The action id may come from a frontmatter-EDITED action-NN.md (the vault
    /// is user-accessible) — never <c>int.Parse</c> an unvalidated id (review 10B-MINOR-5:
    /// a FormatException/ArgumentOutOfRangeException there would surface as a 500 in
    /// approve/execute). An invalid id is a corrupt vault record → 409-shaped conflict.
    /// </summary>
    private static string ActionPointerNameFor(string requestId, string actionId)
    {
        if (!TryActionNumber(actionId, out var number))
            throw new RequestConflictException(
                $"action '{actionId}' has no valid action-NN id — " +
                "the action file's frontmatter is corrupt or externally edited; fix it in the vault");
        return requestId +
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
        var full = Path.Combine(_store.RootPath, dataPath.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(full))
            return actions;
        var actionIds = Directory.EnumerateFiles(full, "action-*.md")
            .Select(Path.GetFileNameWithoutExtension)
            .OfType<string>()
            .Where(RequestActionFile.IsCanonicalActionId)
            .Order(StringComparer.Ordinal);
        foreach (var actionId in actionIds)
        {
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

    private static RequestRow ToRow(RequestRecord record, string? body) => new(
        record.Id, record.TaskType, record.DataPath, record.ExternalId,
        RequestVocabulary.ToWire(record.Status), record.Priority, record.Subject,
        record.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        record.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        record.Source.Reference,
        body,
        record.Source.Kind,
        record.TodoDue,
        record.TodoDone,
        record.TodoProject,
        record.TodoAttachmentKind,
        record.TodoAttachmentMimeType,
        record.TodoAttachmentSizeBytes,
        record.TodoAttachmentName);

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

            try
            {
                var dataPath = Path.GetRelativePath(_store.RootPath, candidate).Replace(Path.DirectorySeparatorChar, '/');
                // Skip malformed folder paths rather than feeding them to the store's guard.
                if (!RequestVaultStore.IsCanonicalDataPath(dataPath))
                    continue;
                var metadata = await _store.ReadDataFileAsync(dataPath, "metadata.json", ct);
                var record = metadata is null ? null : RequestMetadataFile.Parse(metadata, taskType, dataPath);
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
    private async Task MirrorRequestAsync(RequestRecord record, string? body, CancellationToken ct)
    {
        try
        {
            await _repository.UpsertAsync(ToRow(record, body), ct);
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
                    action.Result,
                    // Wave 5a: the chat-confirm binding (payload conversationId key).
                    RequestActionPayload.TryGetContextValue(action.Payload, "conversationId", out var convId)
                        ? convId
                        : null,
                    // Wave 12 (v12): the persisted review fields ride the mirror.
                    action.Selected, action.Removed), ct);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "cache mirror failed for actions of request {Id} — vault stays authoritative", record.Id);
        }
    }

    private void Publish(string kind, RequestRecord record)
    {
        var payload = new RequestUpdatedPayload(kind, record.Id, record.TaskType);
        _events.Publish(new ServerEvent("request-updated", payload, DateTimeOffset.UtcNow));
        try
        {
            Updated?.Invoke(payload);
        }
        catch (Exception ex)
        {
            // An observer must never break a committed transition (the durable write +
            // the SSE publish above already happened).
            _logger.LogWarning(ex,
                "request-updated observer failed for '{Kind}' {Id} — the transition is already committed",
                kind, record.Id);
        }

        // §6.1 Wave 3a + Wave 12 (review m4): ReviewApp transitions are user
        // interactions — see <see cref="IsUserDrivenInteractionKind"/>. LogAsync
        // never throws and never blocks (bounded queue).
        if (_interaction is not null && IsUserDrivenInteractionKind(kind))
            _ = _interaction.LogAsync(WorklogEntryRecord.KindInteraction,
                $"request {kind}: {record.TaskType} {record.Id}");
    }

    /// <summary>
    /// §6.1 Wave 3a + Wave 12 (review m4): the user-driven request kinds that are
    /// logged as worklog interactions. The Wave-12 structural review decisions
    /// (attach / remove / selection toggle) join the original four (approve /
    /// reject / refine / retry — the retry is a manual ReviewApp action too).
    /// Executor-driven kinds (created / proposed / completed / failed via the
    /// proposer / executor loops) are deliberately NOT logged — they are machine
    /// transitions (Wave-3a report).
    /// </summary>
    internal static bool IsUserDrivenInteractionKind(string kind) =>
        kind is "approved" or "rejected" or "action_refined" or "retried"
               or "action_added" or "action_removed" or "action_selected";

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
}
