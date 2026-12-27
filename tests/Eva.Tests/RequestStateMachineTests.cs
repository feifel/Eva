using System.Text.Json;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.State;
using Microsoft.Extensions.Configuration;

namespace Eva.Tests;

/// <summary>
/// The request pipeline state machine (§6.10/SPECS2 §4) at the service level: the
/// binding transition table, illegal steps (409-shaped <see cref="RequestConflictException"/>),
/// approve-subset semantics (only approved actions get <c>-action-NN.ptr</c> pointers;
/// unselected ones keep their status in the data folder), refine rules (only proposed
/// actions are editable), the executor seam (approved → completed), manual-intake
/// validation and the <c>requests:e2e</c> gate (DEFAULT OFF, §13).
/// </summary>
public sealed class RequestStateMachineTests : IDisposable
{
    private readonly RequestTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private RequestPipelineService Service => _rig.Service;

    private static ProposeActionInput Action(string skill = "NoAction", string? summary = null) =>
        new(skill, summary, null);

    // -- the binding transition table (§6.10/SPECS2 §4) ------------------------------------------------

    [Theory]
    [InlineData(RequestStatus.Requested, RequestStatus.Proposed, true)]
    [InlineData(RequestStatus.Proposed, RequestStatus.Approved, true)]
    [InlineData(RequestStatus.Proposed, RequestStatus.Rejected, true)]
    [InlineData(RequestStatus.Approved, RequestStatus.Completed, true)]
    [InlineData(RequestStatus.Approved, RequestStatus.Failed, true)]
    [InlineData(RequestStatus.Failed, RequestStatus.Approved, true)] // manual retry
    // Everything else is illegal — the spot checks below pin the dangerous ones.
    [InlineData(RequestStatus.Requested, RequestStatus.Approved, false)]
    [InlineData(RequestStatus.Requested, RequestStatus.Completed, false)]
    // Wave 5a (§16): requested → rejected IS legal — the todo surface's DELETE runs
    // through it (discard semantics: the data folder stays as the audit record).
    [InlineData(RequestStatus.Requested, RequestStatus.Rejected, true)]
    [InlineData(RequestStatus.Proposed, RequestStatus.Completed, false)]
    [InlineData(RequestStatus.Approved, RequestStatus.Proposed, false)]
    [InlineData(RequestStatus.Completed, RequestStatus.Approved, false)]
    [InlineData(RequestStatus.Rejected, RequestStatus.Proposed, false)]
    [InlineData(RequestStatus.Failed, RequestStatus.Completed, false)]
    public void CanTransition_MatchesTheBindingTable(RequestStatus from, RequestStatus to, bool expected) =>
        Assert.Equal(expected, RequestPipelineService.CanTransition(from, to));

    // -- illegal steps (never half-applied) -------------------------------------------------------------------

