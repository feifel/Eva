using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Processes;

/// <summary>
/// Options for <see cref="ManagedProcessHost"/> — a generic managed child process for
/// the voice sidecar (§6.5 lifecycle: lazy start on first use, auto-stop after ~5 min
/// idle, restart-on-crash, kill-by-PID on shutdown) and for Eva's own llama-server
/// instances (§6.6: dynamic port, API key, health gate, resident mode).
/// </summary>
public sealed record ManagedProcessOptions
{
    /// <summary>Human-readable name used in logs ("voice-sidecar", "llama-server:visionpsy2-850m").</summary>
    public required string Name { get; init; }

    /// <summary>Executable path or PATH-resolvable command name.</summary>
    public required string FileName { get; init; }

    /// <summary>
    /// Builds the command line for a freshly allocated loopback <paramref name="port"/>.
    /// Re-invoked on every (re)start, so dynamic values stay per-run. <paramref name="apiKey"/>
    /// is the run's random key (null when <see cref="UseApiKey"/> is false) — consumers
    /// deliver it to the child WITHOUT argv (§9: /proc/&lt;pid&gt;/cmdline is
    /// world-readable), e.g. via a 0600 key file (<c>llama-server --api-key-file</c>).
    /// </summary>
    public required Func<int, string?, IReadOnlyList<string>> BuildArguments { get; init; }

    /// <summary>Health probe path (sidecar: "/health", §6.5; llama-server: "/health", §6.6).</summary>
    public string? HealthPath { get; init; } = "/health";

    /// <summary>
    /// Generates a random API key for the run and sends it as a Bearer token on the
    /// health probe (§6.6/§9: local API-key header against foreign local processes).
    /// The key is available via <see cref="ManagedProcessHost.ApiKey"/> in memory only.
    /// </summary>
    public bool UseApiKey { get; init; }

    /// <summary>Auto-stop after this much idle time (§6.5: ~5 min). <c>null</c> → resident (no idle stop).</summary>
    public TimeSpan? IdleTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>How long the health gate waits for a ready server (§6.6: model load can take a while).</summary>
    public TimeSpan? HealthTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Graceful-stop budget: SIGTERM → wait → SIGKILL by PID.</summary>
    public TimeSpan? GracefulStopTimeout { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>Extra environment variables for the child (null value = unset).</summary>
    public IReadOnlyDictionary<string, string?>? EnvironmentVariables { get; init; }

    /// <summary>
    /// Test seam (OpenAiCompatProvider pattern): injected HTTP layer for the health probe.
    /// </summary>
    public HttpMessageHandler? HttpHandler { get; init; }
}

/// <summary>Raised when a managed process fails to start or becomes unhealthy.</summary>
public sealed class ManagedProcessException : Exception
{
    public ManagedProcessException(string name, string message)
        : base($"Managed process '{name}': {message}")
    {
        ProcessName = name;
    }

    public ManagedProcessException(string name, string message, Exception inner)
        : base($"Managed process '{name}': {message}", inner)
    {
        ProcessName = name;
    }

    public string ProcessName { get; }
}

/// <summary>
/// One managed child process: lazy start on first use, dynamic 127.0.0.1 port, optional
/// random API key, health-gated startup, crash detection (restart on next use), optional
/// idle auto-stop (§6.5 voice sidecar) and a graceful kill-by-PID shutdown (§6.6/§9 —
/// SIGTERM → wait → SIGKILL, never a pattern-based kill).
/// </summary>
public sealed class ManagedProcessHost : IAsyncDisposable
{
    private const int StderrTailLines = 40;

    private readonly ManagedProcessOptions _options;
    private readonly ILogger _log;
    private readonly HttpClient? _healthHttp;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly ConcurrentQueue<string> _stderrTail = new();
    private readonly Task? _idleTask;
    private volatile bool _disposed;
    private volatile bool _stopping;
    private volatile bool _crashed;

    private Process? _process;
    private string? _apiKey;
    private int _port;
    private DateTime _lastUsedUtc = DateTime.MinValue;

    public ManagedProcessHost(ManagedProcessOptions options, ILogger? logger = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _log = logger ?? NullLogger.Instance;
        if (options.UseApiKey || options.HealthPath is not null)
            _healthHttp = new HttpClient(options.HttpHandler ?? new SocketsHttpHandler());

        if (options.IdleTimeout is { } idle && idle > TimeSpan.Zero)
            _idleTask = RunIdleLoopAsync(idle);
    }

