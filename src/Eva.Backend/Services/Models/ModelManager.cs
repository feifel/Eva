using System.Collections.Concurrent;
using System.Diagnostics;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Processes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Models;

/// <summary>
/// ModelManager configuration — the small <c>models</c> section of config.json (§6.9).
/// All keys are optional; the defaults below are the §6.6 product behaviour:
/// <list type="bullet">
///   <item><c>models:llamaServerPath</c> — explicit llama-server binary. Default: search
///     PATH, then <c>&lt;seedDir&gt;/bin/llama/llama-server</c> (dev seed).</item>
///   <item><c>models:seedDir</c> — dev seed directory (env override
///     <c>EVA_MODELS_SEED_DIR</c>): model files under <c>&lt;seedDir&gt;/models/</c> are
///     hash-verified and COPIED into the model dir instead of downloaded — keeps dev/E2E
///     hermetic. The download path stays the product path.</item>
///   <item><c>models:manifestDir</c> — extra directory with model manifest JSON files.</item>
///   <item><c>models:contextSize</c> — llama-server <c>-c</c> (default 8192, §6.6).</item>
///   <item><c>models:ngl</c> — llama-server <c>-ngl</c>; default 0 = CPU-only on the
///     Linux dev box, the GPU belongs to the user-managed Strata server (§8).
///     <c>-1</c> (or the string <c>auto</c>) omits <c>-ngl</c> so llama-server's own
///     <c>--fit</c> picks the offload that fits the VRAM (8 GB laptop). A manifest's
///     own <c>ngl</c> overrides this per model (VisionPsy2/Nemotron stay pinned 0).</item>
///   <item><c>models:healthTimeoutSeconds</c> — readiness wait (default 120 s).</item>
///   <item><c>models:gracefulStopTimeoutSeconds</c> — SIGTERM budget (default 8 s).</item>
/// </list>
/// </summary>
public sealed record ModelManagerOptions
{
    public string? LlamaServerPath { get; init; }
    public string? SeedDir { get; init; }
    public string? ManifestDir { get; init; }
    public int ContextSize { get; init; } = 8192;
    public int Ngl { get; init; } = 0;
    public TimeSpan HealthTimeout { get; init; } = TimeSpan.FromSeconds(120);
    public TimeSpan GracefulStopTimeout { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>Test seam: injected HTTP layer (health probes are in-process here).</summary>
    public HttpMessageHandler? HttpHandler { get; init; }

    public static ModelManagerOptions Bind(IConfiguration configuration)
    {
        var options = new ModelManagerOptions();
        var section = configuration.GetSection("models");

        var llamaServerPath = NullIfBlank(section["llamaServerPath"]);
        if (llamaServerPath is not null)
            options = options with { LlamaServerPath = Storage.EvaPaths.ExpandUserPath(llamaServerPath) };

        var seedDir = NullIfBlank(section["seedDir"])
                      ?? NullIfBlank(Environment.GetEnvironmentVariable("EVA_MODELS_SEED_DIR"));
        if (seedDir is not null)
            options = options with { SeedDir = Storage.EvaPaths.ExpandUserPath(seedDir) };

        var manifestDir = NullIfBlank(section["manifestDir"]);
        if (manifestDir is not null)
            options = options with { ManifestDir = Storage.EvaPaths.ExpandUserPath(manifestDir) };

        if (int.TryParse(section["contextSize"], out var contextSize) && contextSize > 0)
            options = options with { ContextSize = contextSize };

        var nglRaw = section["ngl"];
        if (!string.IsNullOrWhiteSpace(nglRaw) &&
            nglRaw.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase))
            options = options with { Ngl = -1 }; // let llama-server --fit decide
        else if (int.TryParse(nglRaw, out var ngl) && ngl >= -1)
            options = options with { Ngl = ngl };

        if (double.TryParse(section["healthTimeoutSeconds"],
                System.Globalization.CultureInfo.InvariantCulture, out var healthSeconds) && healthSeconds > 0)
            options = options with { HealthTimeout = TimeSpan.FromSeconds(healthSeconds) };

        if (double.TryParse(section["gracefulStopTimeoutSeconds"],
                System.Globalization.CultureInfo.InvariantCulture, out var stopSeconds) && stopSeconds > 0)
            options = options with { GracefulStopTimeout = TimeSpan.FromSeconds(stopSeconds) };

        return options;
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>
/// Resolves the llama-server executable (§6.6): explicit config path → PATH →
/// <c>&lt;seedDir&gt;/bin/llama/llama-server</c> dev seed. Returns <c>null</c> when no
/// candidate exists — the failure surfaces lazily at spawn time, never at startup.
/// </summary>
public static class LlamaServerPathResolver
{
    public static string? Resolve(string? configuredPath, string? seedDir)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            var expanded = Storage.EvaPaths.ExpandUserPath(configuredPath);
            if (ProcessPathResolver.ResolveFile(expanded) is { } configured)
                return configured;
        }

        var fromPath = ProcessPathResolver.Find("llama-server");
        if (fromPath is not null)
            return fromPath;

        if (!string.IsNullOrWhiteSpace(seedDir))
        {
            var candidate = Path.Combine(Storage.EvaPaths.ExpandUserPath(seedDir), "bin", "llama", "llama-server");
            if (ProcessPathResolver.ResolveFile(candidate) is { } seeded)
                return seeded;
        }

        return null;
    }
}