    [Fact]
    public async Task Propose_Twice_IsRejected_AndLeavesTheVaultUntouched()
    {
        var created = await Service.CreateAsync(new CreateRequestInput("Mails", "First", null, null, null, null));
        await Service.ProposeAsync("Mails", created.Id, [Action()]);

        await Assert.ThrowsAsync<RequestConflictException>(
            () => Service.ProposeAsync("Mails", created.Id, [Action("Other")]));

        // No second action file, pointer still in 02, metadata still proposed.
        var actions = await _rig.Store.ReadActionAsync(DataPathOf(created), "action-02");
        Assert.Null(actions);
        var pointer = await _rig.Store.FindPointerAsync("Mails", created.Id);
        Assert.Equal(RequestStage.Proposed, pointer!.Value.Stage);
        var metadata = await _rig.Store.ReadDataFileAsync(DataPathOf(created), "metadata.json");
        Assert.Contains("\"status\": \"proposed\"", metadata, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Approve_OnRequested_IsRejected_Reject_IsTheLegalWave5aEdge()
    {
        var created = await Service.CreateAsync(new CreateRequestInput("Mails", "Second", null, null, null, null));

        await Assert.ThrowsAsync<RequestConflictException>(
            () => Service.ApproveAsync("Mails", created.Id, null));

        // The request is still in 01 — nothing moved.
        var pointer = await _rig.Store.FindPointerAsync("Mails", created.Id);
        Assert.Equal(RequestStage.Requested, pointer!.Value.Stage);

        // Wave 5a (§16): requested → rejected IS legal — the todo surface's DELETE
        // (discard semantics) runs through it: the pointer is deleted, the data
        // folder stays as the audit record.
        var rejected = await Service.RejectAsync("Mails", created.Id);
        Assert.Equal(RequestStatus.Rejected, rejected.Status);
        Assert.Null(await _rig.Store.FindPointerAsync("Mails", created.Id));
        var metadata = await _rig.Store.ReadDataFileAsync(DataPathOf(created), "metadata.json");
        Assert.Contains("\"status\": \"rejected\"", metadata, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Execute_OnProposed_AndOnCompleted_AreRejected()
    {
        await _rig.Seeder.SeedDefaultsAsync(); // the executor resolves NoAction at run time
        var created = await Service.CreateAsync(new CreateRequestInput("Mails", "Third", null, null, null, null));
        await Service.ProposeAsync("Mails", created.Id, [Action()]);

        // proposed → execute is illegal (10D-1: the executor only acts on 03 action
        // pointers — a proposed request has none).
        await Assert.ThrowsAsync<RequestConflictException>(
            () => _rig.Executor.ExecuteRequestAsync("Mails", created.Id));

        // Drive it to completed, then prove re-execution is refused (all pointers gone).
        await Service.ApproveAsync("Mails", created.Id, null);
        await _rig.Executor.ExecuteRequestAsync("Mails", created.Id);
        await Assert.ThrowsAsync<RequestConflictException>(
            () => _rig.Executor.ExecuteRequestAsync("Mails", created.Id));
    }

    [Fact]
    public async Task Execute_FromFailed_IsRejected_NothingExecutes()
    {
        // Review 10B-MINOR-4 + 10D-1: a permanently failed action is NEVER re-run by
        // the executor (idempotence — terminal actions are skipped); the request
        // finalizes as failed (SPECS2 §7.3) and the MANUAL retry
        // (RetryFailedRequestAsync — failed → approved, pointers re-created) is the
        // only path back. Executing "from failed" therefore does nothing.
        await _rig.Seeder.SeedDefaultsAsync();
        var created = await Service.CreateAsync(new CreateRequestInput("Mails", "Failed retry", null, null, null, null));
        await Service.ProposeAsync("Mails", created.Id, [Action("GhostSkill")]); // unresolvable → permanent failure
        await Service.ApproveAsync("Mails", created.Id, null);

        // The real failure flow: the leg cannot resolve the skill → the action is
        // terminal failed, the request finalizes as failed, the pointer is gone.
        var failed = await _rig.Executor.ExecuteRequestAsync("Mails", created.Id);
        Assert.Equal(RequestStatus.Failed, failed.Status);

        // Re-execution: no pointers left → conflict; nothing runs a second time.
        await Assert.ThrowsAsync<RequestConflictException>(
            () => _rig.Executor.ExecuteRequestAsync("Mails", created.Id));

        // Nothing completed: the action is failed, the trail ends with request.failed.
        var action = await _rig.Store.ReadActionAsync(created.DataPath, "action-01");
        Assert.Equal(RequestActionStatus.Failed, action!.Status);
        var log = await _rig.Store.ReadLogAsync(created.DataPath);
        Assert.Contains(log, e => e.Event == "request.failed" && e.Actor == "executor");
        Assert.DoesNotContain(log, e => e.Event == "request.completed");
        var finalMetadata = await File.ReadAllTextAsync(
            _rig.Vault.Resolve($"{created.DataPath}/metadata.json"));
        Assert.Contains("\"status\": \"failed\"", finalMetadata);
    }

    [Fact]
    public async Task ActionFiles_WithHostileFrontmatterId_ArePinnedToFileNameSlot_Never500()
    {
        // 10B-MINOR-5 + 10C reconcile: the action id may come from a frontmatter-EDITED
        // action-NN.md (the vault is user-accessible). RequestActionFile.Parse PINS the
        // record id to the canonical file-name slot — a hostile/edited frontmatter id
        // (evil, action-00, …) can NEVER flow into the record, so it can never reach the
        // store's id guard as a malformed id, cause a cross-file write, or 500. The
        // mismatch is reported (ReadActionAsync logs it) and the next rewrite repairs the
        // frontmatter back to the canonical slot.
        var hostile = await Service.CreateAsync(new CreateRequestInput("Mails", "Hostile", null, null, null, null));
        await Service.ProposeAsync("Mails", hostile.Id, [Action()]);
        await RewriteActionFrontmatterIdAsync(hostile, "id: evil");

        // (a) approve succeeds — the record id is pinned to action-01 (canonical slot),
        //     the action is approved, its pointer is written, NO exception (no 4xx/500).
        await Service.ApproveAsync("Mails", hostile.Id, null);

        var action = await _rig.Store.ReadActionAsync(hostile.DataPath, "action-01");
        Assert.Equal("action-01", action!.Id); // pinned to the file-name slot
        Assert.Equal(RequestActionStatus.Approved, action.Status);

        // The rewrite repaired the frontmatter back to the canonical id.
        var repaired = await File.ReadAllTextAsync(
            Path.Combine(_rig.Vault.Resolve(hostile.DataPath), "action-01.md"));
        Assert.Contains("id: action-01", repaired, StringComparison.Ordinal);
        Assert.DoesNotContain("id: evil", repaired, StringComparison.Ordinal);

        // No cross-file write: no action-99.md (or any foreign slot) was created.
        Assert.Null(await _rig.Store.ReadActionAsync(hostile.DataPath, "action-99"));

        // (b) a digit-shaped but WRONG-slot id (action-00) is likewise pinned to
        //     action-01 — approve succeeds, nothing points at "-action-00".
        var outOfRange = await Service.CreateAsync(
            new CreateRequestInput("Mails", "Out of range", null, null, null, null));
        await Service.ProposeAsync("Mails", outOfRange.Id, [Action()]);
        await RewriteActionFrontmatterIdAsync(outOfRange, "id: action-00");
        await Service.ApproveAsync("Mails", outOfRange.Id, null);

        var approvedDir = Path.Combine(_rig.Root, "requests", "Mails", "Workflow", "03-ApprovedActions");
        var pointers = Directory.Exists(approvedDir)
            ? Directory.GetFiles(approvedDir).Select(Path.GetFileName).ToList()
            : [];
        Assert.Contains(outOfRange.Id + "-action-01.ptr", pointers);
        Assert.DoesNotContain(pointers, p => p!.Contains("-action-00", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnknownRequestId_IsRejected()
    {
        await Assert.ThrowsAsync<RequestConflictException>(
            () => Service.ApproveAsync("Mails", "2026-12-24-99999", null));
        // A malformed id never even reaches the vault.
        await Assert.ThrowsAsync<RequestConflictException>(
            () => Service.RejectAsync("Mails", "not-an-id"));
    }

    // -- approve subset semantics -----------------------------------------------------------------------------

    [Fact]
    public async Task Approve_Subset_OnlyApprovedActionsGetPointers_OthersFlipToRejected()
    {
        var created = await Service.CreateAsync(new CreateRequestInput("Mails", "Subset", null, null, null, null));
        await Service.ProposeAsync("Mails", created.Id,
            [Action("SkillA", "first"), Action("SkillB", "second"), Action("SkillC", "third")]);

        var updated = await Service.ApproveAsync("Mails", created.Id, ["action-02"]);

        Assert.Equal(RequestStatus.Approved, updated.Status);

        // Exactly ONE action pointer in 03 — for action-02 only.
        var approvedDir = Path.Combine(_rig.Root, "requests", "Mails", "Workflow", "03-ApprovedActions");
        var pointers = Directory.Exists(approvedDir)
            ? Directory.GetFiles(approvedDir).Select(Path.GetFileName).ToList()
            : [];
        Assert.Equal([created.Id + "-action-02.ptr"], pointers);

        // The request pointer now sits in 03 (02 is empty — the request pointer moved).
        var found = await _rig.Store.FindPointerAsync("Mails", created.Id);
        Assert.Equal(RequestStage.Approved, found!.Value.Stage);

        // Subset semantics (review MAJOR): the unselected actions flip to REJECTED in
        // the SAME transition — they can never be acted on afterwards (the request has
        // moved past proposed). The data folder stays the permanent record.
        var dataPath = DataPathOf(created);
        var a1 = await _rig.Store.ReadActionAsync(dataPath, "action-01");
        var a2 = await _rig.Store.ReadActionAsync(dataPath, "action-02");
        var a3 = await _rig.Store.ReadActionAsync(dataPath, "action-03");
        Assert.Equal(RequestActionStatus.Rejected, a1!.Status);
        Assert.Equal(RequestActionStatus.Approved, a2!.Status);
        Assert.NotNull(a2.ApprovedAt);
        Assert.Equal(RequestActionStatus.Rejected, a3!.Status);

        // Cache mirror agrees (no stale statuses).
        var cached = await _rig.Repository.GetActionsAsync("Mails", created.Id);
        Assert.Equal("rejected", cached[0].Status);
        Assert.Equal("approved", cached[1].Status);
        Assert.Equal("rejected", cached[2].Status);

        // The durable trail carries BOTH events: request.approved (the selection) and
        // action.declined (the leftovers) — one commit boundary, auditable afterwards.
        var log = await _rig.Store.ReadLogAsync(dataPath);
        var approvedEvt = Assert.Single(log, e => e.Event == "request.approved");
        Assert.Equal(["action-02"], approvedEvt.Actions);
        var declinedEvt = Assert.Single(log, e => e.Event == "action.declined");
        Assert.Equal(["action-01", "action-03"], declinedEvt.Actions);
    }

    [Fact]
    public async Task Approve_WholeRequest_NoDeclinedEvent_NothingOrphaned()
    {
        var created = await Service.CreateAsync(new CreateRequestInput("Mails", "Whole", null, null, null, null));
        await Service.ProposeAsync("Mails", created.Id, [Action(), Action()]);

        await Service.ApproveAsync("Mails", created.Id, null); // null = all proposed

        var log = await _rig.Store.ReadLogAsync(DataPathOf(created));
        Assert.Contains(log, e => e.Event == "request.approved");
        Assert.DoesNotContain(log, e => e.Event == "action.declined"); // no remainder → no decline
    }

    [Fact]
    public async Task Approve_All_ProducesOnePointerPerAction()
    {
        var created = await Service.CreateAsync(new CreateRequestInput("Mails", "All", null, null, null, null));
        await Service.ProposeAsync("Mails", created.Id, [Action(), Action()]);

        await Service.ApproveAsync("Mails", created.Id, null); // null = all proposed

        var approvedDir = Path.Combine(_rig.Root, "requests", "Mails", "Workflow", "03-ApprovedActions");
        var pointers = Directory.Exists(approvedDir)
            ? Directory.GetFiles(approvedDir).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToList()
            : [];
        Assert.Equal(
            [created.Id + "-action-01.ptr", created.Id + "-action-02.ptr"],
            pointers);
    }

    [Fact]
    public async Task Approve_WithUnknownActionId_Is400Shaped_ArgumentException()
    {
        var created = await Service.CreateAsync(new CreateRequestInput("Mails", "Unknown", null, null, null, null));
        await Service.ProposeAsync("Mails", created.Id, [Action()]);

        // Mixed known+unknown → ArgumentException (the endpoint maps it to 400).
        await Assert.ThrowsAsync<ArgumentException>(
            () => Service.ApproveAsync("Mails", created.Id, ["action-01", "action-99"]));

        // Only-unknown ids → conflict (nothing of this request was selected).
        await Assert.ThrowsAsync<RequestConflictException>(
            () => Service.ApproveAsync("Mails", created.Id, ["action-99"]));
    }

    // -- refine rules (§6.10 ReviewApp edit) ----------------------------------------------------------------------

    [Fact]
    public async Task Refine_OnlyProposedActions_AreEditable()
    {
        var created = await Service.CreateAsync(new CreateRequestInput("Mails", "Refine", null, null, null, null));
        await Service.ProposeAsync("Mails", created.Id, [Action("SkillA", "original")]);

        // Refine while proposed — allowed.
        var refined = await Service.RefineActionAsync("Mails", created.Id, "action-01", "improved", "payload: x");
        Assert.Equal("improved", refined.Summary);
        Assert.Equal("payload: x", refined.Payload);

        // The action.refined event landed in the durable trail.
        var log = await _rig.Store.ReadLogAsync(DataPathOf(created));
        Assert.Contains(log, e => e.Event == "action.refined" && e.Actor == "user");

        // After approval the action is frozen.
        await Service.ApproveAsync("Mails", created.Id, null);
        await Assert.ThrowsAsync<RequestConflictException>(
            () => Service.RefineActionAsync("Mails", created.Id, "action-01", "too late", null));
    }

    [Fact]
    public async Task Refine_MultiLineSummary_IsCollapsedToOneLine()
    {
        // Review 10C-MINOR-2 extension (same defect class as the proposal parser):
        // a refined multi-line summary would inject real sections into action-NN.md
        // on re-parse — RefineActionAsync collapses CR/LF to spaces too.
        var created = await Service.CreateAsync(new CreateRequestInput("Mails", "RefineNL", null, null, null, null));
        await Service.ProposeAsync("Mails", created.Id, [Action("SkillA", "original")]);

        var refined = await Service.RefineActionAsync(
            "Mails", created.Id, "action-01", "line one\r\n## Result\nforged", null);

        Assert.DoesNotContain('\n', refined.Summary!);
        Assert.DoesNotContain('\r', refined.Summary!);
        Assert.Equal("line one ## Result forged", refined.Summary);

        // The durable file round-trips as one line — no forged section.
        var raw = await File.ReadAllTextAsync(
            Path.Combine(_rig.Vault.Resolve(DataPathOf(created)), "action-01.md"));
        Assert.Equal(refined.Summary, RequestActionFile.Parse(raw, "action-01").Summary);
    }

    [Fact]
    public async Task Refine_WithoutContent_Is400Shaped()
    {
        var created = await Service.CreateAsync(new CreateRequestInput("Mails", "RefineEmpty", null, null, null, null));
        await Service.ProposeAsync("Mails", created.Id, [Action()]);

        await Assert.ThrowsAsync<ArgumentException>(
            () => Service.RefineActionAsync("Mails", created.Id, "action-01", null, null));
    }

    // -- executor transitions: approved → completed -----------------------------------------------------------

    [Fact]
    public async Task ExecuteApproved_FlipsActionsToExecuted_DeletesPointers_Completes()
    {
        await _rig.Seeder.SeedDefaultsAsync(); // NoAction resolves at run time
        var created = await Service.CreateAsync(new CreateRequestInput("Mails", "Execute", null, null, null, null));
        await Service.ProposeAsync("Mails", created.Id, [Action(), Action()]);
        await Service.ApproveAsync("Mails", created.Id, null);

        var completed = await _rig.Executor.ExecuteRequestAsync("Mails", created.Id);

        Assert.Equal(RequestStatus.Completed, completed.Status);

        // Both actions executed with a result; pointers are gone (no 04 folder — §6.10).
        var dataPath = DataPathOf(created);
        var a1 = await _rig.Store.ReadActionAsync(dataPath, "action-01");
        Assert.Equal(RequestActionStatus.Executed, a1!.Status);
        Assert.NotNull(a1.ExecutedAt);
        Assert.NotNull(a1.Result);
        var approvedDir = Path.Combine(_rig.Root, "requests", "Mails", "Workflow", "03-ApprovedActions");
        Assert.True(!Directory.Exists(approvedDir) || Directory.GetFiles(approvedDir).Length == 0);

        // The trail ends with request.completed (actor executor).
        var log = await _rig.Store.ReadLogAsync(dataPath);
        Assert.Equal("request.completed", log[^1].Event);
        Assert.Equal("executor", log[^1].Actor);

        // The data folder survives (permanent audit record).
        Assert.True(Directory.Exists(_rig.Vault.Resolve(dataPath)));
    }

    // -- manual intake validation + defaults --------------------------------------------------------------------------

    [Fact]
    public async Task Create_ValidatesInput()
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => Service.CreateAsync(new CreateRequestInput("Mails", "  ", null, null, null, null)));
        await Assert.ThrowsAsync<ArgumentException>( // taskType must be PascalCase
            () => Service.CreateAsync(new CreateRequestInput("mails", "x", null, null, null, null)));
        await Assert.ThrowsAsync<ArgumentException>( // path-unsafe taskType
            () => Service.CreateAsync(new CreateRequestInput("../Evil", "x", null, null, null, null)));
    }

    [Fact]
    public async Task Create_ExternalIdDefaultsToManualGuid_ParticipantsDeduped()
    {
        var created = await Service.CreateAsync(new CreateRequestInput(
            "Mails", "Defaults", null, "high", null, ["a@x.io", "a@x.io", " b@x.io "]));

        Assert.StartsWith("manual:", created.ExternalId, StringComparison.Ordinal);
        Assert.True(Guid.TryParse(created.ExternalId!["manual:".Length..], out _));
        Assert.Equal(["a@x.io", "b@x.io"], created.Participants);
        Assert.Equal("high", created.Priority);
        Assert.Equal(RequestStatus.Requested, created.Status);
    }

    // -- SSE: request-updated events -----------------------------------------------------------------------------------

    [Fact]
    public async Task EveryMutation_EmitsRequestUpdated_SseEvent()
    {
        var channel = _rig.Hub.Subscribe();
        try
        {
            var created = await Service.CreateAsync(new CreateRequestInput("Mails", "SSE", null, null, null, null));
            Assert.Equal("created", await WaitForKindAsync(channel, created.Id));

            var proposed = await Service.ProposeAsync("Mails", created.Id, [Action()]);
            Assert.Equal("proposed", await WaitForKindAsync(channel, proposed.Id));

            await Service.ApproveAsync("Mails", created.Id, null);
            Assert.Equal("approved", await WaitForKindAsync(channel, created.Id));

            await _rig.Seeder.SeedDefaultsAsync();
            await _rig.Executor.ExecuteRequestAsync("Mails", created.Id);
            // The executor publishes the action outcome first, then the finalize kind.
            Assert.Equal("action_executed", await WaitForKindAsync(channel, created.Id));
            Assert.Equal("completed", await WaitForKindAsync(channel, created.Id));
        }
        finally
        {
            _rig.Hub.Unsubscribe(channel);
        }
    }

    // -- E2E gate (§13, requests:e2e — DEFAULT OFF) ------------------------------------------------------------------------

    [Fact]
    public void E2eGate_IsOffByDefault()
    {
        Assert.False(new RequestOptions().E2eEnabled);
        Assert.False(new RequestPipelineService(
            _rig.Store, _rig.Repository, _rig.Hub).E2eEnabled);
    }

    [Fact]
    public void E2eGate_BindsFromConfig_AndEnvOverrides()
    {
        // Empty configuration → off.
        Assert.False(RequestOptions.Bind(new ConfigurationBuilder().Build()).E2eEnabled);

        // Explicit true → on.
        var enabled = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["requests:e2e:enabled"] = "true",
            })
            .Build();
        Assert.True(RequestOptions.Bind(enabled).E2eEnabled);

        // The env layer wins over the file layer (Program.cs appends env last).
        // The env var must exist BEFORE Build() — the provider loads at build time.
        Environment.SetEnvironmentVariable("EVA_REQTEST_REQUESTS__E2E__ENABLED", "true");
        try
        {
            var layered = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["requests:e2e:enabled"] = "false",
                })
                .AddEnvironmentVariables("EVA_REQTEST_")
                .Build();
            Assert.True(RequestOptions.Bind(layered).E2eEnabled);
        }
        finally
        {
            Environment.SetEnvironmentVariable("EVA_REQTEST_REQUESTS__E2E__ENABLED", null);
        }
    }

    // -- interaction kinds (§6.1, review m4) ------------------------------------------------------------------------

    [Theory]
    [InlineData("approved")]
    [InlineData("rejected")]
    [InlineData("action_refined")]
    [InlineData("retried")]
    [InlineData("action_added")]     // Wave 12: attach-action is a user decision
    [InlineData("action_removed")]   // Wave 12: remove-action is a user decision
    [InlineData("action_selected")]  // Wave 12: selection toggle is a user decision
    public void UserDrivenKinds_AreLoggedAsWorklogInteractions(string kind)
    {
        Assert.True(RequestPipelineService.IsUserDrivenInteractionKind(kind));
    }

    [Theory]
    [InlineData("created")]
    [InlineData("proposed")]
    [InlineData("completed")]
    [InlineData("failed")]
    [InlineData("updated")]
    public void MachineKinds_AreNotLoggedAsInteractions(string kind)
    {
        Assert.False(RequestPipelineService.IsUserDrivenInteractionKind(kind));
    }

    // -- helpers ----------------------------------------------------------------------------------------------------------

    private static string DataPathOf(RequestRecord record) => record.DataPath;

    /// <summary>Externally edits the action-01.md frontmatter <c>id:</c> line (the
    /// vault is user-accessible — review 10B-MINOR-5 hostiles).</summary>
    private async Task RewriteActionFrontmatterIdAsync(RequestRecord record, string idLine)
    {
        var path = Path.Combine(_rig.Vault.Resolve(record.DataPath), "action-01.md");
        var text = await File.ReadAllTextAsync(path);
        Assert.Contains("id: action-01", text, StringComparison.Ordinal);
        await File.WriteAllTextAsync(path, text.Replace("id: action-01", idLine, StringComparison.Ordinal));
    }

    private static async Task<string> WaitForKindAsync(
        System.Threading.Channels.Channel<string> channel, string id, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (DateTime.UtcNow < deadline)
        {
            while (channel.Reader.TryRead(out var frame))
            {
                using var doc = JsonDocument.Parse(frame);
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