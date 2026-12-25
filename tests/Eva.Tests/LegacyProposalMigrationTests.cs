using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Todos;
using Eva.Backend.Services.Voice;
using Eva.Backend.Services.Wiki;

namespace Eva.Tests;

/// <summary>
/// Phase 10D-2a — the legacy-proposal migration switch-over. Covers: the task-type
/// registry, the born-proposed producer path (<c>CreateWithProposalAsync</c>), the
/// sourceRef list filter, the one-time legacy migration (per-store form, idempotent
/// re-run, frozen writers) and the two DoD proofs:
/// <list type="bullet">
///   <item><b>Voice E2E</b> — a legacy pending voice proposal migrates into a Voice
///     request, survives approve + execute and the resulting todo is visible (with its
///     own ≥1-proposal guarantee).</item>
///   <item><b>Wiki body round-trip</b> — a <c>\n\n</c> paragraph body survives
///     proposal → approve → execute → durable entry BYTE-FOR-BYTE (the Quote →
///     executor-bridge → Unquote mechanism, decision 10D-2a-2).</item>
/// </list>
/// Everything runs on <see cref="RequestTestRig"/> — real vault, real cache, real hub,
/// real executor, no models, no processes (§13 MockProvider discipline).
/// </summary>
public sealed class LegacyProposalMigrationTests
{
    // -- 1. task-type registry ----------------------------------------------------------------------

    [Fact]
    public void TaskTypeRegistry_TheProducers_AreKnown_AndItIsNotAGate()
    {
        // The code-registered types (§6.10): Voice (audio→TODO), WikiDraft
        // (chat draft intent — Wave 2b: the former template-3 producer), TodoFollowUp
        // (retired producer — pending records complete via the old path), ToDo
        // (Wave 5a: todos ARE requests — §16), WorkLogSubmission (Wave 6: the
        // built-in daily collector — §6.10/§16 row 1092) and ToBeDocumented (Wave 6:
        // the manual-intake documentation contract — skill-scoped; Wave 9: the
        // §5.1 icon-set anchor, §16).
        Assert.Equal(
            ["Voice", "WikiDraft", "TodoFollowUp", "ToDo", "WorkLogSubmission", "ToBeDocumented"],
            TaskTypeNames.Known);
        foreach (var known in TaskTypeNames.Known)
            Assert.True(TaskTypeNames.IsKnown(known), $"{known} must be known");

        // IsKnown is exact + case-sensitive — nothing else is "one of the producers".
        Assert.False(TaskTypeNames.IsKnown("voice"));
        Assert.False(TaskTypeNames.IsKnown(null));
        Assert.False(TaskTypeNames.IsKnown(""));

        // …but the registry is NOT an allow-list gate: EnsureValid stays format-only
        // (external/config-driven adapters register their own PascalCase types).
        Assert.False(TaskTypeNames.IsKnown("Mails"));
        Assert.Equal("Mails", TaskTypeNames.EnsureValid("Mails"));
    }

    // -- 2. born-proposed producer path -------------------------------------------------------------

    [Fact]
    public async Task CreateWithProposal_BornProposed_OneCommit_BornIn02_ProposedEvent()
    {
        using var rig = new RequestTestRig();
        var baseline = await rig.Vault.Git.CommitCountAsync();
        var channel = rig.Hub.Subscribe();
        try
        {
            // The body carries a blank line — the payload must escape it (decision 10D-2a-2).
            var payload = RequestActionPayload.Build(
            [
                new KeyValuePair<string, string?>("title", "Ship it"),
                new KeyValuePair<string, string?>("body", "Line one.\n\nLine two."),
            ]);

            var record = await rig.Service.CreateWithProposalAsync(
                new CreateRequestInput(
                    "TodoFollowUp", "Follow up: Ship it", "Body text", null,
                    "todo:t-cwp-1", null, new RequestSource("todo", "t-cwp-1", null)),
                [new ProposeActionInput(ActionHandlerIds.TextCopy, "Copy the text", payload)],
                model: "test-model");

            // ONE commit — data folder + action file + proposal.md + log.jsonl + 02 pointer.
            Assert.Equal(baseline + 1, await rig.Vault.Git.CommitCountAsync());

            // BORN in 02-AiActionProposals — the pointer's location IS the status
            // (§6.10); no 01-Requests orphan ever exists for this request.
            var proposedPointer = rig.Vault.Resolve(
                $"requests/TodoFollowUp/Workflow/02-AiActionProposals/" +
                $"{record.Id}{RequestVaultStore.PointerExtension}");
            Assert.True(File.Exists(proposedPointer));
            // No 01-Requests orphan ever exists for this request — the folder is not
            // even created (a born-proposed request never passes through 01).
            var requestedDir = rig.Vault.Resolve("requests/TodoFollowUp/Workflow/01-Requests");
            Assert.True(!Directory.Exists(requestedDir) ||
                        Directory.GetFiles(requestedDir, "*" + RequestVaultStore.PointerExtension).Length == 0);

            // metadata.json says proposed FROM BIRTH; the log carries both events.
            var detail = await rig.Service.GetAsync("TodoFollowUp", record.Id);
            Assert.NotNull(detail);
            Assert.Equal(RequestStatus.Proposed, detail!.Request.Status);
            Assert.Contains(detail.Log, e => e.Event == "request.created");
            Assert.Contains(detail.Log, e => e.Event == "proposal.created");

            // proposal.md records the producer's model provenance (§3.5 model line).
            var proposalMd = await File.ReadAllTextAsync(
                Path.Combine(rig.Vault.Resolve(record.DataPath), "proposal.md"));
            Assert.Contains("model: test-model", proposalMd, StringComparison.Ordinal);

            // The cache mirror agrees (sourceRef is the producer's address key).
            var rows = await rig.Service.ListAsync("TodoFollowUp", "proposed", "t-cwp-1", 0, 50);
            var row = Assert.Single(rows);
            Assert.Equal("t-cwp-1", row.SourceRef);

            // SSE: ONE request-updated frame with kind "proposed" (camelCase frame).
            var kind = await WaitForRequestEventKindAsync(channel, record.Id);
            Assert.Equal("proposed", kind);
        }
        finally
        {
            rig.Hub.Unsubscribe(channel);
        }
    }

