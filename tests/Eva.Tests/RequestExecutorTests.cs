using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Skills;
using Microsoft.Extensions.Configuration;

namespace Eva.Tests;

/// <summary>
/// The real executor (Phase 10D-1, SPECS2 §7.3): runtime skill resolution → the §6.8
/// handler bridge (thin — handler validation stays authoritative), exponential-backoff
/// retries (max 5 attempts per action per run), permanent-failure bookkeeping
/// (status failed + Result + action.failed), the pointer rules (delete per terminal
/// action; finalize completed/failed when none remains), the _deadletter quarantine
/// (processing failures, N=3; missing data folder → immediate), bounded scan
/// parallelism, the manual-retry path (RetryFailedRequestAsync — the 10D-2 UI seam)
/// and the trigger-loop service. Hermetic rig style (no models, no processes); the
/// scripted-handler tests drive retry/backoff deterministically through a zero-delay
/// seam and a custom registry.
/// </summary>
public sealed class RequestExecutorTests : IDisposable
{
    private readonly RequestTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static string ApprovedDir(RequestTestRig rig) =>
        Path.Combine(rig.Root, "requests", "Mails", "Workflow", "03-ApprovedActions");

    private static string PointerPath(RequestTestRig rig, string requestId, string actionId) =>
        Path.Combine(ApprovedDir(rig), requestId + actionId.Replace("action-", "-action-") + ".ptr");

    private static string DataDir(RequestTestRig rig, RequestRecord record) =>
        rig.Vault.Resolve(record.DataPath);

    private async Task WriteScriptedSkillAsync(string implementedBy) =>
        await _rig.Vault.WriteRecordAsync("skills/Scripted/Skill.md", $"""
            ---
            name: Scripted
            purpose: test skill for the executor's retry paths
            whenToUse: tests
            taskTypes: [*]
            implementedBy: {implementedBy}
            ---

            # Skill: Scripted

            ## Input contract
            none

            ## Validation rules
            none

            ## Safety
            none
            """, "skills: write Scripted");

    /// <summary>An executor with a CUSTOM registry (scripted handler) on the rig's
    /// vault/pipeline — zero-delay backoff seam (deterministic retry tests).</summary>
    private RequestExecutorService BuildExecutor(IActionHandler handler) =>
        new(_rig.Store, _rig.Service, _rig.Discovery,
            new ActionHandlerRegistry([handler]),
            clock: () => _rig.Now, delay: (_, _) => Task.CompletedTask);

    /// <summary>Drives a request to approved with ONE scripted-skill action and
    /// returns its pointer stem.</summary>
    private async Task<RequestRecord> ProposeAndApproveAsync(string skill = "Scripted", string? summary = "do it")
    {
        var record = await _rig.CreateAsync();
        await _rig.Service.ProposeAsync("Mails", record.Id, [new ProposeActionInput(skill, summary)]);
        await _rig.Service.ApproveAsync("Mails", record.Id, null);
        return record;
    }

    // -- happy path: the §6.8 handler runs for real ---------------------------------------------------------

    [Fact]
    public async Task HappyPath_TodoCreateHandler_Runs_TodoVisibleInStore()
    {
        await _rig.Seeder.SeedDefaultsAsync();
        var record = await _rig.CreateAsync("Mails", "Create a todo");
        await _rig.Service.ProposeAsync("Mails", record.Id,
        [new ProposeActionInput("todo.create", "Follow-up work",
            "title: Ship the report\nbody: from the request pipeline\nproject: Eva")]);
        await _rig.Service.ApproveAsync("Mails", record.Id, null);

        var completed = await _rig.Executor.ExecuteRequestAsync("Mails", record.Id);

        Assert.Equal(RequestStatus.Completed, completed.Status);

        // The todo is VISIBLE through the production todo surface (Wave 5a: the todo
        // IS a ToDo request — the facade reads it back; the legacy proposal stores
        // stay untouched).
        var todos = await _rig.Facade.ListAsync(null, null, null, null, default);
        var todo = Assert.Single(todos);
        Assert.Equal("Ship the report", todo.Title);
        Assert.Equal("Eva", todo.Project);

        // The action file carries executedAt + the handler's Result.
        var action = await _rig.Store.ReadActionAsync(record.DataPath, "action-01");
        Assert.Equal(RequestActionStatus.Executed, action!.Status);
        Assert.NotNull(action.ExecutedAt);
        Assert.Contains("Todo created", action.Result, StringComparison.Ordinal);

        // The trail: action.executed (actor executor) … request.completed last.
        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        Assert.Contains(log, e => e.Event == "action.executed" && e.Actor == "executor" &&
            e.Action == "action-01");
        Assert.Equal("request.completed", log[^1].Event);
        Assert.Equal("executor", log[^1].Actor);

        // No pointer anywhere (no 04 folder — §6.10); the data folder survives.
        Assert.Null(await _rig.Store.FindPointerAsync("Mails", record.Id));
        Assert.True(Directory.Exists(DataDir(_rig, record)));
    }

