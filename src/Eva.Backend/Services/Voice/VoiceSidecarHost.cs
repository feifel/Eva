using Eva.Backend.Services.Processes;

namespace Eva.Backend.Services.Voice;

/// <summary>
/// Lifecycle seam for the voice sidecar process (§6.5): lazy start on first use,
/// dynamic 127.0.0.1 port, health gate, idle auto-stop (~5 min), crash-restart,
/// kill-by-PID shutdown. Tests stub this; production wraps
/// <see cref="ManagedProcessHost"/>.
/// </summary>
public interface IVoiceSidecarHost : IAsyncDisposable
{
    /// <summary>True while the child process is running.</summary>
    bool IsRunning { get; }

    /// <summary>Ensures the sidecar is running and healthy; returns its base URL. Starts it lazily.</summary>
    Task<Uri> EnsureRunningAsync(CancellationToken ct = default);

    /// <summary>Graceful stop (SIGTERM → SIGKILL by PID). The next use starts a fresh instance.</summary>
    Task StopAsync(CancellationToken ct = default);
}

/// <summary>
/// Production <see cref="IVoiceSidecarHost"/>: spawns <c>&lt;venv python&gt; app.py --port &lt;dynamic&gt;</c>
/// through <see cref="ManagedProcessHost"/> (§6.5 lifecycle).
///
/// Security decision (§9, open question 3 from the sidecar report): NO API key —
/// loopback binding (127.0.0.1 only, enforced by the sidecar itself) + a dynamic
/// per-run port is the §6.5 baseline; a foreign local process cannot reach the
/// sidecar without winning a port race against the OS allocator. If a Bearer check
/// is ever added to the sidecar, flip <see cref="ManagedProcessOptions.UseApiKey"/>
/// and forward <c>ManagedProcessHost.ApiKey</c>.
/// </summary>
public sealed class VoiceSidecarHost : IVoiceSidecarHost
{
    private readonly ManagedProcessHost _host;
    private readonly VoiceSidecarOptions _options;

    public VoiceSidecarHost(VoiceSidecarOptions options, VoiceSttOptions sttOptions,
        ManagedProcessHostFactory factory)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(sttOptions);
        ArgumentNullException.ThrowIfNull(factory);
        _options = options;
        // The factory gives the child its own per-process logger (Eva.Process.voice-sidecar).
        _host = factory.Create(BuildManagedOptions(options, sttOptions));
    }

    public bool IsRunning => _host.IsRunning;

    public Task<Uri> EnsureRunningAsync(CancellationToken ct = default)
    {
        // Fail fast with an actionable message instead of a spawn error deep in the host.
        if (!File.Exists(_options.PythonPath))
            throw new ManagedProcessException("voice-sidecar",
                $"python interpreter not found: '{_options.PythonPath}' (set voice:sidecar:pythonPath)");
        if (!File.Exists(_options.AppPath))
            throw new ManagedProcessException("voice-sidecar",
                $"sidecar app not found: '{_options.AppPath}' (set voice:sidecar:appPath)");
        return _host.EnsureRunningAsync(ct);
    }

    public Task StopAsync(CancellationToken ct = default) => _host.StopAsync(ct);

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    internal static ManagedProcessOptions BuildManagedOptions(
        VoiceSidecarOptions options, VoiceSttOptions sttOptions)
    {
        ArgumentNullException.ThrowIfNull(sttOptions);
        return new ManagedProcessOptions
        {
            Name = "voice-sidecar",
            FileName = options.PythonPath,
            // §6.5: the sidecar binds 127.0.0.1 on the port we hand it; models load lazily.
            BuildArguments = (port, _) =>
            [
                options.AppPath,
                "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ],
            // §6.5 GPU seam (CR 2026-12-25): the sidecar's configuration channel is
            // the child-process environment (CLI flags stay process-level). A null
            // compute type UNSETS any inherited value → the sidecar's per-device
            // default (cpu → int8, cuda → float16) applies deterministically.
            // Wave 1 (2026-12-25): EVA_STT_ENGINE selects the STT engine
            // (nemotron default | whisper fallback) — same env channel.
            // Wave 2 (2026-12-25): EVA_TTS_THREADS pins TTS synthesis CPU threads
            // (default 8 — the most stable Libra-TTS throughput on this shared box;
            // the ORT default of 16 oversubscribes a desktop) — same env channel.
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["EVA_STT_DEVICE"] = sttOptions.Device,
                ["EVA_STT_COMPUTE_TYPE"] = sttOptions.ComputeType,
                ["EVA_STT_ENGINE"] = sttOptions.Engine,
                // 2026-12-31 (tinyasr): optional model cache dir + offline flag.
                ["EVA_STT_CACHE_DIR"] = sttOptions.CacheDir,
                ["EVA_STT_OFFLINE"] = sttOptions.Offline ? "1" : null,
                ["EVA_TTS_THREADS"] = options.TtsThreads.ToString(
                    System.Globalization.CultureInfo.InvariantCulture),
                // 2026-12-30: EVA_TTS_BACKEND = auto|cuda|onnx (Libra PyTorch CUDA
                // backend with automatic ONNX fallback) — same env channel.
                ["EVA_TTS_BACKEND"] = options.TtsBackend,
            },
            HealthPath = "/health",
            UseApiKey = false, // loopback + dynamic port is the §6.5 baseline (see class docs)
            IdleTimeout = options.IdleTimeout,
            HealthTimeout = options.HealthTimeout,
            GracefulStopTimeout = TimeSpan.FromSeconds(8),
        };
    }
}