    [Fact]
    public async Task CreateWithProposal_NoActions_Rejected()
    {
        using var rig = new RequestTestRig();
        await Assert.ThrowsAsync<ArgumentException>(() => rig.Service.CreateWithProposalAsync(
            new CreateRequestInput("Voice", "x", null, null, null, null),
            []));
    }

    // -- 3. sourceRef list filter --------------------------------------------------------------------

    [Fact]
    public async Task SourceRefFilter_HitMissAndCombos()
    {
        using var rig = new RequestTestRig();
        await CreateVoiceRequestAsync(rig, "t-src-1");
        await CreateVoiceRequestAsync(rig, "t-src-2");
        // Same source reference, DIFFERENT task type — the filter is type-scoped first.
        await rig.Service.CreateWithProposalAsync(
            new CreateRequestInput("WikiDraft", "Wiki from the same ref", null, null,
                "wiki-inbox:t-src-1", null, new RequestSource("wiki-inbox", "t-src-1", null)),
            [new ProposeActionInput(ActionHandlerIds.WikiCreateEntry, "Create entry", null)]);

        // HIT: type + sourceRef.
        var hit = Assert.Single(await rig.Service.ListAsync("Voice", null, "t-src-1", 0, 50));
        Assert.Equal("t-src-1", hit.SourceRef);

        // sourceRef crosses task types when the type filter is absent.
        var across = await rig.Service.ListAsync(null, null, "t-src-1", 0, 50);
        Assert.Equal(2, across.Count);
        Assert.Contains(across, r => r.TaskType == "Voice");
        Assert.Contains(across, r => r.TaskType == "WikiDraft");

        // MISS: an unknown reference yields nothing.
        Assert.Empty(await rig.Service.ListAsync(null, null, "t-nope", 0, 50));

        // COMBOS: type + status + sourceRef (all born-proposed here).
        Assert.Single(await rig.Service.ListAsync("Voice", "proposed", "t-src-1", 0, 50));
        Assert.Empty(await rig.Service.ListAsync("Voice", "completed", "t-src-1", 0, 50));
        Assert.Empty(await rig.Service.ListAsync("WikiDraft", "proposed", "t-src-2", 0, 50));

        // Empty/whitespace sourceRef = ABSENT (Phase-4 rule) — every request returns.
        Assert.Equal(3, (await rig.Service.ListAsync(null, null, null, 0, 50)).Count);
        Assert.Equal(3, (await rig.Service.ListAsync(null, null, "   ", 0, 50)).Count);
    }

    private static Task<RequestRecord> CreateVoiceRequestAsync(RequestTestRig rig, string transcriptId) =>
        rig.Service.CreateWithProposalAsync(
            new CreateRequestInput(
                "Voice", $"Voice about {transcriptId}", null, null,
                "voice:" + transcriptId, null,
                new RequestSource("voice", transcriptId, null)),
            [new ProposeActionInput(ActionHandlerIds.TodoCreate, "Create a todo", null)]);