/// <summary>
/// Per-run llama-server API key file (§9): the random key must NEVER ride in argv —
/// <c>/proc/&lt;pid&gt;/cmdline</c> is world-readable, which would defeat the point of
/// the §9 key. llama-server b13558 supports <c>--api-key-file &lt;path&gt;</c> (verified
/// via <c>--help</c>: "path to file containing API keys, one per line"), so the key is
/// written to a fresh temp file with owner-only permissions (0600 on Unix; Windows
/// relies on the temp dir's default user-scoped DACL) and deleted as soon as the
/// health gate passes — or the start failed.
/// </summary>
internal sealed class LlamaApiKeyFile
{
    private string? _filePath;

    /// <summary>Path of the current key file, or <c>null</c> when none exists.</summary>
    public string? FilePath => _filePath;

    /// <summary>Writes <paramref name="apiKey"/> to a fresh owner-only temp file (0600 Unix).</summary>
    public string Write(string apiKey)
    {
        TryDelete(); // a previous run's file (restart) never lingers
        var path = Path.Combine(Path.GetTempPath(), $"eva-llama-key-{Guid.NewGuid():N}.key");
        File.WriteAllText(path, apiKey); // one key, no trailing newline — llama-server's getline loop handles EOF
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        _filePath = path;
        return path;
    }

    /// <summary>Deletes the key file (idempotent — safe on every success/failure path).</summary>
    public void TryDelete()
    {
        var path = _filePath;
        _filePath = null;
        if (path is null)
            return;
        try { File.Delete(path); }
        catch (IOException) { /* best effort — temp dir, OS cleans up */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }
}

/// <summary>
/// The resident local model server (§6.6): materializes the model (dev seed copy or
/// manifest download, hash-verified), then keeps one llama-server process alive —
/// 127.0.0.1 only, dynamic free port, random in-memory API key (delivered via a
/// 0600 key file, never argv — §9), <c>-ngl 0</c> CPU-only
/// on the Linux dev box (§8). Crash → unhealthy → restart on next use; graceful
/// SIGTERM→wait→kill-by-PID stop on host shutdown.
/// </summary>
public sealed class LocalModelServer : ILocalModelServer
{
    private readonly ModelManagerOptions _options;
    private readonly ModelManifest _manifest;
    private readonly string _modelDirectory;
    private readonly ManagedProcessHost _host;
    private readonly LlamaApiKeyFile _apiKeyFile;
    private readonly ILogger _log;
    private readonly SemaphoreSlim _materializeGate = new(1, 1);
    private volatile bool _materialized;

    internal LocalModelServer(
        ModelManifest manifest,
        ModelManagerOptions options,
        string modelsRoot,
        ILogger logger,
        ManagedProcessHost host,
        LlamaApiKeyFile apiKeyFile)
    {
        _manifest = manifest;
        _options = options;
        _log = logger;
        _modelDirectory = Path.Combine(modelsRoot, manifest.ModelId);
        _host = host;
        _apiKeyFile = apiKeyFile;
    }

    public string ModelId => _manifest.ModelId;

    public bool IsRunning => _host.IsRunning;

    public LocalModelEndpoint? Endpoint =>
        _host.BaseUrl is { } baseUrl && _host.ApiKey is { } apiKey && _host.ProcessId is { } pid
            ? new LocalModelEndpoint(ModelId, baseUrl.ToString(), apiKey, pid)
            : null;

    /// <summary>Directory under <c>&lt;DataDir&gt;/models/</c> holding this model's files.</summary>
    public string ModelDirectory => _modelDirectory;

