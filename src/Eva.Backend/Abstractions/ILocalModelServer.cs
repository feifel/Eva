namespace Eva.Backend.Abstractions;

/// <summary>
/// Resolved endpoint of a locally spawned model server (§6.6): bound to 127.0.0.1 only,
/// dynamic port, random per-run API key held in memory (§9 — never persisted, never in
/// config). Consumed by the LLM/vision providers that talk to the local llama-server.
/// </summary>
public sealed record LocalModelEndpoint(
    string ModelId,
    string BaseUrl,
    string ApiKey,
    int ProcessId);

/// <summary>
/// One resident local model server (llama-server process, §6.6): model materialization
/// (manifest download with SHA256 + Range resume, or dev seed copy), lazy spawn on first
/// use, health polling, crash detection with restart-on-next-use, and a graceful
/// stop (SIGTERM → wait → kill by PID) on host shutdown. VisionPsy2 is resident by
/// default (§6.6/§8) — started on demand, then kept alive until the host stops.
/// </summary>
public interface ILocalModelServer : IAsyncDisposable
{
    /// <summary>Stable model identifier (directory name under the models dir).</summary>
    string ModelId { get; }

    /// <summary>True while the server process is running (and, after startup, healthy).</summary>
    bool IsRunning { get; }

    /// <summary>Resolved endpoint + in-memory API key, or <c>null</c> when not running.</summary>
    LocalModelEndpoint? Endpoint { get; }

    /// <summary>
    /// Materializes the model files into <c>&lt;DataDir&gt;/models/&lt;modelId&gt;/</c>:
    /// copies from the configured dev seed dir (hash-verified) or downloads from the
    /// manifest URL (resume + SHA256). Idempotent. <paramref name="progress"/> reports
    /// total downloaded bytes (download path only).
    /// </summary>
    Task EnsureModelAsync(IProgress<long>? progress = null, CancellationToken ct = default);

    /// <summary>
    /// Spawns the server on first use and waits until its health endpoint answers;
    /// returns the existing endpoint while it is already running (resident policy).
    /// Restarts automatically after an unexpected exit.
    /// </summary>
    Task<LocalModelEndpoint> EnsureRunningAsync(CancellationToken ct = default);

    /// <summary>Graceful stop: SIGTERM → wait → kill by PID. Idempotent; never touches foreign PIDs.</summary>
    Task StopAsync(CancellationToken ct = default);
}