    /// <summary>Pre-creates a Voice request for a reference + subject — the crash-state
    /// seed for the M1 regression tests (the request exists, the legacy record was never
    /// consumed). The subject MUST match the legacy proposal's title so the migration's
    /// dedupe window catches it (that is the skip-branch entry point).</summary>
    private static Task<RequestRecord> CreateVoiceRequestForAsync(
        RequestTestRig rig, string reference, string subject) =>
        rig.Service.CreateWithProposalAsync(
            new CreateRequestInput(
                "Voice", subject, null, null,
                "voice:" + reference, null,
                new RequestSource("voice", reference, null)),
            [new ProposeActionInput(ActionHandlerIds.TodoCreate, subject, null)]);

    // -- 4. migration: per-store form ----------------------------------------------------------------

    [Fact]
    public async Task Migration_VoicePendingProposal_BecomesBornProposedVoiceRequest()
    {
        using var rig = new RequestTestRig();
        // Seed through the LEGACY writer — allowed pre-migration (the freeze factory
        // resolves Migration at write time; the marker is still absent).
        await rig.VoiceProposals.AppendProposalsAsync([NewVoiceProposal(
            "v-mig-1", "Review the quarterly report", "as spoken", ["t-mig-v1"],
            due: "2026-12-30", excerpt: "I said: review the quarterly report please")]);
        Assert.Single(await rig.VoiceProposals.ListAsync(null, 10)); // legacy store live

        var (voice, wiki, todos) = await rig.Migration.MigratePendingAsync();
        Assert.Equal((1, 0, 0), (voice, wiki, todos));

        // The Voice request: born-proposed, source = voice/<first transcript id>,
        // action todo.create carrying title/body/due (the legacy BuildTodoBody
        // composition — notes + transcript excerpt).
        var requests = await rig.Service.ListAsync("Voice", "proposed", "t-mig-v1", 0, 50);
        var request = Assert.Single(requests);
        var detail = await rig.Service.GetAsync("Voice", request.Id);
        Assert.NotNull(detail);
        Assert.Equal(RequestStatus.Proposed, detail!.Request.Status);
        Assert.Equal("voice", detail.Request.Source.Kind);
        Assert.Equal("t-mig-v1", detail.Request.Source.Reference);
        var action = Assert.Single(detail.Actions);
        Assert.Equal(ActionHandlerIds.TodoCreate, action.Skill);
        var payload = action.Payload ?? string.Empty;
        Assert.Contains("Review the quarterly report", payload, StringComparison.Ordinal);
        Assert.Contains("as spoken", payload, StringComparison.Ordinal); // notes
        Assert.Contains("review the quarterly report please", payload, StringComparison.OrdinalIgnoreCase); // excerpt
        Assert.Contains("2026-12-30", payload, StringComparison.Ordinal); // due

        // Provenance: proposal.md model = the migration marker.
        var proposalMd = await File.ReadAllTextAsync(
            Path.Combine(rig.Vault.Resolve(detail.Request.DataPath), "proposal.md"));
        Assert.Contains(
            "model: " + LegacyProposalMigrationService.MigrationModel,
            proposalMd, StringComparison.Ordinal);

        // Consumption: the legacy store is emptied (durable file + cache row) and the
        // marker is set (LAST — the fast path; consumption is the true idempotence).
        Assert.Empty(await rig.VoiceProposals.ListAsync(null, 10));
        Assert.True(await rig.Migration.IsCompletedAsync());
        Assert.NotNull(await rig.Settings.GetAsync(LegacyProposalMigrationService.MarkerKey));
    }

    [Fact]
    public async Task Migration_WikiInboxProposal_BecomesBornProposedWikiDraftRequest()
    {
        using var rig = new RequestTestRig();
        const string Body = "One file per record.\n\nSecond paragraph.";
        var proposalId = "w-mig-1";
        var relativePath = WikiInboxFile.BuildPath(proposalId, "Vault layout", rig.Now, rig.Root);
        var content = WikiInboxFile.Serialize(
            proposalId, "Vault layout", ["wiki"], "chat", Body, rig.Now,
            sourceContext: "conversation conv-mig");
        await rig.Wiki.AddInboxProposalAsync(
            new WikiInboxProposal(
                proposalId, "Vault layout", Body, ["wiki"],
                Source: "chat", SourceContext: "conversation conv-mig", Confidence: null,
                CreatedAt: rig.Now, UpdatedAt: rig.Now),
            relativePath, content);
        Assert.Single(await rig.Wiki.ListInboxAsync(default)); // inbox live pre-migration

        var (voice, wiki, todos) = await rig.Migration.MigratePendingAsync();
        Assert.Equal((0, 1, 0), (voice, wiki, todos));

        // The WikiDraft request: source = wiki-inbox/<proposal id>, action
        // wiki.create_entry carrying title/body/tags/source_context.
        var requests = await rig.Service.ListAsync("WikiDraft", "proposed", proposalId, 0, 50);
        var request = Assert.Single(requests);
        var detail = await rig.Service.GetAsync("WikiDraft", request.Id);
        Assert.NotNull(detail);
        Assert.Equal(RequestStatus.Proposed, detail!.Request.Status);
        Assert.Equal("wiki-inbox", detail.Request.Source.Kind);
        Assert.Equal(proposalId, detail.Request.Source.Reference);
        var action = Assert.Single(detail.Actions);
        Assert.Equal(ActionHandlerIds.WikiCreateEntry, action.Skill);
        var payload = action.Payload ?? string.Empty;
        Assert.Contains("Vault layout", payload, StringComparison.Ordinal);
        Assert.Contains("conversation conv-mig", payload, StringComparison.Ordinal);
        Assert.Contains("wiki", payload, StringComparison.Ordinal); // tags ride along

        // Consumption: inbox file deleted (committed) + cache row gone.
        Assert.Empty(await rig.Wiki.ListInboxAsync(default));
        Assert.False(File.Exists(rig.Vault.Resolve(relativePath)));
        Assert.Null(await rig.WikiRepository.GetInboxAsync(proposalId));
    }