    public string Name => _options.Name;

    /// <summary>True while the child process is running (a crashed process reports false).</summary>
    public bool IsRunning => _process is { HasExited: false };

    /// <summary>Loopback port of the current run (0 before the first start).</summary>
    public int Port => _port;

    /// <summary>Random in-memory API key of the current run (§9 — never persisted).</summary>
    public string? ApiKey => _apiKey;

    /// <summary><c>http://127.0.0.1:&lt;port&gt;</c> while running, else <c>null</c>.</summary>
    public Uri? BaseUrl => IsRunning && _port > 0
        ? new Uri($"http://127.0.0.1:{_port}")
        : null;

    /// <summary>PID of the current run, or <c>null</c> when not running.</summary>
    public int? ProcessId => IsRunning ? _process!.Id : null;

    /// <summary>UTC time of the last successful use — drives the idle auto-stop.</summary>
    public DateTime LastUsedUtc => _lastUsedUtc;

    /// <summary>Last lines of the child's stderr (bounded ring, for diagnostics).</summary>
    public IReadOnlyList<string> StderrTail => _stderrTail.ToArray();

    /// <summary>True after the child exited unexpectedly (not via <see cref="StopAsync"/>).</summary>
    public bool Crashed => _crashed;

    /// <summary>The idle-monitor task (null when <see cref="ManagedProcessOptions.IdleTimeout"/> is null).</summary>
    internal Task? IdleLoop => _idleTask;

    // -- lifecycle ---------------------------------------------------------------

    /// <summary>
    /// Ensures the process is running and healthy, and returns its base URL.
    /// Lazy: starts on first call; restarts after a crash; no-op (plus health re-check)
    /// while running. Serialised — concurrent callers share one start.
    /// </summary>
    public async Task<Uri> EnsureRunningAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_stopping)
            {
                if (_disposed)
                    throw new ManagedProcessException(Name, "process is shutting down");

                // An explicit StopAsync is not a terminal shutdown — the next use starts
                // a fresh instance (§6.6 restart-on-next-use; ModelManager.StopServerAsync
                // followed by EnsureServerAsync must keep working). Only DisposeAsync is.
                _stopping = false;
            }

            Touch();

            if (_process is { HasExited: false })
            {
                if (_options.HealthPath is not null)
                    await ProbeHealthAsync(_process, ct).ConfigureAwait(false);
                return BaseUrl!;
            }

            await StartProcessAsync(ct).ConfigureAwait(false);
            return BaseUrl!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Resets the idle timer (call on every consumer interaction).</summary>
    public void Touch() => _lastUsedUtc = DateTime.UtcNow;

    /// <summary>
    /// Graceful stop: SIGTERM → wait <see cref="ManagedProcessOptions.GracefulStopTimeout"/>
    /// → SIGKILL → <see cref="Process.Kill"/> fallback. Kill-by-PID only; idempotent.
    /// </summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _stopping = true;
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        _stopping = true;