    [Fact]
    public async Task Idempotence_OrphanPointer_IsDropped_NeverReRun()
    {
        await _rig.Seeder.SeedDefaultsAsync();
        var record = await _rig.CreateAsync("Mails", "Orphan");
        await _rig.Service.ProposeAsync("Mails", record.Id,
            [new ProposeActionInput("todo.create", "Once", "title: Only once")]);
        await _rig.Service.ApproveAsync("Mails", record.Id, null);
        await _rig.Executor.ExecuteRequestAsync("Mails", record.Id);

        // Re-add the (now orphaned) action pointer — a crash window or an external
        // re-add. The executor must NEVER re-run the terminal action.
        var orphan = PointerPath(_rig, record.Id, "action-01");
        await File.WriteAllTextAsync(orphan,
            RequestVaultStore.CanonicalPointerContent(record.DataPath) + "\n");

        var outcome = await _rig.Executor.ExecutePointerAsync("Mails", record.Id + "-action-01");

        Assert.Equal(ExecuteOutcomeStatus.Skipped, outcome.Status);
        Assert.Contains("orphan", outcome.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(orphan)); // the leftover is cleaned up
        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        Assert.Single(log, e => e.Event == "action.executed");
        Assert.Single(log, e => e.Event == "request.completed");
        var todos = await _rig.Facade.ListAsync(null, null, null, null, default);
        Assert.Single(todos); // ran exactly once
    }

    // -- SPECS2 §7.3: transient failures retry with backoff, permanent fails are terminal --------------

    [Theory]
    [InlineData("log.jsonl", true)]
    [InlineData("action-01.md", false)]
    public async Task Scan_RecoversInterruptedExecutionApply_WithoutRepeatingTheHandler(
        string failingFile, bool actionAlreadyTerminal)
    {
        var failNextWrite = false;
        using var rig = new RequestTestRig(beforeDurableWrite: (path, _) =>
        {
            if (failNextWrite && Path.GetFileName(path) == failingFile)
            {
                failNextWrite = false;
                throw new UnauthorizedAccessException("simulated Windows sharing failure");
            }
            return Task.CompletedTask;
        });
        await rig.Seeder.SeedDefaultsAsync();
        var record = await rig.CreateAsync();
        await rig.Service.ProposeAsync("Mails", record.Id,
            [new ProposeActionInput("text.copy", "Copy the fixture", "text: synthetic")]);
        await rig.Service.ApproveAsync("Mails", record.Id, null);
        var handlerCalls = 0;
        var handler = new ScriptedHandler("text.copy", _ =>
        {
            handlerCalls++;
            return new ActionOutcome(true, ResultText: "Synthetic write succeeded");
        });
        var executor = new RequestExecutorService(rig.Store, rig.Service, rig.Discovery,
            new ActionHandlerRegistry([handler]), clock: () => rig.Now);
        var pointer = PointerPath(rig, record.Id, "action-01");
        failNextWrite = true;

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            executor.ExecutePointerAsync("Mails", record.Id + "-action-01"));
        Assert.Equal(1, handlerCalls);
        Assert.True(File.Exists(pointer));
        Assert.Equal(actionAlreadyTerminal ? RequestActionStatus.Executed : RequestActionStatus.Approved,
            (await rig.Store.ReadActionAsync(record.DataPath, "action-01"))!.Status);
        Assert.DoesNotContain(await rig.Store.ReadLogAsync(record.DataPath), e => e.Event == "action.executed");

        rig.Now = rig.Now.AddMinutes(1);
        var recovered = Assert.Single(await executor.ScanAndExecuteAsync());
        Assert.Equal(actionAlreadyTerminal ? ExecuteOutcomeStatus.Skipped : ExecuteOutcomeStatus.Executed, recovered.Status);
        Assert.Equal(0, recovered.Attempts);
        Assert.Equal(1, handlerCalls);
        Assert.Equal(RequestStatus.Completed, recovered.Record!.Status);
        Assert.Equal(RequestStatus.Completed, (await rig.Service.GetAsync("Mails", record.Id))!.Request.Status);
        Assert.Equal("completed", (await rig.Repository.GetAsync("Mails", record.Id))!.Status);
        Assert.False(File.Exists(pointer));
        Assert.Empty(await executor.ScanAndExecuteAsync());

