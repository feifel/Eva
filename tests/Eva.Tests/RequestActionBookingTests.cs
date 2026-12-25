using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Requests;

namespace Eva.Tests;

/// <summary>
/// Wave 5a review MAJOR-2: the direct execution seam (<see cref="RequestActionExecutionService"/>
/// — chat confirmation + reminder sweep) runs its handler leg OUTSIDE the pipeline
/// transition gate, and its per-(taskType, requestId, actionId) single-flight does NOT
/// share with the 03-scanner executor's scan gate. The fix: the outcome booking goes
/// through the GATED <see cref="RequestPipelineService.BookActionOutcomeAsync"/>, which
/// reloads record + action FRESH under the gate and re-validates (action still
/// <c>proposed</c>, request not <c>rejected</c>) — superseded → the booking is SKIPPED
/// with an honest warning (the side effect already happened; never clobber).
///
/// The tests drive the REAL seams on <see cref="TodoTestRig"/> with the gated
/// clipboard as the deterministic race control (no sleeps): the handler leg parks
/// inside <c>CopyAsync</c> until the test releases it, so every interleaving step is
/// ordered by the test, not by the scheduler.
/// </summary>
public sealed class RequestActionBookingTests : IDisposable
{
    private readonly TodoTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    /// <summary>A born-proposed <c>ToDo</c> request with ONE proposed text.copy action
    /// (pipeline-level construction — the direct seam is request-level, the facade is
    /// not involved). Returns (requestId, actionId).</summary>
    private async Task<(string RequestId, string ActionId)> CreateProposedAsync()
    {
        var created = await _rig.Requests.CreateAsync(
            new CreateRequestInput("ToDo", "Booking race", null, null, null, null));
        var record = await _rig.Requests.ProposeAsync("ToDo", created.Id,
        [
            new ProposeActionInput(
                ActionHandlerIds.TextCopy, "Copy",
                RequestActionPayload.Build(
                    [new KeyValuePair<string, string?>("text", "x")])),
        ]);
        return (record.Id, "action-01");
    }

    private async Task<string> DataPathAsync(string requestId) =>
        (await _rig.RequestRepository.GetAsync("ToDo", requestId))!.Path;

    private async Task<RequestActionRecord?> ReadActionAsync(string requestId, string actionId)
    {
        var row = await _rig.RequestRepository.GetAsync("ToDo", requestId);
        // Vault-RELATIVE path — the store's EnsureDataPath requires the canonical
        // requests/<Type>/Data/… form; an absolute (resolved) path is rejected.
        return await _rig.RequestStore.ReadActionAsync(
            row!.Path, actionId, CancellationToken.None);
    }

    // -- test 1: the executor loop owns an APPROVED action — the direct seam is blocked,
    //    the handler runs ONCE and the outcome books exactly once --------------------------

    [Fact]
    public async Task DirectExecution_AfterApproval_HandlerRunsOnce_SecondBookingSkipped()
    {
        var (requestId, actionId) = await CreateProposedAsync();
        var dataPath = await DataPathAsync(requestId);

        // Approve → the action is approved + its pointer sits in 03 (the executor's).
        await _rig.Requests.ApproveAsync("ToDo", requestId, null);

        // The executor loop's pass runs the handler leg — GATED on the clipboard so
        // the leg is deterministically underway when the direct seam arrives.
        _rig.Clipboard.Gate = true;
        var loop = _rig.RequestExecutor.ExecutePointerAsync("ToDo", requestId + "-action-01");
        await _rig.Clipboard.TaskEntered.Task;

        // The direct seam races the SAME action: its status gate (proposed only)
        // blocks it — the executor owns approved actions, so NO second leg and NO
        // second booking can start here.
        var direct = await _rig.RequestExecution.ExecuteAsync("ToDo", requestId, actionId);
        Assert.Equal(ActionExecutionStatus.Conflict, direct.Status);

        _rig.Clipboard.ReleaseCopy();
        var outcome = await loop;
        Assert.Equal(ExecuteOutcomeStatus.Executed, outcome.Status);

        // The handler ran EXACTLY ONCE (the direct leg never started) …
        Assert.Equal(["x"], _rig.Clipboard.Copied);

        // … and the outcome booked exactly once (the direct seam never booked).
        var action = await ReadActionAsync(requestId, actionId);
        Assert.Equal(RequestActionStatus.Executed, action!.Status);
        var log = await _rig.RequestStore.ReadLogAsync(dataPath);
        Assert.Single(log, e => e.Event == "action.executed");
        var row = await _rig.RequestRepository.GetAsync("ToDo", requestId);
        Assert.Equal("completed", row!.Status); // the loop's apply finalized it
        Assert.Null(await _rig.RequestStore.FindPointerAsync("ToDo", requestId));
    }

