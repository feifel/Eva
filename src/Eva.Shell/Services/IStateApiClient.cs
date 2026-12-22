namespace Eva.Shell.Services;

/// <summary>
/// Thin-client REST access to the backend API (§3 "server renders, shell displays").
/// The shell owns NO business state — every value it renders comes from here.
/// </summary>
public interface IStateApiClient
{
    /// <summary>GET /api/state — counters, templates, recording status, version.</summary>
    Task<StateSnapshotDto> GetStateAsync(CancellationToken ct = default);

    /// <summary>
    /// POST /api/state/recording/screen — the §5.4 screen-recording toggle; the response
    /// carries the NEW recording state (the caller applies it immediately; the
    /// /api/state poll stays the reconciliation path).
    /// </summary>
    Task<RecordingStatusDto> SetScreenRecordingAsync(bool on, CancellationToken ct = default);
}