    [Fact]
    public async Task Migration_TodoPendingActions_BecomeBornProposedTodoFollowUpRequest()
    {
        using var rig = new RequestTestRig();
        var todo = await rig.Todos.CreateAsync(new TodoCreateInput("Legacy follow-up", "Body text"));
        await rig.Todos.AddActionAsync(todo.Id, new NewTodoAction(
            ActionHandlerIds.TextCopy, "Copy the text", "Copy body",
            """{"text":"hello"}"""));
        Assert.Single((await rig.Todos.GetAsync(todo.Id))!.Actions); // legacy pending action live

        var (voice, wiki, todos) = await rig.Migration.MigratePendingAsync();
        Assert.Equal((0, 0, 1), (voice, wiki, todos));

        // The TodoFollowUp request: source = todo/<todo id>, ONE action per pending
        // legacy action (the shared payload builder keeps the context keys).
        var requests = await rig.Service.ListAsync("TodoFollowUp", "proposed", todo.Id, 0, 50);
        var request = Assert.Single(requests);
        var detail = await rig.Service.GetAsync("TodoFollowUp", request.Id);
        Assert.NotNull(detail);
        Assert.Equal(RequestStatus.Proposed, detail!.Request.Status);
        Assert.Equal("todo", detail.Request.Source.Kind);
        Assert.Equal(todo.Id, detail.Request.Source.Reference);
        var action = Assert.Single(detail.Actions);
        Assert.Equal(ActionHandlerIds.TextCopy, action.Skill);
        Assert.Contains("hello", action.Payload ?? string.Empty, StringComparison.Ordinal);

        // Consumption: the pending action is stripped from the durable todo (committed
        // RMW) — the cache mirror agrees.
        var updated = await rig.Todos.GetAsync(todo.Id);
        Assert.NotNull(updated);
        Assert.Empty(updated!.Actions);
    }

    // -- 5. migration: idempotent re-run --------------------------------------------------------------

    [Fact]
    public async Task Migration_Rerun_MarkerFastPath_AndConsumptionTrueIdempotence()
    {
        using var rig = new RequestTestRig();
        await rig.VoiceProposals.AppendProposalsAsync([
            NewVoiceProposal("v-idem-1", "First idea", null, ["t-idem-1"]),
            NewVoiceProposal("v-idem-2", "Second idea", null, ["t-idem-2"]),
        ]);

        var first = await rig.Migration.MigratePendingAsync();
        Assert.Equal(2, first.Voice);
        var countAfterFirst = (await rig.Service.ListAsync("Voice", null, null, 0, 50)).Count;
        Assert.Equal(2, countAfterFirst);

        // Marker present → fast-path skip (nothing re-migrated, nothing duplicated).
        var second = await rig.Migration.MigratePendingAsync();
        Assert.Equal((0, 0, 0), second);
        Assert.Equal(countAfterFirst, (await rig.Service.ListAsync("Voice", null, null, 0, 50)).Count);

        // TRUE idempotence — the marker lost (cache-wipe scenario): consumption
        // semantics make the re-run a no-op because NOTHING pending remains.
        await rig.Settings.DeleteAsync(LegacyProposalMigrationService.MarkerKey);
        var third = await rig.Migration.MigratePendingAsync();
        Assert.Equal((0, 0, 0), third);
        Assert.Equal(countAfterFirst, (await rig.Service.ListAsync("Voice", null, null, 0, 50)).Count);
    }

    // -- 6. migration: frozen writers -------------------------------------------------------------------

