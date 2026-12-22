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

    /// <summary>
    /// POST /api/voice/todo-listen — the §5.4 Audio→TODO toggle; the response carries the
    /// NEW audio-todo state (the caller applies it immediately; the /api/state poll stays
    /// the reconciliation path). Starting Talk while capture runs yields 409 backend-side —
    /// the widget disables the Talk chip while Audio→TODO is on, so the collision never
    /// reaches the wire.
    /// </summary>
    Task<AudioTodoDto> ToggleAudioTodoAsync(bool enabled, CancellationToken ct = default);
}
