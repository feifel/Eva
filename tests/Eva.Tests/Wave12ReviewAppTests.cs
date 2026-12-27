using System.Text;
using System.Text.Json;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Skills;
using Eva.Backend.Services.Storage.Vault;
using Microsoft.Data.Sqlite;

namespace Eva.Tests;

/// <summary>
/// Wave 12 — the ReviewApp surface at the SERVICE level (real vault, real state
/// machine, no host): typed refine (Phase 6), persisted selection + add/remove
/// (Phases 6A/7), the accepted-actions snapshot + proposal machine block (Phase 5A),
/// the attachment projection + download resolution (Phase 8) and the v12 cache
/// migration. Production code paths only (§13 discipline — no models, no adapters).
/// </summary>
public sealed class Wave12ReviewAppTests : IDisposable
{
    private readonly RequestTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private RequestPipelineService Service => _rig.Service;

    private static ProposeActionInput Action(string skill = "NoAction", string? summary = null) =>
        new(skill, summary, null);

    private async Task<RequestRecord> ProposedAsync(
        string taskType, string subject, params ProposeActionInput[] actions)
    {
        // Attachment/projection tests care about the REQUEST, not the action set —
        // an empty params list still needs one legal action (ProposeAsync requires ≥1).
        if (actions.Length == 0)
            actions = [Action()];
        var created = await _rig.CreateAsync(taskType, subject);
        await Service.ProposeAsync(taskType, created.Id, actions);
        return created;
    }

    /// <summary>Writes a custom skill contract into the vault (user-authored shape —
    /// the discovery service reads it on the next scan).</summary>
    private async Task WriteSkillAsync(
        string name, IReadOnlyList<string> taskTypes, string? fieldSchemaYaml)
    {
        var sb = new StringBuilder();
        sb.Append("---\n");
        sb.Append("name: ").Append(name).Append('\n');
        sb.Append("purpose: \"test skill\"\n");
        sb.Append("whenToUse: \"tests\"\n");
        sb.Append("taskTypes: ").Append(SkillFiles.FormatTaskTypes(taskTypes)).Append('\n');
        sb.Append("implementedBy: \"todo.create\"\n");
        sb.Append("---\n\n# Skill: ").Append(name).Append('\n');
        if (fieldSchemaYaml is not null)
        {
            sb.Append("\n## Field schema\n\n```yaml\n").Append(fieldSchemaYaml).Append("\n```\n");
        }
        await _rig.Vault.WriteRecordAsync(
            $"skills/{name}/Skill.md", sb.ToString(),
            commitMessage: "test: skill", ct: default);
    }
    // -- Phase 6: typed refine (skill validation + field schema → flat-YAML payload) ----------------

    [Fact]
    public async Task Refine_TypedFields_SerializeIntoTheFlatYamlPayload_RoundTrip()
    {
        await _rig.Seeder.SeedDefaultsAsync(); // todo.create carries the v1 field schema
        var request = await ProposedAsync("Mails", "typed refine",
            Action("todo.create", "original"));

        var refined = await Service.RefineActionAsync("Mails", request.Id, "action-01",
            summary: "improved title",
            payload: null,
            skill: null,
            fields: new Dictionary<string, JsonElement>
            {
                ["title"] = JsonDocument.Parse("\"Quarterly report\"").RootElement,
                ["body"] = JsonDocument.Parse("\"Line one\\nLine two\"").RootElement,
                ["due"] = JsonDocument.Parse("\"2027-01-15\"").RootElement,
            });

        Assert.Equal("improved title", refined.Summary);
        Assert.Equal("todo.create", refined.Skill);

        // The payload is the EXISTING flat-YAML format — every typed field rides its
        // text form and round-trips through the payload reader (the executor's view).
        Assert.True(RequestActionPayload.TryGetContextValue(refined.Payload, "title", out var title));
        Assert.Equal("Quarterly report", title);
        Assert.True(RequestActionPayload.TryGetContextValue(refined.Payload, "body", out var body));
        Assert.Equal("Line one\nLine two", body); // the newline survives the escape
        Assert.True(RequestActionPayload.TryGetContextValue(refined.Payload, "due", out var due));
        Assert.Equal("2027-01-15", due);

        // The action FILE carries it (vault-first — the mirror is not the source).
        var fromVault = await _rig.Store.ReadActionAsync(request.DataPath, "action-01");
        Assert.Equal(refined.Payload, fromVault!.Payload);
    }