    public Task EnsureModelAsync(IProgress<long>? progress = null, CancellationToken ct = default) =>
        EnsureModelCoreAsync(progress, ct);

    public async Task<LocalModelEndpoint> EnsureRunningAsync(CancellationToken ct = default)
    {
        await EnsureModelCoreAsync(progress: null, ct).ConfigureAwait(false);
        try
        {
            await _host.EnsureRunningAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            // §9: llama-server reads --api-key-file ONCE at startup — once the health
            // gate passed (or the start failed), the key file has served its purpose
            // and must not linger on disk. The in-memory key (host.ApiKey) is untouched.
            _apiKeyFile.TryDelete();
        }
        return Endpoint ?? throw new ManagedProcessException(
            $"llama-server:{ModelId}", "server did not expose an endpoint after start");
    }

    public Task StopAsync(CancellationToken ct = default) => _host.StopAsync(ct);

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync().ConfigureAwait(false); // graceful stop on host shutdown (§6.6)
        _materializeGate.Dispose();
    }

    // -- internals -------------------------------------------------------------------

    private async Task EnsureModelCoreAsync(IProgress<long>? progress, CancellationToken ct)
    {
        if (_materialized)
            return;

        await _materializeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_materialized)
                return;

            Directory.CreateDirectory(_modelDirectory);

            // Dev seed path (§6.6 for the Linux dev box): files present under
            // <seedDir>/models/ are hash-verified and copied instead of downloaded.
            foreach (var file in _manifest.Files)
            {
                var destination = Path.Combine(_modelDirectory, file.FileName);

                if (await IsMaterializedAsync(file, destination, ct).ConfigureAwait(false))
                    continue; // already materialized + hash-verified by an earlier run

                // Stale or corrupt destination (or missing) — replace it from the seed
                // (or download), hash-verified, then record the verification marker.
                if (File.Exists(destination))
                    File.Delete(destination);

                var seedPath = FindSeedFile(file.FileName);
                if (seedPath is not null)
                    await CopyFromSeedAsync(file, seedPath, destination, ct).ConfigureAwait(false);
                else
                    await DownloadAsync(file, destination, progress, ct).ConfigureAwait(false);

                await WriteVerificationMarkerAsync(file, destination, ct).ConfigureAwait(false);
            }