        var log = await rig.Store.ReadLogAsync(record.DataPath);
        var evt = Assert.Single(log, e => e.Event == "action.executed");
        Assert.Equal("Synthetic write succeeded", evt.Result);
        Assert.Equal(rig.Now.AddMinutes(-1), evt.At);
        Assert.Equal("request.completed", log[^1].Event);
    }

    [Fact]
    public async Task Scan_RecoversFailedTerminalAction_WithoutDuplicatingExistingAudit()
    {
        var record = await ProposeAndApproveAsync();
        var action = (await _rig.Store.ReadActionAsync(record.DataPath, "action-01"))!;
        await _rig.Store.WriteActionAsync(record.DataPath,
            action with { Status = RequestActionStatus.Failed, Result = "Synthetic failure" }, "test fixture");
        await _rig.Store.AppendLogEventAsync(record.DataPath,
            RequestLogEvent.ActionFailed(_rig.Now, action.Id, "Synthetic failure", 1), "test fixture");

        var recovered = Assert.Single(await _rig.Executor.ScanAndExecuteAsync());

        Assert.Equal(0, recovered.Attempts);
        Assert.Equal(RequestStatus.Failed, recovered.Record!.Status);
        Assert.False(File.Exists(PointerPath(_rig, record.Id, action.Id)));
        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        Assert.Single(log, e => e.Event == "action.failed");
        Assert.Equal("request.failed", log[^1].Event);
        Assert.Equal(new[] { action.Id }, log[^1].Actions);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("contradictory")]
    public async Task TerminalPointer_WithInvalidMetadata_UsesDeadLetterBudget(string scenario)
    {
        var record = await ProposeAndApproveAsync();
        var action = (await _rig.Store.ReadActionAsync(record.DataPath, "action-01"))!;
        await _rig.Store.WriteActionAsync(record.DataPath,
            action with { Status = RequestActionStatus.Failed, Result = "Synthetic result" }, "test fixture");
        var metadata = _rig.Vault.Resolve($"{record.DataPath}/metadata.json");
        if (scenario == "missing")
            File.Delete(metadata);
        else if (scenario == "malformed")
            await File.WriteAllTextAsync(metadata, "not valid JSON");
        else
            await _rig.Store.UpdateMetadataAsync(record.DataPath,
                r => r with { Status = RequestStatus.Completed }, "test fixture");

        for (var i = 1; i <= RequestExecutorService.DeadLetterAfter; i++)
        {
            var pass = Assert.Single(await _rig.Executor.ScanAndExecuteAsync());
            Assert.Equal(i == RequestExecutorService.DeadLetterAfter
                ? ExecuteOutcomeStatus.DeadLettered : ExecuteOutcomeStatus.ProcessingFailed, pass.Status);
            Assert.Equal(0, pass.Attempts);
            Assert.Contains("metadata.json", pass.Detail);
        }

        Assert.False(File.Exists(PointerPath(_rig, record.Id, action.Id)));
        Assert.True(File.Exists(Path.Combine(ApprovedDir(_rig), "_deadletter", record.Id + "-action-01.ptr")));
        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        Assert.Equal(RequestExecutorService.DeadLetterAfter, log.Count(e => e.Event == "action.processing_failed"));
        Assert.DoesNotContain(log, e => e.Event == "request.completed");
    }

    [Fact]
    public async Task ApplyExecution_ActionEditedAfterHashValidation_QuarantinesWithoutOverwritingOrRepeating()
    {
        var editBeforeApply = false;
        using var rig = new RequestTestRig(beforeDurableWrite: async (path, ct) =>
        {
            if (editBeforeApply && Path.GetFileName(path) == "action-01.md")
            {
                editBeforeApply = false;
                await File.AppendAllTextAsync(path, "\nConcurrent vault edit\n", ct);
            }
        });
        await rig.Seeder.SeedDefaultsAsync();
        var record = await rig.CreateAsync();
        await rig.Service.ProposeAsync("Mails", record.Id,
            [new ProposeActionInput("text.copy", "Copy the fixture", "text: synthetic")]);
        await rig.Service.ApproveAsync("Mails", record.Id, null);
        var handlerCalls = 0;
        var handler = new ScriptedHandler("text.copy", _ =>
        {
            handlerCalls++;
            return new ActionOutcome(true, ResultText: "Synthetic write succeeded");
        });
        var executor = new RequestExecutorService(rig.Store, rig.Service, rig.Discovery,
            new ActionHandlerRegistry([handler]), clock: () => rig.Now);
        editBeforeApply = true;

        for (var i = 1; i <= RequestExecutorService.DeadLetterAfter; i++)
        {
            var pass = Assert.Single(await executor.ScanAndExecuteAsync());
            Assert.Equal(i == RequestExecutorService.DeadLetterAfter
                ? ExecuteOutcomeStatus.DeadLettered : ExecuteOutcomeStatus.ProcessingFailed, pass.Status);
            Assert.Equal(1, handlerCalls);
        }

        Assert.False(File.Exists(PointerPath(rig, record.Id, "action-01")));
        Assert.True(File.Exists(Path.Combine(ApprovedDir(rig), "_deadletter", record.Id + "-action-01.ptr")));
        Assert.Contains("Concurrent vault edit", await rig.Store.ReadDataFileAsync(record.DataPath, "action-01.md"));
        Assert.Equal(RequestActionStatus.Approved,
            (await rig.Store.ReadActionAsync(record.DataPath, "action-01"))!.Status);
        Assert.DoesNotContain(await rig.Store.ReadLogAsync(record.DataPath), e => e.Event == "action.executed");
    }

    [Fact]
    public async Task TransientFailures_RetryWithBackoff_Max5_SucceedsOnThirdAttempt()
    {
        await WriteScriptedSkillAsync("scripted");
        var handler = new ScriptedHandler("scripted", n => n < 3
            ? new ActionOutcome(false, Error: $"transient boom {n}")
            : new ActionOutcome(true, ResultText: "third time works"));
        var executor = BuildExecutor(handler);
        var record = await ProposeAndApproveAsync();

        var outcome = await executor.ExecutePointerAsync("Mails", record.Id + "-action-01");

        Assert.Equal(ExecuteOutcomeStatus.Executed, outcome.Status);
        Assert.Equal(3, outcome.Attempts);
        Assert.Equal(3, handler.Calls); // exactly the failed attempts + the success

        var action = await _rig.Store.ReadActionAsync(record.DataPath, "action-01");
        Assert.Equal(RequestActionStatus.Executed, action!.Status);
        Assert.Equal("third time works", action.Result);

        // The audit trail: two action.retry lines (the retried failures), then the
        // terminal action.executed with the attempt count.
        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        Assert.Equal(2, log.Count(e => e.Event == "action.retry" && e.Actor == "executor"));
        Assert.Contains(log, e => e.Event == "action.executed" && e.Detail == "attempts=3");
        Assert.Equal(RequestStatus.Completed, (await _rig.Service.GetAsync("Mails", record.Id))!.Request.Status);
    }

    [Fact]
    public async Task PermanentFailure_ExhaustsFiveAttempts_ActionFailed_RequestFailed_PointerGone()
    {
        await WriteScriptedSkillAsync("scripted");
        var handler = new ScriptedHandler("scripted", _ => new ActionOutcome(false, Error: "always broken"));
        var executor = BuildExecutor(handler);
        var record = await ProposeAndApproveAsync();

        var outcome = await executor.ExecutePointerAsync("Mails", record.Id + "-action-01");

        Assert.Equal(ExecuteOutcomeStatus.Failed, outcome.Status);
        Assert.Equal(RequestExecutorService.MaxActionAttempts, outcome.Attempts);
        Assert.Equal(5, handler.Calls); // max 5 attempts per action per run — never more

        var action = await _rig.Store.ReadActionAsync(record.DataPath, "action-01");
        Assert.Equal(RequestActionStatus.Failed, action!.Status);
        Assert.Null(action.ExecutedAt); // never executed successfully
        Assert.Equal("always broken", action.Result); // the error rides the Result section

        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        Assert.Equal(4, log.Count(e => e.Event == "action.retry")); // attempts 1-4 were retried
        Assert.Contains(log, e => e.Event == "action.failed" &&
            e.Detail == "attempts=5" && e.Result == "always broken");
        Assert.Contains(log, e => e.Event == "request.failed" && e.Actor == "executor");

        // Single action → all terminal → the request finalizes FAILED (SPECS2 §7.3),
        // the pointer is gone, the data folder stays as the audit record.
        Assert.Equal(RequestStatus.Failed, outcome.Record!.Status);
        Assert.Null(await _rig.Store.FindPointerAsync("Mails", record.Id));
        Assert.True(Directory.Exists(DataDir(_rig, record)));
    }

    [Fact]
    public async Task ResolveFailure_UnregisteredHandler_FailsImmediately_NoHandlerCall_NoRetry()
    {
        // implementedBy points at a handler id nobody registered (§6.8) — deterministic
        // (retrying cannot help): immediate permanent failure, the handler never runs.
        await WriteScriptedSkillAsync("ghost.handler");
        var handler = new ScriptedHandler("scripted", _ => new ActionOutcome(true, ResultText: "never"));
        var executor = BuildExecutor(handler);
        var record = await ProposeAndApproveAsync();

        var outcome = await executor.ExecutePointerAsync("Mails", record.Id + "-action-01");

        Assert.Equal(ExecuteOutcomeStatus.Failed, outcome.Status);
        Assert.Equal(1, outcome.Attempts);
        Assert.Equal(0, handler.Calls);
        Assert.Contains("unregistered handler", outcome.Detail, StringComparison.Ordinal);

        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        Assert.DoesNotContain(log, e => e.Event == "action.retry"); // no backoff for deterministic failures
        Assert.Equal(RequestStatus.Failed, outcome.Record!.Status);
    }

    [Fact]
    public async Task ResolveFailure_UndiscoveredSkill_FailsImmediately()
    {
        // The skill contract vanished (folder deleted/renamed externally) — the executor
        // resolves at RUN TIME (§6.10), so the action fails with an actionable detail.
        await WriteScriptedSkillAsync("scripted"); // the contract exists but…
        var executor = BuildExecutor(new ScriptedHandler("scripted", _ => new ActionOutcome(true, ResultText: "x")));
        var record = await ProposeAndApproveAsync(skill: "GhostSkill"); // …the action names a different skill

        var outcome = await executor.ExecutePointerAsync("Mails", record.Id + "-action-01");

        Assert.Equal(ExecuteOutcomeStatus.Failed, outcome.Status);
        Assert.Equal(1, outcome.Attempts);
        Assert.Contains("not discovered", outcome.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoAction_ExecutesWithoutHandlerCall()
    {
        await _rig.Seeder.SeedDefaultsAsync(); // NoAction ships as a built-in contract
        var record = await _rig.CreateAsync("Mails", "Nothing to do");
        await _rig.Service.ProposeAsync("Mails", record.Id, [new ProposeActionInput("NoAction", "sentinel")]);
        await _rig.Service.ApproveAsync("Mails", record.Id, null);

        var outcome = await _rig.Executor.ExecutePointerAsync("Mails", record.Id + "-action-01");

        Assert.Equal(ExecuteOutcomeStatus.Executed, outcome.Status);
        var action = await _rig.Store.ReadActionAsync(record.DataPath, "action-01");
        Assert.Contains("NoAction", action!.Result, StringComparison.Ordinal);
        Assert.Equal(RequestStatus.Completed, outcome.Record!.Status);
    }

    // -- pointer rules: the request finalizes only when NO approved action remains ---------------------

    [Fact]
    public async Task PointerRule_PendingAction_KeepsRequestApproved_FinalizeOnlyWhenAllTerminal()
    {
        await WriteScriptedSkillAsync("scripted");
        // Calls 1-5 fail (action-01 → permanent failure), call 6+ succeed (action-02).
        var handler = new ScriptedHandler("scripted", n => n <= 5
            ? new ActionOutcome(false, Error: "first action is doomed")
            : new ActionOutcome(true, ResultText: "second action works"));
        var executor = BuildExecutor(handler);

        var record = await _rig.CreateAsync("Mails", "Two actions");
        await _rig.Service.ProposeAsync("Mails", record.Id,
            [new ProposeActionInput("Scripted", "first"), new ProposeActionInput("Scripted", "second")]);
        await _rig.Service.ApproveAsync("Mails", record.Id, null);

        // Action-01 fails permanently — but action-02 is still pending: the request
        // stays APPROVED, only the failed action's pointer leaves 03.
        var first = await executor.ExecutePointerAsync("Mails", record.Id + "-action-01");
        Assert.Equal(ExecuteOutcomeStatus.Failed, first.Status);
        Assert.Equal(RequestStatus.Approved, first.Record!.Status);
        Assert.False(File.Exists(PointerPath(_rig, record.Id, "action-01")));
        Assert.True(File.Exists(PointerPath(_rig, record.Id, "action-02"))); // stays for the next pass

        // Action-02 succeeds — now all actions are terminal with ≥1 failed → FAILED.
        var second = await executor.ExecutePointerAsync("Mails", record.Id + "-action-02");
        Assert.Equal(ExecuteOutcomeStatus.Executed, second.Status);
        Assert.Equal(RequestStatus.Failed, second.Record!.Status);
        Assert.Null(await _rig.Store.FindPointerAsync("Mails", record.Id));

        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        Assert.Contains(log, e => e.Event == "request.failed");
        Assert.DoesNotContain(log, e => e.Event == "request.completed");
    }

    [Fact]
    public async Task BackoffSchedule_FiveAttempts_Delay1_2_4_8Seconds()
    {
        // Review 10D-m1: the backoff SCHEDULE itself (not just the zero-delay seam) —
        // a recording delay seam asserts the exponential 1→2→4→8 s between the five
        // attempts (four delays; no sleep after the terminal one).
        await WriteScriptedSkillAsync("scripted");
        var delays = new List<TimeSpan>();
        var handler = new ScriptedHandler("scripted", _ => new ActionOutcome(false, Error: "always broken"));
        var executor = new RequestExecutorService(_rig.Store, _rig.Service, _rig.Discovery,
            new ActionHandlerRegistry([handler]),
            clock: () => _rig.Now,
            delay: (ts, _) => { delays.Add(ts); return Task.CompletedTask; });
        var record = await ProposeAndApproveAsync();

        var outcome = await executor.ExecutePointerAsync("Mails", record.Id + "-action-01");

        Assert.Equal(ExecuteOutcomeStatus.Failed, outcome.Status);
        Assert.Equal(5, handler.Calls); // the attempts ran; only the SCHEDULE is asserted
        Assert.Equal(new[]
        {
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8),
        }, delays);
    }

    [Fact]
    public async Task Superseded_PointerRemovedMidLeg_ApplyConflicts_Skipped_NoClobber()
    {
        // Review 10D-m2: the state changed between the leg and the gated apply — a
        // parallel pass or a human consumed/moved the pointer mid-leg. The apply must
        // REFUSE (409-shaped conflict inside ApplyExecutionAsync → the executor maps it
        // to Skipped/superseded); the side effect already ran, the vault state wins.
        await WriteScriptedSkillAsync("scripted");
        string? pointerPath = null;
        var handler = new ScriptedHandler("scripted", _ =>
        {
            if (pointerPath is not null)
                File.Delete(pointerPath); // consume the pointer mid-leg
            return new ActionOutcome(true, ResultText: "side effect ran");
        });
        var executor = BuildExecutor(handler);
        var record = await ProposeAndApproveAsync();
        pointerPath = PointerPath(_rig, record.Id, "action-01");

        var outcome = await executor.ExecutePointerAsync("Mails", record.Id + "-action-01");

        Assert.Equal(ExecuteOutcomeStatus.Skipped, outcome.Status);
        Assert.StartsWith("superseded", outcome.Detail, StringComparison.Ordinal);
        Assert.Equal(1, handler.Calls); // the leg ran exactly once

        // No clobber: the action is still APPROVED (the apply refused before writing),
        // the pointer is gone (the handler removed it), the request is still approved.
        var action = await _rig.Store.ReadActionAsync(record.DataPath, "action-01");
        Assert.Equal(RequestActionStatus.Approved, action!.Status);
        Assert.Null(await _rig.Store.FindPointerAsync("Mails", record.Id));
        Assert.Equal(RequestStatus.Approved,
            (await _rig.Service.GetAsync("Mails", record.Id))!.Request.Status);

        // No terminal audit line for a superseded apply (the log carries nothing the
        // refused transition did not do).
        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        Assert.DoesNotContain(log, e => e.Event is "action.executed" or "action.failed");
    }

    // -- _deadletter: pointers that repeatedly fail PROCESSING (not action failures) ----------------------

    [Fact]
    public async Task DeadLetter_MissingActionFile_MovesAfterThreePasses()
    {
        await _rig.Seeder.SeedDefaultsAsync();
        var record = await _rig.CreateAsync("Mails", "Corrupt");
        await _rig.Service.ProposeAsync("Mails", record.Id, [new ProposeActionInput("NoAction", "x")]);
        await _rig.Service.ApproveAsync("Mails", record.Id, null);

        // The action file disappears (corrupt/unreadable vault state — a PROCESSING
        // failure, not an action failure).
        File.Delete(Path.Combine(DataDir(_rig, record), "action-01.md"));

        var pass1 = await _rig.Executor.ExecutePointerAsync("Mails", record.Id + "-action-01");
        Assert.Equal(ExecuteOutcomeStatus.ProcessingFailed, pass1.Status);
        Assert.True(File.Exists(PointerPath(_rig, record.Id, "action-01"))); // still in 03

        var pass2 = await _rig.Executor.ExecutePointerAsync("Mails", record.Id + "-action-01");
        Assert.Equal(ExecuteOutcomeStatus.ProcessingFailed, pass2.Status);

        var pass3 = await _rig.Executor.ExecutePointerAsync("Mails", record.Id + "-action-01");
        Assert.Equal(ExecuteOutcomeStatus.DeadLettered, pass3.Status); // DeadLetterAfter = 3

        // The pointer now sits in 03-ApprovedActions/_deadletter/ (inert — no scanner
        // descends into the subfolder); 03 itself is clean.
        var deadLetter = Path.Combine(ApprovedDir(_rig), "_deadletter", record.Id + "-action-01.ptr");
        Assert.True(File.Exists(deadLetter));
        Assert.False(File.Exists(PointerPath(_rig, record.Id, "action-01")));

        // The budget lives in log.jsonl (sidecar-free, the proposer precedent).
        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        Assert.Equal(3, log.Count(e => e.Event == "action.processing_failed" &&
            e.Action == "action-01"));
    }

    [Fact]
    public async Task DeadLetter_MissingDataFolder_QuarantinesImmediately()
    {
        await _rig.Seeder.SeedDefaultsAsync();
        var record = await _rig.CreateAsync("Mails", "No data folder");
        await _rig.Service.ProposeAsync("Mails", record.Id, [new ProposeActionInput("NoAction", "x")]);
        await _rig.Service.ApproveAsync("Mails", record.Id, null);

        // The whole data folder is gone — there is no log.jsonl to count against, so
        // the pointer quarantines on the FIRST pass (writing log.jsonl into a missing
        // folder would recreate a half-folder without metadata.json).
        Directory.Delete(DataDir(_rig, record), recursive: true);

        var outcome = await _rig.Executor.ExecutePointerAsync("Mails", record.Id + "-action-01");

        Assert.Equal(ExecuteOutcomeStatus.DeadLettered, outcome.Status);
        var deadLetter = Path.Combine(ApprovedDir(_rig), "_deadletter", record.Id + "-action-01.ptr");
        Assert.True(File.Exists(deadLetter));
        Assert.False(File.Exists(PointerPath(_rig, record.Id, "action-01")));
    }

    // -- scan: grouped per request, bounded parallelism, single-flight ------------------------------------------

    [Fact]
    public async Task Scan_ProcessesAllPointers_GroupedPerRequest()
    {
        await _rig.Seeder.SeedDefaultsAsync();
        var r1 = await _rig.CreateAsync("Mails", "Scan one");
        await _rig.Service.ProposeAsync("Mails", r1.Id, [new ProposeActionInput("NoAction", "a")]);
        await _rig.Service.ApproveAsync("Mails", r1.Id, null);
        var r2 = await _rig.CreateAsync("Mails", "Scan two");
        await _rig.Service.ProposeAsync("Mails", r2.Id, [new ProposeActionInput("NoAction", "b")]);
        await _rig.Service.ApproveAsync("Mails", r2.Id, null);

        var outcomes = await _rig.Executor.ScanAndExecuteAsync();

        Assert.Equal(2, outcomes.Count);
        Assert.All(outcomes, o => Assert.Equal(ExecuteOutcomeStatus.Executed, o.Status));
        Assert.Equal(RequestStatus.Completed, (await _rig.Service.GetAsync("Mails", r1.Id))!.Request.Status);
        Assert.Equal(RequestStatus.Completed, (await _rig.Service.GetAsync("Mails", r2.Id))!.Request.Status);
    }

    // -- the manual retry path (10D-2 ReviewApp seam) ---------------------------------------------------------------

    [Fact]
    public async Task ManualRetry_FailedRequest_RecreatesPointers_RerunsToCompleted()
    {
        await WriteScriptedSkillAsync("scripted");
        // Calls 1-5 fail (the first run exhausts the budget), call 6+ succeed.
        var handler = new ScriptedHandler("scripted", n => n <= 5
            ? new ActionOutcome(false, Error: "doomed for now")
            : new ActionOutcome(true, ResultText: "works on retry"));
        var executor = BuildExecutor(handler);
        var record = await ProposeAndApproveAsync();

        var failed = await executor.ExecuteRequestAsync("Mails", record.Id);
        Assert.Equal(RequestStatus.Failed, failed.Status);
        Assert.Null(await _rig.Store.FindPointerAsync("Mails", record.Id)); // terminal: pointers gone

        // The manual retry: failed → approved, the action flips back, the pointers are
        // RE-CREATED, request.retried lands in the trail (actor user).
        var retried = await _rig.Service.RetryFailedRequestAsync("Mails", record.Id);
        Assert.Equal(RequestStatus.Approved, retried.Status);

        var action = await _rig.Store.ReadActionAsync(record.DataPath, "action-01");
        Assert.Equal(RequestActionStatus.Approved, action!.Status);
        Assert.Null(action.ExecutedAt); // reset — the re-run writes them fresh
        Assert.Null(action.Result);

        Assert.True(File.Exists(PointerPath(_rig, record.Id, "action-01"))); // pointer re-created in 03
        var log = await _rig.Store.ReadLogAsync(record.DataPath);
        Assert.Contains(log, e => e.Event == "request.retried" && e.Actor == "user");

        // The re-run succeeds → completed.
        var done = await executor.ExecuteRequestAsync("Mails", record.Id);
        Assert.Equal(RequestStatus.Completed, done.Status);
        Assert.Equal(6, handler.Calls);
        Assert.Null(await _rig.Store.FindPointerAsync("Mails", record.Id));
    }

    [Fact]
    public async Task ManualRetry_OnlyFromFailed_OtherStatusesAre409Shaped()
    {
        await _rig.Seeder.SeedDefaultsAsync();
        var record = await _rig.CreateAsync("Mails", "Not failed");
        await _rig.Service.ProposeAsync("Mails", record.Id, [new ProposeActionInput("NoAction", "x")]);

        await Assert.ThrowsAsync<RequestConflictException>(
            () => _rig.Service.RetryFailedRequestAsync("Mails", record.Id)); // proposed — not retryable

        await _rig.Service.ApproveAsync("Mails", record.Id, null);
        await _rig.Executor.ExecuteRequestAsync("Mails", record.Id); // → completed

        await Assert.ThrowsAsync<RequestConflictException>(
            () => _rig.Service.RetryFailedRequestAsync("Mails", record.Id)); // completed — not retryable
    }

    // -- the trigger loop service (mirrors RequestProposerLoopService) ----------------------------------------------

    [Fact]
    public void LoopService_ClampsTheConfiguredInterval()
    {
        Assert.Equal(TimeSpan.FromSeconds(10),
            new RequestExecutorLoopService(_rig.Executor).Tick); // default
        Assert.Equal(TimeSpan.FromSeconds(1),
            new RequestExecutorLoopService(_rig.Executor, scanSeconds: 0).Tick); // clamped up
        Assert.Equal(TimeSpan.FromSeconds(3600),
            new RequestExecutorLoopService(_rig.Executor, scanSeconds: 999999).Tick); // clamped down
    }

    [Fact]
    public async Task LoopService_ScanOnce_DelegatesToTheScanPass()
    {
        await _rig.Seeder.SeedDefaultsAsync();
        var record = await _rig.CreateAsync("Mails", "Loop once");
        await _rig.Service.ProposeAsync("Mails", record.Id, [new ProposeActionInput("NoAction", "x")]);
        await _rig.Service.ApproveAsync("Mails", record.Id, null);

        await new RequestExecutorLoopService(_rig.Executor).ScanOnceAsync();

        Assert.Equal(RequestStatus.Completed,
            (await _rig.Service.GetAsync("Mails", record.Id))!.Request.Status);
    }

    [Fact]
    public async Task LoopService_DisabledFlag_NeverScans()
    {
        // The kill-switch (requests:executeLoop:enabled=false — the test factory uses
        // it): the service stays registered but never runs a pass, so an approved
        // action is never auto-executed behind a test's back.
        await _rig.Seeder.SeedDefaultsAsync();
        var record = await _rig.CreateAsync("Mails", "Disabled loop");
        await _rig.Service.ProposeAsync("Mails", record.Id, [new ProposeActionInput("NoAction", "x")]);
        await _rig.Service.ApproveAsync("Mails", record.Id, null);

        var loop = new RequestExecutorLoopService(_rig.Executor, scanSeconds: 1, enabled: false);
        await loop.StartAsync(CancellationToken.None);
        await Task.Delay(TimeSpan.FromSeconds(2)); // several ticks would fire if enabled
        await loop.StopAsync(CancellationToken.None);

        // Untouched: still approved, the pointer still in 03.
        Assert.NotNull(await _rig.Store.FindPointerAsync("Mails", record.Id));
        var action = await _rig.Store.ReadActionAsync(record.DataPath, "action-01");
        Assert.Equal(RequestActionStatus.Approved, action!.Status);
    }

    [Fact]
    public void RequestOptions_BindsTheExecutorSettings()
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["requests:executeScanSeconds"] = "45",
            })
            .Build();
        var options = RequestOptions.Bind(config);
        Assert.Equal(45, options.ExecuteScanSeconds);
        Assert.True(options.ExecuteLoopEnabled); // live by default

        // Out-of-range / missing values fall back to the defaults.
        var bad = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["requests:executeScanSeconds"] = "0",
            })
            .Build();
        Assert.Equal(10, RequestOptions.Bind(bad).ExecuteScanSeconds);

        // The loop kill-switch: only an explicit false disables.
        var disabled = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["requests:executeLoop:enabled"] = "false",
            })
            .Build();
        Assert.False(RequestOptions.Bind(disabled).ExecuteLoopEnabled);
    }

    // -- the scripted handler (deterministic retry/backoff driver) ---------------------------------------------------

    private sealed class ScriptedHandler : IActionHandler
    {
        private readonly Func<int, ActionOutcome> _script;
        private int _calls;

        public ScriptedHandler(string id, Func<int, ActionOutcome> script)
        {
            Id = id;
            _script = script;
        }

        public string Id { get; }
        public int Calls => Volatile.Read(ref _calls);

        public Task<ActionOutcome> ExecuteAsync(ActionProposal proposal, CancellationToken ct = default)
        {
            var n = Interlocked.Increment(ref _calls);
            return Task.FromResult(_script(n));
        }
    }
}