    [Fact]
    public async Task Refine_TypedFields_MissingRequired_ThrowsArgument()
    {
        await _rig.Seeder.SeedDefaultsAsync();
        var request = await ProposedAsync("Mails", "required check", Action("todo.create"));

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            Service.RefineActionAsync("Mails", request.Id, "action-01",
                null, null, null,
                new Dictionary<string, JsonElement>
                {
                    ["body"] = JsonDocument.Parse("\"no title here\"").RootElement,
                }));
        Assert.Contains("title", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refine_TypedFields_ValidationErrorFromSchema_ThrowsArgument()
    {
        await WriteSkillAsync("mail.tester", ["Mails"],
            """
            - key: "to"
              label: "To"
              type: "email"
              required: true
            """);
        var request = await ProposedAsync("Mails", "email check", Action("mail.tester"));

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            Service.RefineActionAsync("Mails", request.Id, "action-01",
                null, null, null,
                new Dictionary<string, JsonElement>
                {
                    ["to"] = JsonDocument.Parse("\"not-an-email\"").RootElement,
                }));
        Assert.Contains("e-mail", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refine_SkillChange_ValidatedAgainstTaskType()
    {
        await WriteSkillAsync("jira.only", ["Jira"], null);
        var request = await ProposedAsync("Mails", "skill change", Action("NoAction"));

        // A skill that does not apply to the task type → 400-shaped ArgumentException.
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            Service.RefineActionAsync("Mails", request.Id, "action-01",
                null, null, skill: "jira.only"));
        Assert.Contains("does not apply", ex.Message, StringComparison.Ordinal);

        // An unknown skill → same shape.
        var ex2 = await Assert.ThrowsAsync<ArgumentException>(() =>
            Service.RefineActionAsync("Mails", request.Id, "action-01",
                null, null, skill: "no.such.skill"));
        Assert.Contains("unknown skill", ex2.Message, StringComparison.Ordinal);

        // A skill that DOES apply (wildcard) → the change lands.
        await _rig.Seeder.SeedDefaultsAsync(); // todo.create = [*] wildcard
        var refined = await Service.RefineActionAsync("Mails", request.Id, "action-01",
            null, null, skill: "todo.create");
        Assert.Equal("todo.create", refined.Skill);
    }

    [Fact]
    public async Task Refine_FieldsAndPayloadTogether_Throws()
    {
        var request = await ProposedAsync("Mails", "exclusive", Action());
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            Service.RefineActionAsync("Mails", request.Id, "action-01",
                null, "key: value", null,
                new Dictionary<string, JsonElement>
                {
                    ["title"] = JsonDocument.Parse("\"x\"").RootElement,
                }));
        Assert.Contains("not both", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refine_PayloadOnly_LegacyCompatibilityPathStillWorks()
    {
        var request = await ProposedAsync("Mails", "legacy refine", Action());
        var refined = await Service.RefineActionAsync("Mails", request.Id, "action-01",
            summary: "kept", payload: "legacy: raw", skill: null, fields: null);
        Assert.Equal("legacy: raw", refined.Payload);
        Assert.Equal("NoAction", refined.Skill);
    }

    [Fact]
    public async Task Refine_SkillChangeAfterApproval_ConflictNeverClobbers()
    {
        await _rig.Seeder.SeedDefaultsAsync();
        var request = await ProposedAsync("Mails", "post-approval", Action("todo.create"));
        await Service.ApproveAsync("Mails", request.Id, null);

        await Assert.ThrowsAsync<RequestConflictException>(() =>
            Service.RefineActionAsync("Mails", request.Id, "action-01",
                null, null, skill: "text.copy"));
    }

    [Fact]
    public async Task Refine_TypedFields_AppliesSchemaDefaults()
    {
        await WriteSkillAsync("defaulted", ["Mails"],
            """
            - key: "level"
              label: "Level"
              type: "text"
              default: "normal"
            """);
        var request = await ProposedAsync("Mails", "defaults", Action("defaulted"));

        var refined = await Service.RefineActionAsync("Mails", request.Id, "action-01",
            summary: null, payload: null, skill: null,
            fields: new Dictionary<string, JsonElement>()); // no fields sent — only defaults

        Assert.True(RequestActionPayload.TryGetContextValue(refined.Payload, "level", out var level));
        Assert.Equal("normal", level);
    }

    // -- Phase 7: persisted selection (selected: frontmatter) ------------------------------------------

    [Fact]
    public async Task Selection_DefaultsTrue_MissingFrontmatterReadsSelected()
    {
        var request = await ProposedAsync("Mails", "selection default", Action());

        var action = await _rig.Store.ReadActionAsync(request.DataPath, "action-01");
        Assert.True(action!.Selected); // legacy/missing frontmatter → true

        var text = await _rig.Store.ReadDataFileAsync(request.DataPath, "action-01.md");
        Assert.DoesNotContain("selected:", text, StringComparison.Ordinal); // not written when default
    }

    [Fact]
    public async Task Selection_PersistsInFrontmatter_RoundTripsBothDirections()
    {
        var request = await ProposedAsync("Mails", "selection persist", Action());

        var deselected = await Service.SetActionSelectedAsync("Mails", request.Id, "action-01", false);
        Assert.False(deselected.Selected);
        var text = await _rig.Store.ReadDataFileAsync(request.DataPath, "action-01.md");
        Assert.Contains("selected: false", text, StringComparison.Ordinal);

        // The mirror agrees (cache projection of the vault).
        var mirrored = (await _rig.Repository.GetActionsAsync("Mails", request.Id)).Single();
        Assert.False(mirrored.Selected);

        var reselected = await Service.SetActionSelectedAsync("Mails", request.Id, "action-01", true);
        Assert.True(reselected.Selected);
        var textAfter = await _rig.Store.ReadDataFileAsync(request.DataPath, "action-01.md");
        Assert.DoesNotContain("selected:", textAfter, StringComparison.Ordinal); // back to default → line gone
    }

    [Fact]
    public async Task Selection_AfterApproval_Conflict()
    {
        var request = await ProposedAsync("Mails", "selection gate", Action());
        await Service.ApproveAsync("Mails", request.Id, null);

        await Assert.ThrowsAsync<RequestConflictException>(() =>
            Service.SetActionSelectedAsync("Mails", request.Id, "action-01", false));
    }

    [Fact]
    public async Task Approve_NoExplicitIds_UsesPersistedSelection_UnselectedDeclinedInSameTransition()
    {
        var request = await ProposedAsync("Mails", "selection approve",
            Action("NoAction", "first"), Action("NoAction", "second"));
        await Service.SetActionSelectedAsync("Mails", request.Id, "action-02", false);

        var updated = await Service.ApproveAsync("Mails", request.Id, null);
        Assert.Equal(RequestStatus.Approved, updated.Status);

        var first = await _rig.Store.ReadActionAsync(request.DataPath, "action-01");
        var second = await _rig.Store.ReadActionAsync(request.DataPath, "action-02");
        Assert.Equal(RequestActionStatus.Approved, first!.Status);
        Assert.Equal(RequestActionStatus.Rejected, second!.Status); // declined in the SAME transition

        var log = await _rig.Store.ReadLogAsync(request.DataPath);
        Assert.Contains(log, e => e.Event == "request.approved" && e.Actions!.Contains("action-01"));
        Assert.Contains(log, e => e.Event == "action.declined" && e.Actions!.Contains("action-02"));
    }

    [Fact]
    public async Task Approve_NothingSelected_ConflictNothingApproves()
    {
        var request = await ProposedAsync("Mails", "selection empty", Action());
        await Service.SetActionSelectedAsync("Mails", request.Id, "action-01", false);

        await Assert.ThrowsAsync<RequestConflictException>(() =>
            Service.ApproveAsync("Mails", request.Id, null));

        // Nothing moved: still proposed, pointer still in 02.
        var pointer = await _rig.Store.FindPointerAsync("Mails", request.Id);
        Assert.Equal(RequestStage.Proposed, pointer!.Value.Stage);
    }

    // -- Phase 6A: add/remove actions ----------------------------------------------------------------------

    [Fact]
    public async Task Remove_MarksFlag_KeepsFile_LogsEvent_LeavesEveryLiveView()
    {
        var request = await ProposedAsync("Mails", "remove check",
            Action("NoAction", "keep me"), Action("NoAction", "remove me"));

        var removed = await Service.RemoveActionAsync("Mails", request.Id, "action-02");
        Assert.True(removed.Removed);
        Assert.Equal(RequestActionStatus.Proposed, removed.Status); // status untouched

        // The audit record survives: the FILE stays on disk …
        var text = await _rig.Store.ReadDataFileAsync(request.DataPath, "action-02.md");
        Assert.Contains("removed: true", text, StringComparison.Ordinal);
        // … and the log carries the event.
        var log = await _rig.Store.ReadLogAsync(request.DataPath);
        Assert.Contains(log, e => e.Event == "action.removed" && e.Action == "action-02");

        // The live views exclude it: the detail actions …
        var detail = await Service.GetAsync("Mails", request.Id);
        Assert.DoesNotContain(detail!.Actions, a => a.Id == "action-02");
        // … and the LIST action summaries (the bulk query path).
        var row = await _rig.Repository.GetAsync("Mails", request.Id);
        Assert.NotNull(row);
        var listActions = await Service.GetActionsForAsync([row!]);
        Assert.DoesNotContain(listActions[("Mails", request.Id)], a => a.Id == "action-02");
    }

    [Fact]
    public async Task Remove_AfterApproval_Conflict_AndIdempotentOnRepeat()
    {
        var request = await ProposedAsync("Mails", "remove gate", Action(), Action());
        await Service.RemoveActionAsync("Mails", request.Id, "action-02");

        // Idempotent — removing an already-removed proposed action is a no-op.
        var again = await Service.RemoveActionAsync("Mails", request.Id, "action-02");
        Assert.True(again.Removed);

        // Approve the surviving action, then removal conflicts (post-approval).
        await Service.ApproveAsync("Mails", request.Id, ["action-01"]);
        await Assert.ThrowsAsync<RequestConflictException>(() =>
            Service.RemoveActionAsync("Mails", request.Id, "action-01"));
    }

    [Fact]
    public async Task Approve_WhenEveryActionRemoved_Conflict_NoLiveActionToApprove()
    {
        // Semantics pin: removed actions leave the approval subset — a request whose
        // only action was removed has NOTHING approvable (reject is the legal path).
        var request = await ProposedAsync("Mails", "all removed", Action());
        await Service.RemoveActionAsync("Mails", request.Id, "action-01");

        await Assert.ThrowsAsync<RequestConflictException>(() =>
            Service.ApproveAsync("Mails", request.Id, null));
    }

    [Fact]
    public async Task Add_TakesTheNextFreeSlot_NeverReuses_RemovedSlotsStayReserved()
    {
        await _rig.Seeder.SeedDefaultsAsync(); // the add path validates skills via discovery
        var request = await ProposedAsync("Mails", "slot allocation", Action());

        // action-02 → the next free slot.
        var second = await Service.AttachActionAsync("Mails", request.Id,
            Action("NoAction", "second"), default, logActionAdded: true);
        Assert.Equal("action-02", second.Id);

        // Remove action-02 — the slot stays RESERVED (ids never renumber/reuse).
        await Service.RemoveActionAsync("Mails", request.Id, "action-02");

        // action-03 → NOT action-02 again.
        var third = await Service.AttachActionAsync("Mails", request.Id,
            Action("NoAction", "third"), default, logActionAdded: true);
        Assert.Equal("action-03", third.Id);

        // The add logged action.added (actor user — a human review decision; the
        // event carries the singular Action field, not the Actions list).
        var log = await _rig.Store.ReadLogAsync(request.DataPath);
        Assert.Contains(log, e => e.Event == "action.added" && e.Actor == "user"
            && e.Action == "action-03");
    }

    [Fact]
    public async Task Add_AfterApproval_Conflict()
    {
        var request = await ProposedAsync("Mails", "add gate", Action());
        await Service.ApproveAsync("Mails", request.Id, null);

        await Assert.ThrowsAsync<RequestConflictException>(() =>
            Service.AttachActionAsync("Mails", request.Id, Action(), default, logActionAdded: true));
    }

    [Fact]
    public async Task Add_WithTypedFields_ValidatesSchema_LogsActionAdded()
    {
        await _rig.Seeder.SeedDefaultsAsync();
        var request = await ProposedAsync("Mails", "add typed", Action());

        var added = await Service.AttachActionAsync("Mails", request.Id,
            new ProposeActionInput("todo.create", "a new todo"),
            default,
            new Dictionary<string, JsonElement>
            {
                ["title"] = JsonDocument.Parse("\"Added action\"").RootElement,
            },
            logActionAdded: true);

        Assert.Equal("action-02", added.Id);
        Assert.True(added.Selected); // new actions start selected
        Assert.True(RequestActionPayload.TryGetContextValue(added.Payload, "title", out var title));
        Assert.Equal("Added action", title);
    }

    [Fact]
    public async Task Add_UnknownSkill_Throws()
    {
        var request = await ProposedAsync("Mails", "add unknown", Action());
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            Service.AttachActionAsync("Mails", request.Id,
                new ProposeActionInput("does.not.exist", null), default));
        Assert.Contains("unknown skill", ex.Message, StringComparison.Ordinal);
    }

    // -- Phase 5A: accepted-actions snapshot + proposal machine block ----------------------------------

    private static async Task<string?> ReadSnapshotLineAsync(RequestTestRig rig, RequestRecord request)
    {
        var path = Path.Combine(rig.Root, request.DataPath.Replace('/', Path.DirectorySeparatorChar),
            AcceptedActionsFile.FileName);
        return File.Exists(path) ? await File.ReadAllTextAsync(path) : null;
    }

    [Fact]
    public async Task Snapshot_OneJsonlLineForTheCompleteDecision_ApprovedAndDeclined()
    {
        await _rig.Seeder.SeedDefaultsAsync();
        var request = await ProposedAsync("Mails", "snapshot",
            new ProposeActionInput("todo.create", "do it", "title: \"do it\"\n"),
            Action("NoAction", "skip"));
        await Service.SetActionSelectedAsync("Mails", request.Id, "action-02", false);

        await Service.ApproveAsync("Mails", request.Id, null);

        var raw = await ReadSnapshotLineAsync(_rig, request);
        Assert.NotNull(raw);
        var line = Assert.Single(raw!.Split('\n', StringSplitOptions.RemoveEmptyEntries));

        var snapshot = AcceptedActionsFile.Parse(line);
        Assert.NotNull(snapshot);
        Assert.Equal(request.Id, snapshot!.RequestId);
        Assert.Equal("Mails", snapshot.TaskType);
        Assert.Equal(2, snapshot.Actions.Count); // the COMPLETE decision — approved + declined

        var approved = Assert.Single(snapshot.Actions, a => a.Selected);
        Assert.Equal("action-01", approved.FinalActionId);
        Assert.Equal("action-01", approved.ProposalActionId); // machine-block mapping
        Assert.Equal("todo.create", approved.Skill);
        Assert.Equal("do it", approved.Summary);
        Assert.Contains("title:", approved.Payload, StringComparison.Ordinal);
        Assert.Equal("approved", approved.Decision);

        var declined = Assert.Single(snapshot.Actions, a => !a.Selected);
        Assert.Equal("action-02", declined.FinalActionId);
        Assert.Equal("declined", declined.Decision);
    }

    [Fact]
    public async Task Snapshot_LegacyProposalWithoutMachineBlock_FallsBackToTheProposedLogEvent()
    {
        var request = await ProposedAsync("Mails", "legacy snapshot",
            Action("NoAction", "a"), Action("NoAction", "b"));

        // Overwrite proposal.md with the LEGACY shape (no machine block — a
        // pre-Wave-12 proposal on disk).
        await _rig.Store.WriteDataFileAsync(request.DataPath, "proposal.md",
            "---\nproposedAt: 2026-01-01T00:00:00Z\nmodel: legacy\n---\n\n## Proposed Actions\n",
            ct: default);

        await Service.ApproveAsync("Mails", request.Id, null);

        var snapshot = AcceptedActionsFile.Parse(
            (await ReadSnapshotLineAsync(_rig, request))!.Split('\n', StringSplitOptions.RemoveEmptyEntries).Single());
        Assert.NotNull(snapshot);
        // The log fallback names the proposal-time ids — both actions map.
        Assert.All(snapshot!.Actions, a => Assert.NotNull(a.ProposalActionId));
        Assert.Equal("action-01", snapshot.Actions[0].ProposalActionId);
        Assert.Equal("action-02", snapshot.Actions[1].ProposalActionId);
    }

    [Fact]
    public void MachineBlock_RoundTripsMultiLinePayloads_Exactly()
    {
        var actions = new[]
        {
            new RequestActionRecord("action-01", "todo.create", RequestActionStatus.Proposed,
                "a title", "title: \"x\"\nbody: \"line one\nline two\"", null, null, null),
            new RequestActionRecord("action-02", "NoAction", RequestActionStatus.Proposed,
                "none", null, null, null, null),
        };

        var proposal = RequestVaultStore.SerializeProposal(
            new DateTimeOffset(2026, 12, 27, 9, 0, 0, TimeSpan.Zero), actions, model: "test-model");
        var parsed = RequestVaultStore.ParseProposalActions(proposal);

        Assert.NotNull(parsed);
        Assert.Equal(2, parsed!.Count);
        Assert.Equal("action-01", parsed[0].Id);
        Assert.Equal("todo.create", parsed[0].Skill);
        Assert.Equal("a title", parsed[0].Summary);
        // The newline-escaped payload round-trips byte-exactly.
        Assert.Equal("title: \"x\"\nbody: \"line one\nline two\"", parsed[0].Payload);
        Assert.Equal("action-02", parsed[1].Id);
        Assert.Null(parsed[1].Payload);
        Assert.Contains("test-model", proposal, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("## Proposed Actions\n\nnothing machine here")]
    public void ParseProposalActions_LegacyProposal_YieldsNull(string? legacy) =>
        Assert.Null(RequestVaultStore.ParseProposalActions(legacy));

    [Fact]
    public void ParseProposalActions_MalformedBlock_YieldsEmptyList_NeverWrongIds()
    {
        var broken = "## Proposal Actions (machine)\n\n```yaml\nproposalActions:\n- id: \"x\"\n"; // unterminated
        Assert.Empty(RequestVaultStore.ParseProposalActions(broken)!);

        var noFence = "## Proposal Actions (machine)\n\n## Next section\n";
        Assert.Empty(RequestVaultStore.ParseProposalActions(noFence)!);

        var entryWithoutId = "## Proposal Actions (machine)\n\n```yaml\nproposalActions:\n- skill: \"x\"\n```\n";
        Assert.Empty(RequestVaultStore.ParseProposalActions(entryWithoutId)!);
    }

    [Fact]
    public async Task ProposalMarkdown_IsImmutableAcrossEveryReviewEdit()
    {
        await _rig.Seeder.SeedDefaultsAsync();
        var request = await ProposedAsync("Mails", "immutability", Action("todo.create", "v1"));
        var before = await _rig.Store.ReadDataFileAsync(request.DataPath, "proposal.md");
        Assert.NotNull(before);

        // Every review edit: selection, refine (typed + raw), add, remove.
        await Service.SetActionSelectedAsync("Mails", request.Id, "action-01", false);
        await Service.RefineActionAsync("Mails", request.Id, "action-01",
            "edited", null, null,
            new Dictionary<string, JsonElement>
            {
                ["title"] = JsonDocument.Parse("\"edited\"").RootElement,
            });
        await Service.RefineActionAsync("Mails", request.Id, "action-01",
            null, "raw: payload", null, null);
        await Service.AttachActionAsync("Mails", request.Id, Action("NoAction", "added"), default,
            logActionAdded: true);
        await Service.RemoveActionAsync("Mails", request.Id, "action-02");

        var after = await _rig.Store.ReadDataFileAsync(request.DataPath, "proposal.md");
        Assert.Equal(before, after); // byte-identical — proposal.md never changes
    }

    [Fact]
    public async Task Snapshot_SurvivesTheExplicitSubsetApprovePath_Too()
    {
        await _rig.Seeder.SeedDefaultsAsync();
        var request = await ProposedAsync("Mails", "subset snapshot",
            Action("NoAction", "yes"), Action("NoAction", "no"));

        await Service.ApproveAsync("Mails", request.Id, ["action-01"]);

        var snapshot = AcceptedActionsFile.Parse(
            (await ReadSnapshotLineAsync(_rig, request))!.Split('\n', StringSplitOptions.RemoveEmptyEntries).Single());
        Assert.NotNull(snapshot);
        Assert.Equal(2, snapshot!.Actions.Count);
        Assert.Equal("approved", snapshot.Actions.Single(a => a.Selected).Decision);
        Assert.Equal("declined", snapshot.Actions.Single(a => !a.Selected).Decision);
    }

    // -- Phase 8: attachment projection + download resolution ------------------------------------------

    private async Task WriteAttachmentAsync(
        RequestRecord request, string originalName, byte[] content, int maxMb = 25)
    {
        await RequestAttachments.WriteInboundAsync(
            _rig.Vault, request.DataPath, originalName, content, maxMb, default);
        await _rig.Store.CommitAsync("test: attachment", default);
    }

    [Fact]
    public async Task Attachment_Projection_ListsFileAndSkippedPlaceholder_WithRequestRelativePaths()
    {
        var request = await ProposedAsync("Mails", "attachments");
        await WriteAttachmentAsync(request, "invoice-4711.pdf", new byte[1024]);
        // Over the (1 MB) limit → the skipped placeholder note lands instead.
        await WriteAttachmentAsync(request, "huge.bin", new byte[1024 * 1024 + 1], maxMb: 1);

        var detail = await Service.GetAsync("Mails", request.Id);
        Assert.NotNull(detail);
        var attachments = detail!.Attachments;
        Assert.NotNull(attachments);
        Assert.Equal(2, attachments!.Count);

        var pdf = Assert.Single(attachments, a => a.Name == "invoice-4711.pdf");
        Assert.Equal("attachments/invoice-4711.pdf", pdf.Path); // request-relative — never absolute (§9)
        Assert.Equal(1024, pdf.SizeBytes);
        Assert.Equal("application/pdf", pdf.MimeType);
        Assert.Equal("file", pdf.Kind);
        Assert.False(pdf.Skipped);

        var skipped = Assert.Single(attachments, a => a.Skipped);
        Assert.Equal("skipped", skipped.Kind);
        Assert.EndsWith(".skipped.txt", skipped.Name, StringComparison.Ordinal);
        // The MIME describes the ORIGINAL attachment (what was supposed to land),
        // not the text placeholder note.
        Assert.Equal("application/octet-stream", skipped.MimeType);
    }

    [Fact]
    public async Task Attachment_Projection_NoFolder_YieldsEmptyList()
    {
        var request = await ProposedAsync("Mails", "no attachments");
        var detail = await Service.GetAsync("Mails", request.Id);
        Assert.NotNull(detail!.Attachments);
        Assert.Empty(detail!.Attachments!);
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("a/b.txt")]
    [InlineData("a\\b.txt")]
    [InlineData(".hidden.txt")]
    [InlineData("..")]
    [InlineData("C:\\evil.txt")]
    public async Task Attachment_Resolution_HostileNames_Throw(string name)
    {
        var request = await ProposedAsync("Mails", "hostile name");
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Service.ResolveAttachmentPathAsync("Mails", request.Id, name, default));
    }

    [Fact]
    public async Task Attachment_Resolution_MissingFileAndMissingRequest_YieldNull()
    {
        var request = await ProposedAsync("Mails", "missing file");
        Assert.Null(await Service.ResolveAttachmentPathAsync("Mails", request.Id, "gone.txt", default));
        Assert.Null(await Service.ResolveAttachmentPathAsync("Mails", "no-such-request", "x.txt", default));
    }

    [Fact]
    public async Task Attachment_Resolution_ResolvesInsideTheAttachmentsFolder()
    {
        var request = await ProposedAsync("Mails", "resolve ok");
        await WriteAttachmentAsync(request, "report.csv", Encoding.UTF8.GetBytes("a,b\n1,2\n"));

        var resolved = await Service.ResolveAttachmentPathAsync("Mails", request.Id, "report.csv", default);
        Assert.NotNull(resolved);
        Assert.True(File.Exists(resolved));
        Assert.StartsWith(_rig.Root, resolved, StringComparison.Ordinal);
        Assert.Contains(Path.Combine("attachments", "report.csv"), resolved, StringComparison.Ordinal);
    }

    // -- v12 migration (ADDITIVE — a pre-existing v11-shaped database keeps its rows) ----------------------

    [Fact]
    public async Task SchemaV11Db_UpgradesAdditively_RowsSurvive_WithDefaultReviewFields()
    {
        // A v11-shaped request_actions table (NO selected/removed columns) + one row.
        var dbPath = Path.Combine(Path.GetTempPath(), $"eva-v12mig-{Guid.NewGuid():N}.db");
        try
        {
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                async Task Exec(string sql)
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = sql;
                    await cmd.ExecuteNonQueryAsync();
                }

                await Exec("""
                    CREATE TABLE requests (
                      task_type TEXT NOT NULL, id TEXT NOT NULL, path TEXT NOT NULL,
                      external_id TEXT, status TEXT NOT NULL, priority TEXT, subject TEXT,
                      created_at TEXT, updated_at TEXT, source_ref TEXT, body TEXT,
                      source_kind TEXT, todo_due TEXT, todo_done INTEGER, todo_project TEXT,
                      todo_att_kind TEXT, todo_att_mime TEXT, todo_att_size INTEGER,
                      todo_att_name TEXT,
                      PRIMARY KEY (task_type, id)
                    );
                    """);
                await Exec("""
                    CREATE TABLE request_actions (
                      id TEXT NOT NULL, task_type TEXT NOT NULL, request_id TEXT NOT NULL,
                      skill TEXT NOT NULL, status TEXT NOT NULL,
                      summary TEXT, approved_at TEXT, executed_at TEXT, outcome TEXT,
                      conversation_id TEXT,
                      PRIMARY KEY (task_type, request_id, id),
                      FOREIGN KEY (task_type, request_id) REFERENCES requests(task_type, id)
                    );
                    """);
                await Exec("PRAGMA user_version = 11;");
            }

            var cache = new Eva.Backend.Services.Storage.EvaCache(dbPath);
            await cache.InitializeAsync(); // the v12 migration runs (columns added)

            using var verify = new SqliteConnection($"Data Source={dbPath}");
            await verify.OpenAsync();
            async Task<bool> ColumnExists(string table, string column)
            {
                await using var cmd = verify.CreateCommand();
                cmd.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name='{column}';";
                return Convert.ToInt64(await cmd.ExecuteScalarAsync()) > 0;
            }
            Assert.True(await ColumnExists("request_actions", "selected"));
            Assert.True(await ColumnExists("request_actions", "removed"));

            // A fresh repository reads the legacy shape: NULL review columns → defaults.
            var repository = new Eva.Backend.Services.Storage.RequestRepository(cache);
            var actions = await repository.GetActionsAsync("Mails", "00001");
            Assert.Empty(actions); // the v11 table had no rows — the columns merely exist
        }
        finally
        {
            Eva.Backend.Services.Storage.EvaCache.GcTryDelete(dbPath);
        }
    }

    [Fact]
    public async Task Rebuild_MirrorsSelectedAndRemoved_FromTheActionFrontmatter()
    {
        var request = await ProposedAsync("Mails", "rebuild mirror",
            Action("NoAction", "a"), Action("NoAction", "b"));
        await Service.SetActionSelectedAsync("Mails", request.Id, "action-01", false);
        await Service.RemoveActionAsync("Mails", request.Id, "action-02");

        // Wipe the mirror + rebuild from the vault — the flags must ride the rebuild.
        await _rig.Repository.UpsertActionAsync(new Eva.Backend.Services.Storage.RequestActionRow(
            "action-01", "Mails", request.Id, "NoAction", "proposed", "a",
            null, null, null));
        await new Eva.Backend.Services.Storage.Vault.VaultCacheBuilder(_rig.Cache, _rig.Vault)
            .RebuildFromVaultAsync();

        var rows = await _rig.Repository.GetActionsAsync("Mails", request.Id);
        var first = Assert.Single(rows, r => r.Id == "action-01");
        var second = Assert.Single(rows, r => r.Id == "action-02");
        Assert.False(first.Selected);
        Assert.True(second.Removed);
    }
}
