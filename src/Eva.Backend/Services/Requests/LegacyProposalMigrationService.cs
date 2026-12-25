using System.Globalization;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Todos;
using Eva.Backend.Services.Voice;
using Eva.Backend.Services.Wiki;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// Freeze seam for the legacy proposal writers (Phase 10D-2a): once the one-time
/// migration into the request pipeline has completed, the two producer-only writers
/// (<see cref="VoiceTodoProposalService.AppendProposalsAsync"/> and
/// <see cref="WikiService.AddInboxProposalAsync"/>) stop writing legacy records —
/// warn + no-op, never an exception (the writers sit on background paths that must
/// not crash). Optional constructor dependency — null = never frozen (tests, rigs).
/// </summary>
public interface ILegacyProposalFreeze
{
    /// <summary>True when the legacy proposal stores are frozen (migration done).</summary>
    Task<bool> IsLegacyWritesFrozenAsync(CancellationToken ct = default);
}

/// <summary>
/// The one-time migration of the PENDING legacy proposals into the request pipeline
/// (Phase 10D-2a, §6.10 "immediate replacement" — the user decision of 2026-12-24).
/// Runs at startup (after the cache rebuild, before the first producer tick can land
/// a new legacy record — the extraction tick is interval-paced, the migration is
/// startup-paced) and is NON-FATAL: a failure leaves the stores unfrozen and the
/// next startup retries.
///
/// <para><b>Marker:</b> <c>requests.legacyMigration.v1</c> in the cache <c>settings</c>
/// table (the <c>wiki_embeddings_identity</c> precedent — settings survive cache
/// rebuilds). The marker is a FAST PATH only: the TRUE idempotence comes from the
/// CONSUMPTION semantics — migrated records leave the legacy stores for good, so a
/// re-run with a lost marker (cache wipe) migrates NOTHING new: every step is keyed
/// on consumption (the voice skip-branch re-checks reference coverage, so a crash
/// between create and consume is REPAIRED by the next run — review M1/M2).
/// Documented edge: a vault rollback with an intact cache skips the re-migration
/// (accepted by design — the migration is startup-orchestrated, not user-triggered).</para>
///
/// <para><b>Consumption (per store):</b></para>
/// <list type="bullet">
///   <item><b>Voice</b> — pending entries of <c>voice/proposals.json</c> become
///     <c>Voice</c> requests (action <c>todo.create</c>, source.reference = the first
///     transcript id); the migrated entries are REMOVED from the durable file
///     (accepted/rejected history stays) + their cache rows deleted. Re-run
///     idempotence: the dedupe window (normalized titles vs existing Voice request
///     subjects) plus the reference check in the skip-branch — a record whose title
///     collides is still CONSUMED when a Voice request exists for its reference
///     (review M1), so no record is ever orphaned by a create/consume crash.</item>
///   <item><b>Wiki</b> — every <c>wiki/inbox/*.md</c> (the inbox is pending by
///     lifecycle) becomes a <c>WikiDraft</c> request (action <c>wiki.create_entry</c>,
///     source.reference = the proposal id); the durable file is deleted (committed)
///     + the cache row. Re-run idempotence: sourceRef existence check guards ONLY the
///     creation — consumption is retried even when creation is skipped (review M2),
///     so a create/consume crash can never leave the inbox file behind.</item>
///   <item><b>Todos</b> — PENDING <c>actions:</c> frontmatter entries become
///     <c>TodoFollowUp</c> requests (one per todo, source.reference = the todo id,
///     request.md = the todo's title/body); the pending actions are STRIPPED from the
///     durable file (RMW, committed — executed/failed/rejected history stays) + the
///     cache mirror syncs with it. Re-run idempotence: sourceRef existence check
///     (consumption retries even when creation is skipped).</item>
/// </list>
///
/// <para>The legacy READ paths (endpoints, UI bands) keep working until the 10D-2b UI
/// switch-over; only the WRITE paths freeze (the two producer writers above — the todo
/// producer freeze is structural: <see cref="Todos.TodoProposalService.EnsureProposalsAsync"/>
/// is re-pointed at the pipeline, while the shared <c>AddActionAsync</c> seam stays
/// alive for the manual action API and the handlers).</para>
/// </summary>
public sealed class LegacyProposalMigrationService : ILegacyProposalFreeze
{
    /// <summary>The completion marker (cache <c>settings</c> key).</summary>
    public const string MarkerKey = "requests.legacyMigration.v1";

    /// <summary>Provenance recorded on migrated proposals (proposal.md model line).</summary>
    public const string MigrationModel = "legacy-migration";