        try { _shutdownCts.Cancel(); } catch (ObjectDisposedException) { }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }

        _healthHttp?.Dispose();
        _shutdownCts.Dispose();
    }

    // -- internals ---------------------------------------------------------------

    private async Task StartProcessAsync(CancellationToken ct)
    {
        _crashed = false;
        _port = PortAllocator.FindFreePort();
        _apiKey = _options.UseApiKey
            ? Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant()
            : _apiKey; // keep the previous key when the run is keyless

        var psi = new ProcessStartInfo
        {
            FileName = _options.FileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in _options.BuildArguments(_port, _apiKey))
            psi.ArgumentList.Add(argument);
        if (_options.EnvironmentVariables is not null)
        {
            foreach (var (key, value) in _options.EnvironmentVariables)
            {
                if (value is null) psi.Environment.Remove(key);
                else psi.Environment[key] = value;
            }
        }

        // CreateProcess would hand a batch file to cmd.exe, where ArgumentList escaping
        // does not protect against metacharacters (configured paths included).
        if (OperatingSystem.IsWindows() &&
            Path.GetExtension(_options.FileName).ToLowerInvariant() is ".cmd" or ".bat")
        {
            throw new ManagedProcessException(Name,
                $"refusing to spawn batch file '{_options.FileName}': configure an .exe");
        }

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                _log.LogDebug("[{Name}] {Line}", Name, e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
                return;
            _stderrTail.Enqueue(e.Data);
            while (_stderrTail.Count > StderrTailLines)
                _stderrTail.TryDequeue(out var dropped);
        };

        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        process.Exited += (_, _) =>
        {
            // Crash detection: next EnsureRunningAsync restarts (§6.6). Only flag a
            // crash when this process is STILL the current one and no stop is in
            // flight — StopCoreAsync clears _process before signalling, and the
            // volatile _stopping read orders that store before this check, so a
            // delayed Exited delivery after an idle/auto/explicit stop can never
            // masquerade as a crash.
            if (!_stopping && ReferenceEquals(_process, process))
                _crashed = true;
            exited.TrySetResult();
        };

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            throw new ManagedProcessException(Name, $"failed to spawn '{_options.FileName}': {ex.Message}", ex);
        }

        // Windows: tie the child to Eva's lifetime, so a crash cannot orphan it.
        if (OperatingSystem.IsWindows())
        {
            try
            {
                ChildProcessJob.Shared.Assign(process);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                _log.LogWarning(ex, "{Name}: could not join the kill-on-close job object", Name);
            }
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _process = process;
        _log.LogInformation("Started {Name} (pid {Pid}, port {Port})", Name, process.Id, _port);

        // Health gate — fail fast if the child dies during startup.
        try
        {
            if (_options.HealthPath is not null)
                await ProbeHealthAsync(process, ct).ConfigureAwait(false);
            else
                await EnsureAliveDuringStartupAsync(process, exited.Task, ct).ConfigureAwait(false);
        }
        catch
        {
            await KillProcessAsync(process).ConfigureAwait(false);
            _process = null; // the Process object was disposed — never hand it to StopCoreAsync
            throw;
        }

        _log.LogInformation("{Name} ready at {Url}", Name, BaseUrl);
    }

    private async Task EnsureAliveDuringStartupAsync(Process process, Task exited, CancellationToken ct)
    {
        // No health probe configured: give the child a short grace window and fail if it
        // exits immediately (bad args, missing interpreter, …).
        using var grace = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownCts.Token);
        grace.CancelAfter(TimeSpan.FromMilliseconds(750));
        try
        {
            await exited.WaitAsync(grace.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return; // grace elapsed without an exit — still alive
        }

        throw new ManagedProcessException(Name,
            $"process exited during startup (exit code {process.ExitCode})");
    }

    private async Task ProbeHealthAsync(Process process, CancellationToken ct)
    {
        var timeout = _options.HealthTimeout ?? TimeSpan.FromSeconds(30);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownCts.Token);
        timeoutCts.CancelAfter(timeout);

        var url = new UriBuilder { Scheme = Uri.UriSchemeHttp, Host = "127.0.0.1", Port = _port, Path = _options.HealthPath }.Uri;

        Exception? lastError = null;
        while (true)
        {
            // The timeout token may fire in the window between the poll delay below
            // and this check — route a PURE health timeout into the managed "timed
            // out" throw at the bottom of the loop instead of leaking a raw
            // OperationCanceledException (pre-existing race; caught intermittently
            // by HealthGate_Timeout_ThrowsAndKillsChild_NoOrphans). Caller/host
            // cancellation keeps propagating as OCE, as before.
            if (timeoutCts.IsCancellationRequested &&
                !ct.IsCancellationRequested && !_shutdownCts.IsCancellationRequested)
                break;

            timeoutCts.Token.ThrowIfCancellationRequested();

            if (process.HasExited)
                throw new ManagedProcessException(Name,
                    $"process exited during health probe (exit code {process.ExitCode}) — " +
                    $"stderr: {DescribeStderrTail()}");

            try
            {
                // Fresh request per attempt — HttpRequestMessage cannot be sent twice.
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (_options.UseApiKey && _apiKey is not null)
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

                using var response = await _healthHttp!.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                    .ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    lastError = null;
                    return;
                }
                lastError = new ManagedProcessException(Name, $"health probe returned {(int)response.StatusCode}");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // per-attempt transport failure (per-attempt timeout while the server boots)
                lastError = new ManagedProcessException(Name, "health probe connection failed");
            }
            catch (HttpRequestException)
            {
                // Connection refused/reset while the child is still booting (llama-server
                // loads its model before binding the port) — not ready YET, keep polling.
                lastError = new ManagedProcessException(Name, "health probe connection failed");
            }

            try
            {
                await Task.Delay(250, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        throw lastError is null
            ? new ManagedProcessException(Name, $"health probe timed out after {timeout.TotalSeconds:0.#} s")
            : new ManagedProcessException(Name, $"{lastError.Message}; timed out after {timeout.TotalSeconds:0.#} s");
    }

    private async Task RunIdleLoopAsync(TimeSpan idle)
    {
        var tick = TimeSpan.FromSeconds(Math.Clamp(idle.TotalSeconds / 2, 2, 30));
        try
        {
            using var timer = new PeriodicTimer(tick);
            while (await timer.WaitForNextTickAsync(_shutdownCts.Token).ConfigureAwait(false))
            {
                if (_stopping)
                    continue; // stop window — a restart may follow (§6.6); keep monitoring
                if (!IsRunning || DateTime.UtcNow - _lastUsedUtc < idle)
                    continue;

                _log.LogInformation("{Name}: idle ≥ {Idle} — auto-stopping (§6.5)", Name, idle);
                try
                {
                    // The stop MUST ride the same gate as Ensure/Stop/Dispose: StopCoreAsync
                    // documents "caller holds _gate", and running it unlocked races an
                    // explicit StopAsync/DisposeAsync (and used to let the Exited handler
                    // flag a graceful auto-stop as a crash because _stopping was false).
                    await _gate.WaitAsync(_shutdownCts.Token).ConfigureAwait(false);
                    try
                    {
                        _stopping = true;
                        // Re-check under the gate: an EnsureRunningAsync that won the race
                        // has just Touched() — the process is no longer idle.
                        if (IsRunning && DateTime.UtcNow - _lastUsedUtc >= idle)
                            await StopCoreAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        _stopping = false;
                        _gate.Release(); // the idle loop must hand the gate back — a
                                          // held gate deadlocks every later Ensure/Stop/
                                          // Dispose (the gate has no recovery path).
                    }
                }
                catch (ObjectDisposedException)
                {
                    break; // DisposeAsync tore the gate down — shutdown owns the process now
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "{Name}: idle stop failed", Name);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutdown
        }
    }

    /// <summary>Stop core — assumes the caller holds <see cref="_gate"/>.</summary>
    private async Task StopCoreAsync()
    {
        var process = _process;
        _process = null;
        if (process is null)
            return;

        // Capture the PID up front: the Process object may already be disposed (startup
        // failure path), and reading .Id later would throw inside the catch below.
        var pid = 0;
        try { pid = process.Id; } catch (InvalidOperationException) { }

        try
        {
            if (!process.HasExited)
            {
                // 1) graceful: SIGTERM to OUR pid (never a pattern-based kill), then wait.
                var signalled = ProcessSignals.IsSupported &&
                                ProcessSignals.Send(process, ProcessSignals.SigTerm);
                if (signalled)
                {
                    using var waitCts = new CancellationTokenSource(
                        _options.GracefulStopTimeout ?? TimeSpan.FromSeconds(8));
                    try
                    {
                        await process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        _log.LogWarning("{Name}: did not exit after SIGTERM — escalating", Name);
                    }
                }

                // 2) escalation: SIGKILL by PID, then Process.Kill as a last resort.
                if (!process.HasExited)
                {
                    if (ProcessSignals.IsSupported)
                        ProcessSignals.Send(process, ProcessSignals.SigKill);
                    try { process.Kill(entireProcessTree: false); }
                    catch (InvalidOperationException) { /* already exited */ }
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "{Name}: error while stopping (pid {Pid})", Name, pid);
        }
        finally
        {
            try { process.Dispose(); } catch (Exception) { /* best effort */ }
            _log.LogInformation("Stopped {Name}", Name);
        }
    }

    private async Task KillProcessAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                if (ProcessSignals.IsSupported)
                    ProcessSignals.Send(process, ProcessSignals.SigKill);
                process.Kill(entireProcessTree: false);
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "{Name}: failed to kill pid {Pid} during startup cleanup", Name, process.Id);
        }
        try { process.Dispose(); } catch (Exception) { /* best effort */ }
    }

    private string DescribeStderrTail()
    {
        var tail = _stderrTail.ToArray();
        return tail.Length == 0 ? "<no stderr>" : string.Join(" | ", tail.TakeLast(5));
    }
}