    // -- test 2: a DISCARD during the in-flight direct execution books NOTHING on the
    //    rejected request (the gated re-validation skips the booking) -------------------------

    [Fact]
    public async Task DirectExecution_DiscardMidFlight_BooksNoOutcomeOnRejectedRequest()
    {
        var (requestId, actionId) = await CreateProposedAsync();
        var dataPath = await DataPathAsync(requestId);

        // The direct execution's handler leg is GATED — the discard lands mid-flight.
        _rig.Clipboard.Gate = true;
        var direct = _rig.RequestExecution.ExecuteAsync("ToDo", requestId, actionId);
        await _rig.Clipboard.TaskEntered.Task;

        // Discard (the todo DELETE): request → rejected, the proposed action → rejected.
        await _rig.Requests.DiscardAsync("ToDo", requestId);

        _rig.Clipboard.ReleaseCopy();
        var result = await direct;

        // The side effect already happened — the seam reports it honestly (Completed,
        // the same honesty as the legacy lost-log path) …
        Assert.Equal(ActionExecutionStatus.Completed, result.Status);
        Assert.True(result.Success);
        Assert.Equal(["x"], _rig.Clipboard.Copied);

        // … but books NOTHING onto the rejected request: the gated booking
        // re-validation skips it (before MAJOR-2 the write landed unconditionally —
        // an executed outcome on a discarded todo).
        var row = await _rig.RequestRepository.GetAsync("ToDo", requestId);
        Assert.Equal("rejected", row!.Status);
        var action = await ReadActionAsync(requestId, actionId);
        Assert.Equal(RequestActionStatus.Rejected, action!.Status); // still rejected
        Assert.Null(action.ExecutedAt);
        var log = await _rig.RequestStore.ReadLogAsync(dataPath);
        Assert.DoesNotContain(log, e => e.Event is "action.executed" or "action.failed");
    }

    // -- test 3: a LATE booking (the direct leg was in flight while the executor loop
    //    applied) is SUPERSEDED — no clobber of the loop's result, no duplicate event -----

    [Fact]
    public async Task DirectExecution_LateBookingSuperseded_ByExecutorApply_NoClobber()
    {
        var (requestId, actionId) = await CreateProposedAsync();
        var dataPath = await DataPathAsync(requestId);

        // The direct execution's leg is GATED — still underway when the review stage
        // approves and the executor loop applies its OWN leg's outcome.
        _rig.Clipboard.Gate = true;
        var direct = _rig.RequestExecution.ExecuteAsync("ToDo", requestId, actionId);
        await _rig.Clipboard.TaskEntered.Task;

        // Approve → the action is approved + pointer in 03.
        await _rig.Requests.ApproveAsync("ToDo", requestId, null);

        // The 03-scanner loop's GATED apply — RequestExecutorService.ExecutePointerAsync
        // calls exactly this seam after its own leg (the fabricated leg stands in for
        // it; the loop's leg + retry paths are pinned by RequestExecutorTests). The
        // loop wins: the action is executed with ITS result, the pointer is deleted,
        // the request completes.
        await _rig.Requests.ApplyExecutionAsync("ToDo", requestId, actionId,
            new ExecutionLegResult(RequestActionStatus.Executed, "the executor loop ran it", []));

        // NOW the direct seam's leg completes and its booking arrives LATE.
        _rig.Clipboard.ReleaseCopy();
        var result = await direct;

        // The side effect already happened (the direct leg really ran) — reported
        // honestly as Completed …
        Assert.Equal(ActionExecutionStatus.Completed, result.Status);

        // … but the booking is SUPERSEDED: the gated re-validation sees the action
        // no longer proposed and skips it — NO clobber (before MAJOR-2 the direct
        // write landed unconditionally, overwriting the loop's result and appending
        // a second action.executed event).
        var row = await _rig.RequestRepository.GetAsync("ToDo", requestId);
        Assert.Equal("completed", row!.Status);
        var action = await ReadActionAsync(requestId, actionId);
        Assert.Equal(RequestActionStatus.Executed, action!.Status);
        Assert.Equal("the executor loop ran it", action.Result); // NOT clobbered
        var log = await _rig.RequestStore.ReadLogAsync(dataPath);
        Assert.Single(log, e => e.Event == "action.executed");
    }
}