    private readonly SettingsRepository _settings;
    private readonly RequestPipelineService _requests;
    private readonly RequestRepository _requestRepository;
    private readonly VoiceTodoProposalService _voiceProposals;
    private readonly WikiService _wiki;
    private readonly WikiVaultService _wikiVault;
    private readonly WikiRepository _wikiRepository;
    private readonly TodoVaultService _todoVault;
    private readonly TodoRepository _todoRepository;
    private readonly ILogger<LegacyProposalMigrationService> _logger;

    public LegacyProposalMigrationService(
        SettingsRepository settings,
        RequestPipelineService requests,
        RequestRepository requestRepository,
        VoiceTodoProposalService voiceProposals,
        WikiService wiki,
        WikiVaultService wikiVault,
        WikiRepository wikiRepository,
        TodoVaultService todoVault,
        TodoRepository todoRepository,
        ILogger<LegacyProposalMigrationService>? logger = null)
    {
        _settings = settings;
        _requests = requests;
        _requestRepository = requestRepository;
        _voiceProposals = voiceProposals;
        _wiki = wiki;
        _wikiVault = wikiVault;
        _wikiRepository = wikiRepository;
        _todoVault = todoVault;
        _todoRepository = todoRepository;
        _logger = logger ?? NullLogger<LegacyProposalMigrationService>.Instance;
    }

    /// <summary>True when the migration marker is present (the fast path).</summary>
    public async Task<bool> IsCompletedAsync(CancellationToken ct = default) =>
        await _settings.GetAsync(MarkerKey, ct) is not null;

    /// <inheritdoc/>
    public Task<bool> IsLegacyWritesFrozenAsync(CancellationToken ct = default) =>
        IsCompletedAsync(ct);

    /// <summary>
    /// Migrates the pending legacy proposals (idempotent — see the class doc). The
    /// marker is set LAST: a crash mid-migration leaves the stores unfrozen and the
    /// next startup retries (consumption makes every step re-runnable). Non-fatal by
    /// contract — the caller (startup reconcile) logs and continues.
    /// <para><b>Per-store isolation (review m3):</b> each store pass runs in its own
    /// try/catch — a failing store never blocks the others (every store is
    /// independently re-runnable through consumption). The marker is set ONLY when
    /// all three stores ran through; a failing store leaves it unset so the next
    /// startup retries (the failing store's records stay pending until then).</para>
    /// </summary>
    /// <returns>(voice, wiki, todo) — the number of migrated records per store.</returns>
    public async Task<(int Voice, int Wiki, int Todos)> MigratePendingAsync(CancellationToken ct = default)
    {
        if (await IsCompletedAsync(ct))
        {
            _logger.LogDebug("legacy proposal migration already completed — skipping");
            return (0, 0, 0);
        }

        var voice = 0;
        var wiki = 0;
        var todos = 0;
        var allSucceeded = true;

        try
        {
            voice = await MigrateVoiceProposalsAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            allSucceeded = false;
            _logger.LogWarning(ex,
                "voice proposal migration FAILED — its records stay pending, a later run retries");
        }

        try
        {
            wiki = await MigrateWikiInboxAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            allSucceeded = false;
            _logger.LogWarning(ex,
                "wiki inbox migration FAILED — its records stay pending, a later run retries");
        }

        try
        {
            todos = await MigrateTodoActionsAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            allSucceeded = false;
            _logger.LogWarning(ex,
                "todo action migration FAILED — its records stay pending, a later run retries");
        }

        if (!allSucceeded)
        {
            // The marker is NOT set — at least one store did not run through, so the
            // writers must stay unfrozen and the next startup retries (consumption
            // makes the retry safe for the stores that DID succeed).
            _logger.LogWarning(
                "legacy proposal migration INCOMPLETE (voice: {Voice}, wiki inbox: {Wiki}, " +
                "todo actions: {Todos}) — marker NOT set, the next startup retries",
                voice, wiki, todos);
            return (voice, wiki, todos);
        }

        await _settings.UpsertAsync(
            MarkerKey,
            DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ct);

        _logger.LogInformation(
            "legacy proposal migration completed (voice: {Voice}, wiki inbox: {Wiki}, todo actions: {Todos}) — legacy writers frozen",
            voice, wiki, todos);
        return (voice, wiki, todos);
    }

    // -- voice ---------------------------------------------------------------------------

    private async Task<int> MigrateVoiceProposalsAsync(CancellationToken ct)
    {
        var pending = await _voiceProposals.ReadPendingProposalsForMigrationAsync(ct);
        if (pending.Count == 0)
            return 0;

        // The live extraction dedupe window — titles already covered by an existing
        // Voice request are skipped (crash-window idempotence: a re-run after a
        // partial migration must not duplicate a request).
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var subject in await _requestRepository.QueryRecentSubjectsAsync(
                     "Voice", VoiceTodoProposalService.DedupeProposalLimit, ct: ct))
            seen.Add(VoiceTodoProposalService.NormalizeTitle(subject));

