namespace Eva.Shell.Services;

/// <summary>
/// Thin-client REST access to the backend API (§3 "server renders, shell displays").
/// The shell owns NO business state — every value it renders comes from here.
/// </summary>
public interface IStateApiClient
{
    /// <summary>GET /api/state — counters, version, M365 token status.</summary>
    Task<StateSnapshotDto> GetStateAsync(CancellationToken ct = default);
}
