namespace Eva.Backend.Abstractions;

/// <summary>
/// Registry/facade over the known local model servers (§6.6 ModelManager). Servers are
/// lazy — nothing spawns until the first <see cref="EnsureServerAsync"/> — so the app
/// runs fully on MockProviders without any model present (§13). On host shutdown every
/// running server is stopped gracefully (kill by PID only, never pkill).
/// </summary>
public interface IModelManager : IAsyncDisposable
{
    /// <summary>Model ids known to the catalog (built-in + configured manifest dir).</summary>
    IReadOnlyList<string> KnownModelIds { get; }

    /// <summary>Gets (creating on first access) the server handle for <paramref name="modelId"/>.</summary>
    ILocalModelServer GetServer(string modelId);

    /// <summary>Materializes the model if needed, then ensures the server is running.</summary>
    Task<LocalModelEndpoint> EnsureServerAsync(
        string modelId,
        IProgress<long>? progress = null,
        CancellationToken ct = default);

    /// <summary>Gracefully stops the server for <paramref name="modelId"/> (no-op if not running).</summary>
    Task StopServerAsync(string modelId, CancellationToken ct = default);

    /// <summary>True while the server process for <paramref name="modelId"/> is running.</summary>
    bool IsServerRunning(string modelId);
}