        var migrated = new List<string>();
        var created = 0;
        foreach (var proposal in pending)
        {
            // The reference is built IDENTICALLY to the create branch below (first
            // transcript id, else the proposal id) — the skip check needs it.
            var reference = proposal.TranscriptIds.Count > 0 ? proposal.TranscriptIds[0] : proposal.Id;

            if (!seen.Add(VoiceTodoProposalService.NormalizeTitle(proposal.Title)))
            {
                // Review M1 (Phase 10D-2a): a title collision has TWO possible causes —
                // (1) THIS record was already migrated but not consumed (crash between
                //     creation and consumption: the re-run sees the created request's
                //     subject in the dedupe window), or (2) a pure title collision with
                //     another record/request that does NOT cover this reference.
                // The reference check tells them apart: a Voice request EXISTS for this
                // reference → the record is covered → CONSUME it (otherwise it would stay
                // orphaned in the legacy store forever, double-executable through the
                // accept endpoint). No request for this reference → leave it pending
                // (the dedupe protection — creating would duplicate the other request).
                if (await _requestRepository.ExistsBySourceRefAsync("Voice", reference, ct))
                {
                    _logger.LogDebug(
                        "voice proposal '{Title}' is already covered by a Voice request " +
                        "(ref {Ref}) — consumed", proposal.Title, reference);
                    migrated.Add(proposal.Id);
                }
                else
                {
                    _logger.LogDebug(
                        "voice proposal '{Title}' collides with an existing Voice request " +
                        "subject (ref {Ref} uncovered) — left pending", proposal.Title, reference);
                }
                continue;
            }

            var body = VoiceTodoProposalService.BuildTodoBody(proposal);
            var payload = RequestActionPayload.Build(
            [
                new KeyValuePair<string, string?>("title", proposal.Title),
                new KeyValuePair<string, string?>("body", body),
                new KeyValuePair<string, string?>("due", proposal.Due),
            ]);

            try
            {
                await _requests.CreateWithProposalAsync(
                    new CreateRequestInput(
                        TaskType: "Voice",
                        Subject: proposal.Title,
                        Body: body,
                        Priority: null,
                        ExternalId: "voice:" + reference,
                        Participants: null,
                        Source: new RequestSource("voice", reference, null)),
                    [new ProposeActionInput(ActionHandlerIds.TodoCreate, proposal.Title, payload)],
                    model: MigrationModel,
                    ct: ct);
                migrated.Add(proposal.Id);
                created++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Non-fatal per proposal: it stays pending in the legacy file for a
                // later run (the marker is only set when the whole pass completes).
                _logger.LogWarning(ex,
                    "voice proposal {Id} could not be migrated — stays pending for a later run", proposal.Id);
            }
        }