    [Fact]
    public async Task Migration_Completed_LegacyWritersFrozen_NoRecordsWritten()
    {
        using var rig = new RequestTestRig();
        // Pre-migration: both legacy writers live.
        Assert.False(await rig.Migration.IsLegacyWritesFrozenAsync());
        await rig.VoiceProposals.AppendProposalsAsync([
            NewVoiceProposal("v-freeze-1", "Live writer", null, ["t-freeze-1"])]);
        Assert.Single(await rig.VoiceProposals.ListAsync(null, 10));

        var migrated = await rig.Migration.MigratePendingAsync(); // consumes v-freeze-1
        Assert.Equal(1, migrated.Voice);
        Assert.True(await rig.Migration.IsLegacyWritesFrozenAsync());

        // Post-migration voice write: DROPPED — the observed contract is "no record"
        // (the guard logs a warning and returns; no exception ever escapes a
        // background writer). The durable file proves it.
        await rig.VoiceProposals.AppendProposalsAsync([
            NewVoiceProposal("v-freeze-2", "Blocked writer", null, ["t-freeze-2"])]);
        Assert.Empty(await rig.VoiceProposals.ListAsync(null, 10)); // v-freeze-1 consumed, v-freeze-2 dropped
        var proposalsFile = rig.Vault.Resolve(VoiceTodoProposalService.ProposalsVaultPath);
        var durable = File.Exists(proposalsFile) ? await File.ReadAllTextAsync(proposalsFile) : string.Empty;
        Assert.DoesNotContain("Blocked writer", durable, StringComparison.Ordinal);

        // Post-migration wiki inbox write: likewise dropped — no file, no cache row.
        var proposalId = "w-freeze-blocked";
        var relativePath = WikiInboxFile.BuildPath(proposalId, "Blocked inbox entry", rig.Now, rig.Root);
        var content = WikiInboxFile.Serialize(
            proposalId, "Blocked inbox entry", [], "chat", "body", rig.Now);
        await rig.Wiki.AddInboxProposalAsync(
            new WikiInboxProposal(
                proposalId, "Blocked inbox entry", "body", [],
                Source: "chat", SourceContext: null, Confidence: null,
                CreatedAt: rig.Now, UpdatedAt: rig.Now),
            relativePath, content);
        Assert.Empty(await rig.Wiki.ListInboxAsync(default));
        Assert.False(File.Exists(rig.Vault.Resolve(relativePath)));
        Assert.Null(await rig.WikiRepository.GetInboxAsync(proposalId));
    }

    // -- 7. DoD: Voice E2E — legacy proposal → migrate → approve → execute → todo visible ----------------

