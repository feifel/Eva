using System.Globalization;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Todos;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// Wave 5a one-shot migration (SPECS.md §16): todos ARE <c>ToDo</c> requests — every
/// durable <c>todos/&lt;date&gt;-&lt;slug&gt;-&lt;shortid&gt;.md</c> record becomes a
/// <c>ToDo</c> request in the pipeline and LEAVES <c>todos/</c> FOR GOOD (consumption
/// semantics — the same discipline as
/// <see cref="LegacyProposalMigrationService"/>).
///
/// <para><b>Mapping (per todo):</b> title → subject, body → request.md, due/project →
/// the <c>todo</c> metadata extension (<c>todo.due</c>/<c>todo.project</c>), status
/// done → <c>todo.done = true</c> (the todo status is the user-verification flag,
/// ORTHOGONAL to the request lifecycle — §16), source → <c>source.kind</c>, attachment
/// METADATA → the <c>todo</c> extension (the bytes never rode the todo file — §6.1).
/// PENDING <c>actions:</c> frontmatter entries become proposed actions of the new
/// request (context JSON → flat-YAML payload, <c>conversationId</c> carried); executed/
/// failed/rejected history stays in the vault's git history (the durable file is
/// deleted — git remembers). The original created date rides <c>CreateRequestInput
/// .CreatedAt</c> so the request id keeps the todo's day (the born-proposed path
/// allocates the migration-day id — documented deviation).</para>
///
/// <para><b>Idempotence / crash safety:</b> the marker <c>requests.todoMigration.v1</c>
/// (cache settings) is the fast path and is set LAST — a crash mid-migration leaves it
/// unset and the next startup retries. Per-todo isolation: a failing todo never blocks
/// the others; the marker is set ONLY when every todo ran through AND no <c>todos/</c>
/// file remains. Re-run after marker loss = no-op (the records already left
/// <c>todos/</c>); the per-record sourceRef existence check closes the crash window
/// where the request committed but the file deletion did not.</para>
/// </summary>
public sealed class TodoMigrationService
{
    /// <summary>The completion marker (cache <c>settings</c> key).</summary>
    public const string MarkerKey = "requests.todoMigration.v1";

    /// <summary>The provenance prefix on migrated records (source.reference AND
    /// externalId) — also the re-run dedupe key.</summary>
    public const string ProvenancePrefix = "todo-legacy:";

    private readonly SettingsRepository _settings;
    private readonly VaultStore _vault;
    private readonly TodoVaultService _todoVault;
    private readonly TodoRepository _todoRepository;
    private readonly RequestPipelineService _requests;
    private readonly RequestRepository _requestRepository;
    private readonly TodoProposalService _proposals;
    private readonly ILogger<TodoMigrationService> _logger;

    public TodoMigrationService(
        SettingsRepository settings,
        VaultStore vault,
        TodoVaultService todoVault,
        TodoRepository todoRepository,
        RequestPipelineService requests,
        RequestRepository requestRepository,
        TodoProposalService proposals,
        ILogger<TodoMigrationService>? logger = null)
    {
        _settings = settings;
        _vault = vault;
        _todoVault = todoVault;
        _todoRepository = todoRepository;
        _requests = requests;
        _requestRepository = requestRepository;
        _proposals = proposals;
        _logger = logger ?? NullLogger<TodoMigrationService>.Instance;
    }

    /// <summary>True when the migration marker is present (the fast path).</summary>
    public async Task<bool> IsCompletedAsync(CancellationToken ct = default) =>
        await _settings.GetAsync(MarkerKey, ct) is not null;