        if (migrated.Count > 0)
            await _voiceProposals.ConsumeMigratedProposalsAsync(migrated, ct);
        return created;
    }

    // -- wiki inbox ------------------------------------------------------------------------

    private async Task<int> MigrateWikiInboxAsync(CancellationToken ct)
    {
        var proposals = await _wiki.ListInboxAsync(ct);
        if (proposals.Count == 0)
            return 0;

        var migrated = 0;
        foreach (var lean in proposals)
        {
            // FULL data (body + tags): the cache row carries no body (the Phase-6
            // list surface stays cheap — GetInboxWithBodyAsync re-reads the file).
            var proposal = await _wiki.GetInboxWithBodyAsync(lean.Id, ct) ?? lean;

            // Idempotence (review M2): source.reference = the proposal id — the
            // existence check guards ONLY the creation. Consumption runs REGARDLESS:
            // a crash between creation and consumption would otherwise leave the
            // inbox file in the vault forever (double-approvable through the inbox
            // approve endpoint). Same pattern as the todo store below — consumption
            // retries even when creation is skipped.
            if (await _requestRepository.ExistsBySourceRefAsync("WikiDraft", proposal.Id, ct))
            {
                _logger.LogDebug(
                    "wiki inbox proposal {Id} already migrated — creation skipped, consumption retried",
                    proposal.Id);
            }
            else
            {
                var payload = RequestActionPayload.Build(
                [
                    new KeyValuePair<string, string?>("title", proposal.Title),
                    new KeyValuePair<string, string?>("body", proposal.Body),
                    new KeyValuePair<string, string?>("tags",
                        proposal.Tags.Count > 0 ? string.Join(",", proposal.Tags) : null),
                    new KeyValuePair<string, string?>("source_context", proposal.SourceContext),
                ]);

                try
                {
                    await _requests.CreateWithProposalAsync(
                        new CreateRequestInput(
                            TaskType: "WikiDraft",
                            Subject: proposal.Title,
                            Body: proposal.Body,
                            Priority: null,
                            ExternalId: "wiki-inbox:" + proposal.Id,
                            Participants: null,
                            Source: new RequestSource("wiki-inbox", proposal.Id, null)),
                        [new ProposeActionInput(ActionHandlerIds.WikiCreateEntry, proposal.Title, payload)],
                        model: MigrationModel,
                        ct: ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Creation failed — do NOT consume: the proposal stays in the
                    // inbox for a later run.
                    _logger.LogWarning(ex,
                        "wiki inbox proposal {Id} could not be migrated — stays in the inbox for a later run",
                        proposal.Id);
                    continue;
                }
            }

            // Consume: durable file (committed delete — tolerant of a missing file)
            // + cache row. Runs on the skip path too (M2).
            var path = proposal.VaultPath ?? lean.VaultPath
                       ?? await _wikiVault.FindInboxPathAsync(proposal.Id, ct);
            if (path is not null)
                await _wikiVault.DeleteInboxFileAsync(path, proposal.Id, ct);
            await _wikiRepository.DeleteInboxAsync(proposal.Id, ct);
            migrated++;
        }

        return migrated;
    }

    // -- todo pending actions ----------------------------------------------------------------

    private async Task<int> MigrateTodoActionsAsync(CancellationToken ct)
    {
        var actions = await _todoRepository.GetPendingActionsAsync(ct);
        if (actions.Count == 0)
            return 0;

        var migrated = 0;
        foreach (var group in actions.GroupBy(a => a.TodoId, StringComparer.Ordinal))
        {
            var todoId = group.Key;
            var todoActions = group.ToList();

            var row = await _todoRepository.GetAsync(todoId, ct);
            if (row is null)
            {
                // Dangling action rows (the todo vanished) — nothing to migrate; the
                // rebuild drops the rows on the next pass.
                _logger.LogWarning("todo {Id}: pending actions without a todo row — skipped", todoId);
                continue;
            }

            // Idempotence: one TodoFollowUp request per todo (ANY status) — a re-run
            // after a partial migration must not duplicate. Consumption still runs
            // when creation was skipped (the request already holds the actions).
            if (!await _requestRepository.ExistsBySourceRefAsync("TodoFollowUp", todoId, ct))
            {
                var proposeActions = new List<ProposeActionInput>(todoActions.Count);
                foreach (var action in todoActions)
                {
                    // The shared payload builder (context keys + title/body display
                    // fields — todo.create reads them, other handlers ignore them).
                    var values = TodoProposalService.PayloadValues(
                        TodoActionContext.Parse(action.Context), action.Title, action.Body);

                    proposeActions.Add(new ProposeActionInput(
                        action.HandlerId, action.Title, RequestActionPayload.Build(values)));
                }

                try
                {
                    await _requests.CreateWithProposalAsync(
                        new CreateRequestInput(
                            TaskType: "TodoFollowUp",
                            Subject: row.Title ?? todoId,
                            Body: row.Body,
                            Priority: null,
                            ExternalId: "todo:" + todoId,
                            Participants: null,
                            Source: new RequestSource("todo", todoId, null)),
                        proposeActions,
                        model: MigrationModel,
                        ct: ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Creation failed — do NOT consume: the pending actions stay on
                    // the todo for a later run.
                    _logger.LogWarning(ex,
                        "todo {Id}: pending actions could not be migrated — they stay on the todo for a later run",
                        todoId);
                    continue;
                }
            }

            // Consume: strip the pending actions from the DURABLE file (conflict-checked
            // RMW, committed — UpdateAsync mirrors the cache with the stripped list).
            // Executed/failed/rejected history stays untouched.
            if (row.VaultPath is { Length: > 0 } vaultPath)
            {
                var pendingIds = new HashSet<string>(
                    todoActions.Select(a => a.Id), StringComparer.Ordinal);
                try
                {
                    await _todoVault.UpdateAsync(
                        vaultPath,
                        record => record with
                        {
                            Actions = record.Actions
                                .Where(a => !pendingIds.Contains(a.Id))
                                .ToList(),
                        },
                        $"todos: migrate {pendingIds.Count} pending action(s) to the request pipeline ({todoId})",
                        ct);
                    migrated++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The request exists (creation committed) — a re-run skips creation
                    // (sourceRef check) and retries THIS consumption step.
                    _logger.LogWarning(ex,
                        "todo {Id}: actions migrated but NOT consumed (file rewrite failed) — " +
                        "a re-run retries the consumption", todoId);
                }
            }
        }

        return migrated;
    }
}