    [Fact]
    public async Task DoD_VoiceE2E_LegacyProposal_MigrateApproveExecute_TodoVisible()
    {
        using var rig = new RequestTestRig();

        // 1. The LEGACY world: a pending voice proposal on the durable store.
        await rig.VoiceProposals.AppendProposalsAsync([NewVoiceProposal(
            "v-e2e", "Review the quarterly report", "as spoken", ["t-e2e-1"],
            excerpt: "I said: review the quarterly report please")]);

        // 2. The startup migration moves it into the request pipeline.
        var migrated = await rig.Migration.MigratePendingAsync();
        Assert.Equal(1, migrated.Voice);
        var requests = await rig.Service.ListAsync("Voice", "proposed", "t-e2e-1", 0, 50);
        var request = Assert.Single(requests);

        // 3. The review gate: approve (the request approval IS the gate now).
        await rig.Seeder.SeedDefaultsAsync(); // skill contracts the executor resolves through
        await rig.Service.ApproveAsync("Voice", request.Id, null);

        // 4. Execute the approved action pointer through the REAL executor.
        var outcome = await rig.Executor.ExecutePointerAsync("Voice", request.Id + "-action-01");
        Assert.Equal(ExecuteOutcomeStatus.Executed, outcome.Status);
        Assert.NotNull(outcome.Record);
        Assert.Equal(RequestStatus.Completed, outcome.Record!.Status); // last action terminal

        // The result was written back onto the action file.
        var executedAction = await rig.Store.ReadActionAsync(outcome.Record.DataPath, "action-01");
        Assert.NotNull(executedAction);
        Assert.Contains("Todo created", executedAction!.Result ?? string.Empty, StringComparison.Ordinal);

        // 5. The todo is REAL and VISIBLE — Wave 5a (§16): the todo IS a ToDo
        // request, so it surfaces through the wire-stable facade (the /api/todos
        // shape) instead of the legacy todo store.
        var todos = await rig.Facade.ListAsync(null, null, null, null, default);
        var todo = Assert.Single(todos, t => t.Title == "Review the quarterly report");
        Assert.NotNull(todo);
        // Body = the legacy BuildTodoBody composition: notes + transcript excerpt.
        Assert.Contains("as spoken", todo.Body ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains(
            "review the quarterly report please", todo.Body ?? string.Empty,
            StringComparison.OrdinalIgnoreCase);

        // §5.5: the new todo carries its own ≥1 proposal — as the ToDo request's OWN
        // proposed action (Wave 5a: the TodoFollowUp follow-up request is retired).
        // The stub answers "{}" → parser rejects → deterministic fallback (no due
        // date → text.copy).
        var proposalAction = Assert.Single(todo.Actions);
        Assert.Equal(TodoActionStatus.Pending, proposalAction.Status);
        Assert.Equal(ActionHandlerIds.TextCopy, proposalAction.HandlerId);
    }

    // -- 8. DoD: Wiki body round-trip — \n\n survives Quote → bridge → Unquote ------------------------------

    [Fact]
    public async Task DoD_WikiBodyRoundTrip_ParagraphsSurvivePayloadToEntry_ExactEquality()
    {
        using var rig = new RequestTestRig();
        // A body with blank lines, an em dash and backticks — every character that
        // could be mangled by the flat-YAML payload escaping.
        const string Body = "First paragraph.\n\nSecond paragraph — with an em dash.\n\nThird, `quoted` part.";

        var payload = RequestActionPayload.Build(
        [
            new KeyValuePair<string, string?>("title", "Round-trip entry"),
            new KeyValuePair<string, string?>("body", Body),
            new KeyValuePair<string, string?>("tags", "roundtrip, dod"),
            new KeyValuePair<string, string?>("source_context", "conversation conv-dod"),
        ]);

        var record = await rig.Service.CreateWithProposalAsync(
            new CreateRequestInput(
                "WikiDraft", "Round-trip entry", Body, null,
                "wiki-draft:dod-1", null, new RequestSource("chat", "dod-1", null)),
            [new ProposeActionInput(ActionHandlerIds.WikiCreateEntry, "Round-trip entry", payload)],
            model: "dod-test");

        // The payload ESCAPED the newlines (two chars, not a real break) — the
        // proposal never carries a raw multi-line value.
        var proposedAction = (await rig.Service.GetAsync("WikiDraft", record.Id))!
            .Actions.Single();
        Assert.DoesNotContain("\n\n", proposedAction.Payload ?? string.Empty, StringComparison.Ordinal);

        await rig.Seeder.SeedDefaultsAsync();
        await rig.Service.ApproveAsync("WikiDraft", record.Id, null);
        var outcome = await rig.Executor.ExecutePointerAsync("WikiDraft", record.Id + "-action-01");
        Assert.Equal(ExecuteOutcomeStatus.Executed, outcome.Status);

        // The entry exists — the cache path carries the body intact…
        var entries = await rig.Wiki.ListAsync(null, null, null, default);
        var entry = Assert.Single(entries);
        Assert.Equal("Round-trip entry", entry.Title);
        Assert.Equal(Body, entry.Body);

        // …and the DURABLE file is the byte-for-byte proof: the body section
        // (everything after the closing frontmatter fence) equals the original.
        var found = await rig.WikiVault.FindInVaultAsync(entry.Id);
        Assert.NotNull(found);
        var content = await File.ReadAllTextAsync(rig.Vault.Resolve(found!.Value.RelativePath));
        Assert.Equal(Body, ParseBodySection(content));

        // Provenance rode along: source_context + tags on the accepted entry.
        Assert.Equal("conversation conv-dod", entry.SourceContext);
        Assert.Contains("roundtrip", entry.Tags);
    }

    /// <summary>The body section of a wiki entry file — everything after the closing
    /// <c>---\n</c> fence, trimmed of the serializer's surrounding blank line(s). The
    /// test bodies contain no <c>---\n</c> sequence, so the first two fences are the
    /// frontmatter pair.</summary>
    private static string ParseBodySection(string fileContent)
    {
        var firstFence = fileContent.IndexOf("---\n", StringComparison.Ordinal);
        Assert.True(firstFence >= 0, "entry file must start with a frontmatter fence");
        var secondFence = fileContent.IndexOf("---\n", firstFence + 4, StringComparison.Ordinal);
        Assert.True(secondFence >= 0, "entry file must close its frontmatter fence");
        return fileContent[(secondFence + 4)..].Trim('\n', '\r');
    }

    // -- 9. review fixes: M1 (voice skip-consume) ------------------------------------------------

    [Fact]
    public async Task Migration_VoiceSkipBranch_ConsumesWhenRequestCoversTheReference()
    {
        using var rig = new RequestTestRig();

        // The crash state (review M1): the Voice request for the record ALREADY
        // exists (created before the crash between creation and consumption), but
        // the legacy record was never consumed — it sits pending in the durable file.
        await rig.VoiceProposals.AppendProposalsAsync([NewVoiceProposal(
            "v-crash", "Review the quarterly report", "as spoken", ["t-crash-1"])]);
        await CreateVoiceRequestForAsync(rig, "t-crash-1", "Review the quarterly report");

        // Re-run (the marker was never set — the crash happened before it).
        var result = await rig.Migration.MigratePendingAsync();

        // M1: the skip branch detects the covering request via the reference and
        // CONSUMES the record. Before the fix it hit the dedupe skip (the subject is
        // in the window) and continued WITHOUT consumption — the record would stay
        // orphaned in voice/proposals.json forever, double-executable through the
        // accept endpoint.
        Assert.Equal(0, result.Voice); // nothing NEW was created — the request already existed
        Assert.Empty(await rig.VoiceProposals.ListAsync(null, 10)); // legacy store EMPTY
        var requests = await rig.Service.ListAsync("Voice", null, "t-crash-1", 0, 50);
        var request = Assert.Single(requests); // exactly ONE — no duplicate created
        Assert.True(await rig.Migration.IsCompletedAsync()); // marker set
    }

    [Fact]
    public async Task Migration_DuplicateTitles_NeitherRecordIsOrphaned()
    {
        using var rig = new RequestTestRig();

        // Two legacy proposals with the IDENTICAL normalized title sharing the same
        // first transcript — the realistic shape of the duplicate-title case (two
        // extraction passes over overlapping audio). Both are covered by the ONE
        // request the first record creates.
        await rig.VoiceProposals.AppendProposalsAsync([
            NewVoiceProposal("v-dup-1", "Review the quarterly report", "first pass", ["t-dup", "t-dup-b"]),
            NewVoiceProposal("v-dup-2", "review THE quarterly report!", "second pass", ["t-dup", "t-dup-c"]),
        ]);

        var result = await rig.Migration.MigratePendingAsync();

        // In-run dedupe: EXACTLY ONE request (the second record must not duplicate it).
        var request = Assert.Single(await rig.Service.ListAsync("Voice", null, null, 0, 50));
        Assert.Equal("Review the quarterly report", request.Subject);
        Assert.Equal("t-dup", request.SourceRef);
        Assert.Equal(1, result.Voice); // the first record was created …

        // M1(b): NEITHER record is orphaned — BOTH are consumed (before the fix the
        // second record hit the skip branch without consumption and stayed pending
        // forever). The reference check covers it: the request exists for t-dup.
        Assert.Empty(await rig.VoiceProposals.ListAsync(null, 10));
        Assert.True(await rig.Migration.IsCompletedAsync());
    }

    // -- 10. review fix: M2 (wiki skip-consume) -----------------------------------------------------

    [Fact]
    public async Task Migration_WikiSkipBranch_RetriesConsumptionWhenRequestExists()
    {
        using var rig = new RequestTestRig();
        const string Body = "One file per record.";
        var proposalId = "w-crash";
        var relativePath = WikiInboxFile.BuildPath(proposalId, "Crash repair", rig.Now, rig.Root);
        var content = WikiInboxFile.Serialize(proposalId, "Crash repair", ["wiki"], "chat", Body, rig.Now);
        await rig.Wiki.AddInboxProposalAsync(
            new WikiInboxProposal(
                proposalId, "Crash repair", Body, ["wiki"],
                Source: "chat", SourceContext: null, Confidence: null,
                CreatedAt: rig.Now, UpdatedAt: rig.Now),
            relativePath, content);

        // The crash state (review M2): the WikiDraft request for the proposal ALREADY
        // exists (source.reference = the proposal id — created before the crash), but
        // the inbox file was never consumed.
        await rig.Service.CreateWithProposalAsync(
            new CreateRequestInput(
                "WikiDraft", "Crash repair", Body, null,
                "wiki-inbox:" + proposalId, null,
                new RequestSource("wiki-inbox", proposalId, null)),
            [new ProposeActionInput(ActionHandlerIds.WikiCreateEntry, "Crash repair", null)]);

        // Re-run.
        var result = await rig.Migration.MigratePendingAsync();

        // M2: the existence check guards ONLY the creation — consumption is retried
        // even when creation is skipped (the todo pattern). Before the fix the skip
        // branch continued WITHOUT consumption — the inbox file would stay in the
        // vault forever, double-approvable through the inbox approve endpoint.
        Assert.Equal(1, result.Wiki); // the record was consumed in this run
        Assert.False(File.Exists(rig.Vault.Resolve(relativePath))); // file GONE
        Assert.Null(await rig.WikiRepository.GetInboxAsync(proposalId)); // cache row GONE
        var requests = await rig.Service.ListAsync("WikiDraft", null, proposalId, 0, 50);
        Assert.Single(requests); // exactly ONE — no duplicate created
        Assert.True(await rig.Migration.IsCompletedAsync()); // marker set
    }

    // -- 11. review fix: m3 (corrupt entry isolation) ------------------------------------------------

    [Fact]
    public async Task Migration_CorruptVoiceEntry_DoesNotSinkTheWholeRun()
    {
        using var rig = new RequestTestRig();

        // A corrupt durable voice entry with a NUMERIC id — the pre-fix FromJsonNode
        // THREW on the kind mismatch (GetValue<string>() on a number), which sank the
        // whole read, and with it the ENTIRE migration (voice ran first — wiki, todo
        // and the marker never came; every startup crashed the same way).
        var corruptFile = """
            {
              "proposals": [
                { "id": 12345, "status": "pending", "title": "Corrupt entry" },
                { "id": "v-m3-good", "status": "pending", "title": "Good entry",
                  "notes": "still works", "transcriptIds": ["t-m3"],
                  "createdAt": "2026-12-24T09:00:00+01:00" }
              ]
            }
            """;
        await rig.Vault.WriteRecordAsync(
            VoiceTodoProposalService.ProposalsVaultPath, corruptFile,
            "test: seed corrupt+good voice entries");

        // The OTHER stores hold migratable records too — they must survive the corrupt
        // voice entry (per-store isolation, review m3).
        var proposalId = "w-m3";
        var inboxPath = WikiInboxFile.BuildPath(proposalId, "Wiki survives", rig.Now, rig.Root);
        await rig.Wiki.AddInboxProposalAsync(
            new WikiInboxProposal(
                proposalId, "Wiki survives", "body", [],
                Source: "chat", SourceContext: null, Confidence: null,
                CreatedAt: rig.Now, UpdatedAt: rig.Now),
            inboxPath,
            WikiInboxFile.Serialize(proposalId, "Wiki survives", [], "chat", "body", rig.Now));
        var todo = await rig.Todos.CreateAsync(new TodoCreateInput("Todo survives"));
        await rig.Todos.AddActionAsync(todo.Id, new NewTodoAction(
            ActionHandlerIds.TextCopy, "Copy", null, """{"text":"x"}"""));

        // The migration runs THROUGH (no exception) …
        var result = await rig.Migration.MigratePendingAsync();

        // … the corrupt entry is SKIPPED leniently (no request for it — it stays in
        // the durable file, it cannot be consumed without a usable id) …
        var voiceRequests = await rig.Service.ListAsync("Voice", null, null, 0, 50);
        var goodVoice = Assert.Single(voiceRequests); // only the GOOD one migrated
        Assert.Equal("Good entry", goodVoice.Subject);
        Assert.Equal("t-m3", goodVoice.SourceRef);

        // … the GOOD voice record migrated …
        Assert.Equal(1, result.Voice);

        // … and WIKI + TODO migrated anyway (the corrupt entry did not sink them).
        Assert.Equal(1, result.Wiki);
        Assert.Equal(1, result.Todos);
        Assert.Single(await rig.Service.ListAsync("WikiDraft", null, proposalId, 0, 50));
        Assert.Single(await rig.Service.ListAsync("TodoFollowUp", null, todo.Id, 0, 50));
        Assert.True(await rig.Migration.IsCompletedAsync()); // marker set — all stores ran through
    }

    // -- helpers -------------------------------------------------------------------------------------

    private static VoiceProposal NewVoiceProposal(
        string id,
        string title,
        string? notes,
        string[] transcriptIds,
        string? due = null,
        string? excerpt = null) =>
        new(
            Id: id,
            Status: VoiceProposalStatus.Pending,
            Title: title,
            Notes: notes,
            Due: due,
            TranscriptIds: transcriptIds,
            TranscriptExcerpt: excerpt ?? $"[{transcriptIds[0]}] seeded excerpt",
            TodoId: null,
            CreatedAt: DateTimeOffset.UtcNow,
            DecidedAt: null);

    /// <summary>Drains SSE frames until a <c>request-updated</c> frame for
    /// <paramref name="id"/> arrives (bounded); returns its <c>kind</c>.</summary>
    private static async Task<string> WaitForRequestEventKindAsync(
        System.Threading.Channels.Channel<string> channel, string id, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (DateTime.UtcNow < deadline)
        {
            while (channel.Reader.TryRead(out var frame))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(frame);
                if (doc.RootElement.GetProperty("type").GetString() != "request-updated")
                    continue;
                var payload = doc.RootElement.GetProperty("payload");
                if (payload.GetProperty("id").GetString() == id)
                    return payload.GetProperty("kind").GetString()!;
            }
            await Task.Delay(20);
        }
        throw new TimeoutException($"no request-updated frame for '{id}'");
    }
}
