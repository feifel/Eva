namespace Eva.Backend.Services.Storage;

/// <summary>
/// Completion signal for the host's async startup reconciliation (Program.cs:
/// <c>Reconcile → CommitPending → RebuildFromVault</c> runs fire-and-forget so HTTP
/// starts promptly). Tests that corrupt or inspect cache state must wait for the
/// rebuild to LAND — the rebuild replaces every rebuildable cache table from the vault
/// in ONE transaction and would otherwise repair a deliberately corrupted row
/// mid-assertion. Marked completed on BOTH outcomes: a failed rebuild must never hang
/// the waiter — it degrades to the empty-cache state, the same honest state production
/// reports (the startup log says so).
/// </summary>
public sealed class StartupRebuildSignal
{
    private readonly TaskCompletionSource _completed =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when the startup reconciliation finished (success or failure).</summary>
    public Task Completed => _completed.Task;

    /// <summary>Marks the startup reconciliation as finished. Idempotent.</summary>
    public void MarkCompleted() => _completed.TrySetResult();
}