    /// <summary>
    /// Migrates every durable todo into a <c>ToDo</c> request (idempotent — see the
    /// class doc). Non-fatal by contract — the caller (startup) logs and continues.
    /// </summary>
    /// <returns>The number of migrated todos and whether the full pass succeeded
    /// (marker set only when true).</returns>
    public async Task<(int Migrated, bool AllSucceeded)> MigrateAsync(CancellationToken ct = default)
    {
        if (await IsCompletedAsync(ct))
        {
            _logger.LogDebug("todo migration already completed — skipping");
            return (0, true);
        }

        var migrated = 0;
        var allSucceeded = true;

        // Cache-driven enumeration: the startup reconcile rebuilds the mirror from the
        // vault BEFORE this runs, so cache rows ⊇ vault files. (Any leftover file is
        // caught by the final directory check below — the marker then stays unset.)
        IReadOnlyList<TodoRow> rows;
        try
        {
            rows = await _todoRepository.GetAllAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "todo migration: cache enumeration failed — retry on next startup");
            return (0, false);
        }

        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await MigrateOneAsync(row, ct))
                    migrated++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                allSucceeded = false;
                _logger.LogWarning(ex,
                    "todo migration FAILED for todo {Id} — it stays in todos/, a later run retries",
                    row.Id);
            }
        }

        // Final consumption check: no durable todo file may remain when the marker is
        // set (a leftover file — or an unreadable folder — means the pass did not run
        // through; the marker stays unset and the next startup retries).
        var leftover = ListVaultFiles();
        if (leftover is null)
        {
            allSucceeded = false;
            _logger.LogWarning(
                "todo migration: the todos/ folder could not be enumerated after the pass — marker NOT set, retry on next startup");
            return (migrated, false);
        }
        if (leftover.Count > 0)
        {
            allSucceeded = false;
            // M1: the FILENAMES (not just the count) — a leftover the reconcile never
            // indexed blocks the marker forever, and a bare count sends the operator
            // hunting without a lead. Bounded so one pathological folder cannot
            // produce an unbounded log line.
            _logger.LogWarning(
                "todo migration: {Count} todos/ file(s) remain after the pass — marker NOT set, retry on next startup: {Files}",
                leftover.Count,
                string.Join(", ", leftover.Take(100)) +
                (leftover.Count > 100 ? ", … (+more)" : string.Empty));
            return (migrated, false);
        }

        if (!allSucceeded)
        {
            _logger.LogWarning(
                "todo migration INCOMPLETE ({Migrated} migrated) — marker NOT set, the next startup retries",
                migrated);
            return (migrated, false);
        }

        // The todos/ folder itself is user data that is now EMPTY — remove it when
        // possible (git does not track empty directories; best effort, never fatal).
        try
        {
            var dir = Path.Combine(_vault.RootPath, "todos");
            if (Directory.Exists(dir) &&
                Directory.GetDirectories(dir).Length == 0)
                Directory.Delete(dir, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "todo migration: the now-empty todos/ folder could not be removed");
        }

        await _settings.UpsertAsync(
            MarkerKey,
            DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ct);

        _logger.LogInformation(
            "todo migration completed ({Migrated} todos → ToDo requests) — todos/ dissolved into the request pipeline",
            migrated);
        return (migrated, true);
    }

    // -- one todo ------------------------------------------------------------------------------

    private async Task<bool> MigrateOneAsync(TodoRow row, CancellationToken ct)
    {
        var found = await _todoVault.FindInVaultAsync(row.Id, ct);
        if (found is null)
        {
            // Cache-only row (the durable file is already gone — a previous pass
            // consumed it). Drop the stale mirror row: consumption, no request.
            await _todoRepository.DeleteAsync(row.Id, ct);
            return false;
        }

        var (todo, relativePath) = found.Value;

        // Crash-window idempotence: the request may already exist from an interrupted
        // earlier pass (sourceRef = the provenance reference). Skip creation, consume.
        var provenance = ProvenancePrefix + todo.Id;
        if (!await _requestRepository.ExistsBySourceRefAsync(TaskTypeNames.TodoTaskType, provenance, ct))
        {
            var actions = BuildActions(todo);
            var input = new CreateRequestInput(
                TaskType: TaskTypeNames.TodoTaskType,
                Subject: todo.Title,
                Body: todo.Body,
                Priority: null,
                ExternalId: provenance,
                Participants: null,
                Source: new RequestSource(TodoVocabulary.ToWire(todo.Source), provenance, null),
                CreatedAt: todo.CreatedAt, // the request id keeps the todo's day
                TodoDue: todo.Due,
                TodoDone: todo.Status == TodoStatus.Done,
                TodoProject: todo.Project,
                TodoAttachmentKind: todo.Attachment?.Kind,
                TodoAttachmentMimeType: todo.Attachment?.MimeType,
                TodoAttachmentSizeBytes: todo.Attachment?.SizeBytes,
                TodoAttachmentName: todo.Attachment?.Name);

            if (actions.Count > 0)
                await _requests.CreateWithProposalAsync(input, actions, model: "legacy-migration", ct: ct);
            else
            {
                // §5.5's ≥1-proposal guarantee is UNIVERSAL (MINOR-2, CR f3bf529): the
                // proposer scan skips ToDo requests (the inline pass owns their proposals
                // — see RequestProposerService.ScanAsync), so an action-less migrated todo
                // would otherwise sit in 01-Requests forever without a suggestion. Run the
                // SAME inline pass the live creation paths run. It is best-effort BY
                // CONTRACT (vault-write failures are caught inside → 0 proposals, it never
                // throws), so it cannot wedge the migration — but a hard failure must not
                // leave the guarantee broken either: do NOT consume the file, the leftover
                // check keeps the marker unset and the NEXT startup retries via the
                // skip-path heal below (the request exists → the inline pass re-runs).
                var created = await _requests.CreateAsync(input, ct, RequestLogEvent.ActorUser);
                var proposals = await _proposals.EnsureProposalsAsync(created.Id, ct);
                if (proposals == 0)
                {
                    _logger.LogWarning(
                        "todo migration: todo {Id} migrated but the inline proposal pass hard-failed " +
                        "(0 proposals) — the todos/ file stays, the next startup retries the proposal",
                        todo.Id);
                    return false;
                }
            }
        }
        else
        {
            // Recovery seam (MINOR-2 hard-failure path): the request already exists but
            // may still be REQUESTED and action-less — the previous pass committed the
            // create while the inline proposal pass never ran (crash, or the hard-fail
            // above). Re-run the inline pass; the proposer scan will NEVER do it (it
            // skips ToDo requests), so this heal is the only auto-recovery. The status
            // transition is the ground truth: still 'requested' after the heal → don't
            // consume, retry on the next startup.
            var existing = (await _requestRepository.QueryAsync(
                TaskTypeNames.TodoTaskType, null, provenance, 0, 1, ct)).FirstOrDefault();
            if (existing is not null && existing.Status == "requested")
            {
                await _proposals.EnsureProposalsAsync(existing.Id, ct);
                var healed = (await _requestRepository.QueryAsync(
                    TaskTypeNames.TodoTaskType, null, provenance, 0, 1, ct)).FirstOrDefault();
                if (healed is null || healed.Status != "proposed")
                {
                    _logger.LogWarning(
                        "todo migration: todo {Id}'s request is still 'requested' after the " +
                        "proposal heal — the todos/ file stays, the next startup retries",
                        todo.Id);
                    return false;
                }
            }
        }

        // CONSUMPTION: the durable file leaves todos/ for good (vault-first delete +
        // commit + cache-row cleanup inside TodoVaultService.DeleteAsync).
        await _todoVault.DeleteAsync(relativePath, todo.Id, ct);
        _logger.LogInformation(
            "todo {TodoId} migrated to a ToDo request (sourceRef {Provenance})", todo.Id, provenance);
        return true;
    }

    /// <summary>
    /// PENDING legacy actions become proposed actions of the new request (the
    /// executed/failed/rejected history stays in the vault's git history — the durable
    /// file is consumed). The legacy context JSON rides into the flat-YAML payload;
    /// <c>conversationId</c> is carried so a chat-bound proposal survives.
    /// M2: pending actions past <see cref="RequestLimits.MaxActions"/> are NOT
    /// migrated silently — the count is logged (the file is consumed either way; the
    /// git history is the only trace of what was dropped).
    /// </summary>
    private IReadOnlyList<ProposeActionInput> BuildActions(TodoRecord todo)
    {
        var actions = new List<ProposeActionInput>();
        var dropped = 0;
        foreach (var action in todo.Actions)
        {
            if (action.Status != TodoActionStatus.Pending)
                continue;
            if (actions.Count >= RequestLimits.MaxActions)
            {
                dropped++; // count EVERY overflow — the old `break` hid the rest
                continue;
            }

            var values = new List<KeyValuePair<string, string?>>();
            foreach (var pair in TodoActionContext.Parse(action.Context))
                values.Add(new KeyValuePair<string, string?>(pair.Key, pair.Value));
            if (!string.IsNullOrWhiteSpace(action.ConversationId))
                values.Add(new KeyValuePair<string, string?>("conversationId", action.ConversationId));

            actions.Add(new ProposeActionInput(
                action.HandlerId,
                action.Title,
                RequestActionPayload.Build(values)));
        }

        if (dropped > 0)
            _logger.LogWarning(
                "todo migration: todo {Id} carries {Dropped} pending action(s) beyond the per-request " +
                "cap ({Max}) — they were NOT migrated (the todo file is consumed; git history remembers)",
                todo.Id, dropped, RequestLimits.MaxActions);

        return actions;
    }

    /// <summary>
    /// The durable <c>todos/*.md</c> files that remain (empty list = the folder is
    /// gone or empty; <c>null</c> = the folder could not be ENUMERATED — the caller
    /// treats "unknown" as blocking). M1: BOTH IOException AND
    /// UnauthorizedAccessException are caught — a locked or permission-restricted
    /// folder must not crash the startup migration (it escapes as an unhandled
    /// exception otherwise).
    /// </summary>
    private List<string>? ListVaultFiles()
    {
        try
        {
            var dir = Path.Combine(_vault.RootPath, "todos");
            return Directory.Exists(dir)
                ? Directory.GetFiles(dir, "*.md", SearchOption.AllDirectories).ToList()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // unreadable — the caller treats a null list as "unknown/blocking"
        }
    }
}