            await _manifest.WriteToDirectoryAsync(_modelDirectory, ct).ConfigureAwait(false);
            _materialized = true;
            _log.LogInformation("Model '{ModelId}' materialized in {Directory}", ModelId, _modelDirectory);
        }
        finally
        {
            _materializeGate.Release();
        }
    }

    /// <summary>
    /// m3 (review round): the skip path is NOT size-only — a destination counts as
    /// materialized when its <c>.verified</c> marker (keyed to the manifest SHA256)
    /// matches, or — marker missing/stale — when the file hash-verifies ONCE against
    /// the manifest (then the marker is written so later starts stay cheap). A
    /// size-matching but corrupt destination falls through to re-materialization.
    /// </summary>
    private async Task<bool> IsMaterializedAsync(ModelFileEntry file, string destination, CancellationToken ct)
    {
        if (!File.Exists(destination) || new FileInfo(destination).Length != file.SizeBytes)
            return false;

        var marker = VerificationMarkerPath(destination);
        if (File.Exists(marker) &&
            (await File.ReadAllTextAsync(marker, ct).ConfigureAwait(false)) == file.Sha256)
            return true; // verified by an earlier run — no re-hash on every start

        try
        {
            await ModelManifest.VerifySha256Async(destination, file.Sha256, ct).ConfigureAwait(false);
        }
        catch (ModelIntegrityException)
        {
            return false; // size matches but bytes don't — caller re-materializes
        }

        await WriteVerificationMarkerAsync(file, destination, ct).ConfigureAwait(false);
        return true;
    }

    private static string VerificationMarkerPath(string destination) => destination + ".verified";

    private static async Task WriteVerificationMarkerAsync(ModelFileEntry file, string destination, CancellationToken ct) =>
        await File.WriteAllTextAsync(VerificationMarkerPath(destination), file.Sha256, ct).ConfigureAwait(false);

    private string? FindSeedFile(string fileName)
    {
        if (string.IsNullOrWhiteSpace(_options.SeedDir) || !Directory.Exists(_options.SeedDir))
            return null;

        var candidate = Path.Combine(_options.SeedDir, "models", fileName);
        return File.Exists(candidate) ? candidate : null;
    }

    private async Task CopyFromSeedAsync(
        ModelFileEntry file, string seedPath, string destination, CancellationToken ct)
    {
        _log.LogInformation("Copying '{File}' from dev seed {SeedPath} (hash-verified)", file.FileName, seedPath);

        // Hash verification against the manifest BEFORE the copy — a corrupt seed never
        // enters the model dir (§9).
        await ModelManifest.VerifySha256Async(seedPath, file.Sha256, ct).ConfigureAwait(false);

        var tempPath = destination + ".seedcopy";
        File.Copy(seedPath, tempPath, overwrite: true);
        try
        {
            await ModelManifest.VerifySha256Async(tempPath, file.Sha256, ct).ConfigureAwait(false);
            File.Move(tempPath, destination, overwrite: true);
        }
        catch
        {
            try { File.Delete(tempPath); } catch (IOException) { /* best effort */ }
            throw;
        }
    }

    private async Task DownloadAsync(
        ModelFileEntry file, string destination, IProgress<long>? progress, CancellationToken ct)
    {
        _log.LogInformation("Downloading '{File}' ({Size:N0} bytes) from {Url}",
            file.FileName, file.SizeBytes, file.Url);

        var downloader = new ModelDownloader(_options.HttpHandler);
        await downloader.DownloadAsync(file, destination, progress, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// §6.6 ModelManager: registry + lifecycle facade over the local model servers.
/// Lazy by contract — nothing spawns until the first <see cref="EnsureServerAsync"/>,
/// so the app runs fully without models (MockProvider discipline, §13). On host
/// shutdown every running server is stopped gracefully (kill by PID only).
/// </summary>
public sealed class ModelManager : IModelManager
{
    private readonly ModelManagerOptions _options;
    private readonly string _modelsRoot;
    private readonly ModelCatalog _catalog;
    private readonly ConcurrentDictionary<string, LocalModelServer> _servers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger _log;

    public ModelManager(
        ModelManagerOptions options,
        string modelsRoot,
        ILogger? logger = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        ArgumentException.ThrowIfNullOrWhiteSpace(modelsRoot);
        _modelsRoot = modelsRoot;
        _log = logger ?? NullLogger.Instance;
        _catalog = new ModelCatalog(options.ManifestDir, logger);
    }

    public IReadOnlyList<string> KnownModelIds => _catalog.ModelIds;

    public ILocalModelServer GetServer(string modelId)
    {
        var manifest = _catalog.Find(modelId); // throws ModelNotFoundException for unknown ids
        return _servers.GetOrAdd(manifest.ModelId, id => CreateServer(manifest));
    }

    public async Task<LocalModelEndpoint> EnsureServerAsync(
        string modelId,
        IProgress<long>? progress = null,
        CancellationToken ct = default)
    {
        var server = GetServer(modelId);
        return await server.EnsureRunningAsync(ct).ConfigureAwait(false);
    }

    public Task StopServerAsync(string modelId, CancellationToken ct = default)
    {
        if (_servers.TryGetValue(modelId, out var server))
            return server.StopAsync(ct);
        return Task.CompletedTask;
    }

    public bool IsServerRunning(string modelId) =>
        _servers.TryGetValue(modelId, out var server) && server.IsRunning;

    public async ValueTask DisposeAsync()
    {
        foreach (var server in _servers.Values)
        {
            try
            {
                await server.DisposeAsync().ConfigureAwait(false); // graceful SIGTERM→wait→kill
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Error stopping model server '{ModelId}' during shutdown", server.ModelId);
            }
        }
        _servers.Clear();
    }

    private LocalModelServer CreateServer(ModelManifest manifest)
    {
        var modelDirectory = Path.Combine(_modelsRoot, manifest.ModelId);
        var apiKeyFile = new LlamaApiKeyFile();
        var host = new ManagedProcessHost(new ManagedProcessOptions
        {
            Name = $"llama-server:{manifest.ModelId}",
            FileName = ResolveLlamaServer(manifest),
            BuildArguments = (port, apiKey) =>
            {
                // §9: never put the key in argv — write it to a 0600 temp file and
                // reference it with --api-key-file (llama-server b13558, verified).
                var keyFilePath = apiKey is null ? null : apiKeyFile.Write(apiKey);
                return BuildLlamaArguments(
                    manifest, modelDirectory, port, keyFilePath,
                    manifest.ContextSize ?? _options.ContextSize,
                    ResolveEffectiveNgl(manifest, _options.Ngl));
            },
            HealthPath = "/health",
            UseApiKey = true,
            IdleTimeout = null, // VisionPsy2 resident by default (§6.6) — no idle eviction
            HealthTimeout = _options.HealthTimeout,
            GracefulStopTimeout = _options.GracefulStopTimeout,
            HttpHandler = _options.HttpHandler,
        }, _log);

        return new LocalModelServer(manifest, _options, _modelsRoot, _log, host, apiKeyFile);
    }

    private string ResolveLlamaServer(ModelManifest manifest)
    {
        var resolved = LlamaServerPathResolver.Resolve(_options.LlamaServerPath, _options.SeedDir);
        if (resolved is null)
            throw new InvalidOperationException(
                $"llama-server not found — set models:llamaServerPath in config.json, put llama-server on PATH, " +
                $"or configure models:seedDir (dev seed). Needed for model '{manifest.ModelId}' (§6.6).");
        return resolved;
    }

    /// <summary>Effective <c>-ngl</c>: the manifest's per-model override wins over the
    /// shared <c>models:ngl</c> (VisionPsy2/Nemotron pinned 0, Gemma inherits config).</summary>
    internal static int ResolveEffectiveNgl(ModelManifest manifest, int globalNgl) =>
        manifest.Ngl ?? globalNgl;

    /// <summary>
    /// §6.6 spawn command: <c>-m &lt;gguf&gt; [--mmproj &lt;mmproj&gt;] --host 127.0.0.1
    /// --port &lt;dynamic&gt; -c &lt;ctx&gt; -ngl &lt;ngl&gt; [--embedding] --api-key-file
    /// &lt;0600 temp file&gt;</c>. The API key NEVER rides in argv (§9 —
    /// <c>/proc/&lt;pid&gt;/cmdline</c> is world-readable); <paramref name="apiKeyFilePath"/>
    /// points at the owner-only temp file llama-server b13558 reads at startup
    /// (<c>--api-key-file</c>, verified via <c>--help</c>), deleted once the health gate
    /// passes. On the Linux dev box <c>-ngl</c> defaults to 0 (CPU-only, §8 — the GPU
    /// belongs to the user-managed Strata server, which Eva never touches).
    /// <paramref name="contextSize"/> honours the manifest's per-model override
    /// (Nemotron embedding pins 2048); <c>--embedding</c> is added ONLY for manifests
    /// flagged <see cref="ModelManifest.EmbeddingOnly"/> (dedicated embedding runtime,
    /// §6.6 — never a chat/VLM server).
    /// </summary>
    internal static IReadOnlyList<string> BuildLlamaArguments(
        ModelManifest manifest,
        string modelDirectory,
        int port,
        string? apiKeyFilePath,
        int contextSize,
        int ngl)
    {
        var arguments = new List<string>
        {
            "-m", Path.Combine(modelDirectory, manifest.MainFile.FileName),
        };
        if (manifest.MmprojFile is { } mmproj)
        {
            arguments.Add("--mmproj");
            arguments.Add(Path.Combine(modelDirectory, mmproj.FileName));
        }

        arguments.AddRange(
        [
            "--host", "127.0.0.1",
            "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-c", contextSize.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ]);

        // ngl < 0 (models:ngl "auto"/-1): omit -ngl entirely so llama-server's --fit
        // chooses the offload that fits the available VRAM (8 GB laptop).
        if (ngl >= 0)
        {
            arguments.Add("-ngl");
            arguments.Add(ngl.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        // Optional per-model runtime flags (manifest-driven): Gemma 4 E4B-it pins q8_0
        // KV cache + flash attention (VRAM on 8 GB) and --jinja (chat template).
        if (manifest.FlashAttention is { } flash)
        {
            arguments.Add("--flash-attn");
            arguments.Add(flash ? "on" : "off");
        }
        if (manifest.CacheTypeK is { } cacheTypeK)
        {
            arguments.Add("--cache-type-k");
            arguments.Add(cacheTypeK);
        }
        if (manifest.CacheTypeV is { } cacheTypeV)
        {
            arguments.Add("--cache-type-v");
            arguments.Add(cacheTypeV);
        }
        if (manifest.ImageMaxTokens is { } imageMaxTokens)
        {
            arguments.Add("--image-max-tokens");
            arguments.Add(imageMaxTokens.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        if (manifest.Jinja == true)
            arguments.Add("--jinja");

        if (manifest.EmbeddingOnly)
            arguments.Add("--embedding");

        if (!string.IsNullOrEmpty(apiKeyFilePath))
        {
            arguments.Add("--api-key-file");
            arguments.Add(apiKeyFilePath);
        }

        return arguments;
    }
}
