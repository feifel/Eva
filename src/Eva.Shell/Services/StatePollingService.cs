using Avalonia.Threading;

namespace Eva.Shell.Services;

/// <summary>
/// Polls GET /api/state every ~5 s and pushes snapshots into the WidgetViewModel.
/// Offline behaviour (§5.6 degrade-gracefully analogue for the shell): on failure the
/// ViewModel keeps the last known state and shows a subtle offline hint — the shell
/// never crashes when the backend is down (Phase 1 uses polling; SSE /api/events is
/// optional and can replace this later without contract changes).
/// </summary>
public sealed class StatePollingService : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    private readonly IStateApiClient _api;
    private readonly ViewModels.WidgetViewModel _viewModel;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    private readonly ViewModels.TokenPromptViewModel? _tokenPrompt;
    private readonly M365TokenEvents? _tokenEvents;

    public StatePollingService(IStateApiClient api, ViewModels.WidgetViewModel viewModel,
        ViewModels.TokenPromptViewModel? tokenPrompt = null, M365TokenEvents? tokenEvents = null)
    {
        _tokenPrompt = tokenPrompt;
        _tokenEvents = tokenEvents;
        _api = api;
        _viewModel = viewModel;
    }

    public void Start()
    {
        _loop ??= Task.Run(() => LoopAsync(_cts.Token));
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Interval);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var snapshot = await _api.GetStateAsync(ct);
                ct.ThrowIfCancellationRequested();
                if (snapshot.M365Token is not null)
                    _tokenEvents?.Start();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _viewModel.Apply(snapshot);
                    _tokenPrompt?.Apply(snapshot.M365Token);
                });
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                // Backend unreachable/offline — keep last known values, flag offline.
                try
                {
                    await Dispatcher.UIThread.InvokeAsync(_viewModel.MarkOffline);
                }
                catch (Exception)
                {
                    // UI thread already shutting down — nothing to do.
                }
            }

            try
            {
                await timer.WaitForNextTickAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(2)); } catch (Exception) { /* shutdown */ }
        _cts.Dispose();
    }
}
