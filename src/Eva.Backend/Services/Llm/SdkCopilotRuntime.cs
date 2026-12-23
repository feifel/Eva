// The SDK marks session filesystem, permission, plugin and MCP APIs as experimental.
#pragma warning disable GHCP001, MCPSDK001
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Channels;
using Eva.Backend.Services.Processes;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.Extensions.Logging;

namespace Eva.Backend.Services.Llm;

/// <summary>
/// <see cref="ICopilotRuntime"/> over the official SDK, driving the user's installed Copilot
/// CLI. Locked down to plain chat (§9): no tools, every permission refused, no MCP servers,
/// skills, plugins, hooks or instruction discovery, telemetry and runtime logs off. Session
/// state lives in RAM (<see cref="RamSessionFs"/>, §6.1) in a home directory owned by Eva
/// alone, which is emptied at startup.
/// </summary>
public sealed class SdkCopilotRuntime : ICopilotRuntime, IAsyncDisposable
{
    private static readonly string[] StrippedPrefixes =
        ["COPILOT_", "OTEL_", "GH_", "GITHUB_", "TGREP_", "USE_TGREP", "NODE_OPTIONS", "NODE_DEBUG"];

    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(5);

    private readonly GitHubCopilotOptions _options;
    private readonly string _root;
    private readonly string _home;
    private readonly string _tmp;
    private readonly string _workingDir;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, RamSessionFs> _sessions = new();
    private CopilotClient? _client;
    private bool _disposed;

    public SdkCopilotRuntime(GitHubCopilotOptions options, string dataDir, ILogger logger)
    {
        _options = options;
        _logger = logger;
        _root = Path.Combine(dataDir, "copilot");
        _home = Path.Combine(_root, "home");
        _tmp = Path.Combine(_root, "tmp");
        _workingDir = Path.Combine(_root, "workspace");
    }

    /// <summary>Test seam: adjusts the session options (a loopback fake model provider).</summary>
    internal Action<CreateSessionOptions>? ConfigureSession { get; set; }

    public bool IsAvailable => FindCli() is not null;

    /// <summary>
    /// Deletes everything an earlier run (or crash) left in Eva's own Copilot directories.
    /// Only ever touches <c>&lt;data&gt;/copilot</c>, never the user's ~/.copilot.
    /// </summary>
    public void SweepLeftovers()
    {
        foreach (var directory in new[] { _home, _tmp, _workingDir })
        {
            try
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not remove Copilot leftovers in {Directory}", directory);
            }
        }
    }

    public async IAsyncEnumerable<string> StreamAsync(
        CopilotTurn turn, [EnumeratorCancellation] CancellationToken ct)
    {
        var client = await GetClientAsync(ct).ConfigureAwait(false);
        var deltas = Channel.CreateUnbounded<string?>();
        var streamed = false;

        // Chosen here so that cleanup can delete it even if creation fails half way.
        var sessionId = "eva-" + Guid.NewGuid().ToString("N");
        var options = SessionOptions(turn, _workingDir, sessionId);
        options.State!.CreateSessionFsProvider = _ => _sessions.GetOrAdd(sessionId, _ => new RamSessionFs(_workingDir));
        // A null item only marks "the runtime is alive" for the idle timeout.
        options.Events!.OnEvent = e =>
        {
            switch (e)
            {
                case AssistantMessageDeltaEvent delta:
                    streamed = true;
                    deltas.Writer.TryWrite(delta.Data.DeltaContent);
                    break;
                case AssistantMessageEvent message when !streamed:
                    deltas.Writer.TryWrite(message.Data.Content);
                    break;
                case SessionErrorEvent error:
                    deltas.Writer.TryComplete(new InvalidOperationException("GitHub Copilot: " + error.Data.Message));
                    break;
                case SessionIdleEvent:
                    deltas.Writer.TryComplete();
                    break;
                default:
                    deltas.Writer.TryWrite(null);
                    break;
            }
        };
        ConfigureSession?.Invoke(options);

        CopilotSession? session = null;
        var finished = false;
        try
        {
            var idle = TimeSpan.FromSeconds(_options.IdleTimeoutSeconds);
            using (var setup = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                setup.CancelAfter(idle);
                try
                {
                    session = await client.CreateSessionAsync(options, setup.Token).ConfigureAwait(false);
                    await session.SendAsync(new MessageOptions { Prompt = turn.Prompt }, setup.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException("GitHub Copilot did not respond in time.");
                }
            }

            await foreach (var delta in ReadDeltasAsync(
                deltas.Reader, token => client.PingAsync(cancellationToken: token), idle, ct).ConfigureAwait(false))
                yield return delta;
            finished = true;
        }
        finally
        {
            var created = session;
            await RunCleanupAsync(_logger, CleanupTimeout,
                t => created is not null && !finished ? created.AbortAsync(t) : Task.CompletedTask,
                async t =>
                {
                    if (created is not null)
                        await created.DisposeAsync().AsTask().WaitAsync(t).ConfigureAwait(false);
                },
                t => DeleteSessionAsync(client, sessionId, t)).ConfigureAwait(false);
            _sessions.TryRemove(sessionId, out _);
        }
    }

    /// <summary>With RAM session state there is normally no file to delete — that is success.</summary>
    internal static async Task DeleteSessionAsync(CopilotClient client, string sessionId, CancellationToken ct)
    {
        try
        {
            await client.DeleteSessionAsync(sessionId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
        }
    }

    /// <summary>
    /// Yields text until the turn completes. Fails when nothing arrives for
    /// <paramref name="idleTimeout"/> or the runtime stops answering pings.
    /// </summary>
    internal static async IAsyncEnumerable<string> ReadDeltasAsync(
        ChannelReader<string?> reader,
        Func<CancellationToken, Task> ping,
        TimeSpan idleTimeout,
        [EnumeratorCancellation] CancellationToken ct,
        TimeSpan? pingEvery = null)
    {
        var interval = pingEvery ?? TimeSpan.FromSeconds(5);
        var quiet = Stopwatch.StartNew();
        while (true)
        {
            var wait = reader.WaitToReadAsync(ct).AsTask();
            while (!wait.IsCompleted)
            {
                await Task.WhenAny(wait, Task.Delay(interval, ct)).ConfigureAwait(false);
                if (wait.IsCompleted)
                    break;
                ct.ThrowIfCancellationRequested();
                if (quiet.Elapsed >= idleTimeout)
                    throw new TimeoutException("GitHub Copilot sent nothing for too long.");
                try
                {
                    using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    probe.CancelAfter(CleanupTimeout);
                    await ping(probe.Token).WaitAsync(probe.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    throw new IOException("Lost the connection to the Copilot CLI.", ex);
                }
            }

            if (!await wait.ConfigureAwait(false))
                yield break;
            while (reader.TryRead(out var delta))
            {
                quiet.Restart();
                if (delta is not null)
                    yield return delta;
            }
        }
    }

    /// <summary>Runs every step with its own deadline; one failure never skips the next.</summary>
    internal static async Task RunCleanupAsync(
        ILogger logger, TimeSpan timeout, params Func<CancellationToken, Task>[] steps)
    {
        foreach (var step in steps)
        {
            try
            {
                using var cts = new CancellationTokenSource(timeout);
                await step(cts.Token).WaitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Type only: runtime messages may quote chat content.
                logger.LogWarning("Copilot session cleanup step failed ({Error})", ex.GetType().Name);
            }
        }
    }

    /// <summary>Plain chat: nothing executable, nothing discovered from disk, no session telemetry.</summary>
    internal static CreateSessionOptions SessionOptions(
        CopilotTurn turn, string workingDir, string sessionId)
    {
        return new CreateSessionOptions
        {
            SessionId = sessionId,
            ClientName = "Eva",
            Model = turn.Model,
            SystemMessage = new SystemMessageConfig { Mode = SystemMessageMode.Replace, Content = turn.SystemPrompt },
            WorkingDirectory = workingDir,
            EnableConfigDiscovery = false,
            GitHub = new SessionGitHubOptions { Token = turn.Token, TelemetryEnabled = false },
            Events = new SessionEventOptions { Streaming = true },
            Tools = new SessionToolOptions { AvailableTools = [] },
            Permissions = new SessionPermissionOptions
            {
                OnRequest = (_, _) => Task.FromResult(PermissionDecision.Reject("Eva chat runs without tools.")),
            },
            Mcp = new SessionMcpOptions
            {
                Servers = new Dictionary<string, McpServerConfig>(),
                DisabledServers = ["github-mcp-server"],
                EnableApps = false,
            },
            Plugins = new SessionPluginOptions { Directories = [] },
            Extensions = new SessionExtensionOptions { Enabled = false },
            Instructions = new() { SkipCustomInstructions = true, OnDemandDiscovery = false },
            State = new()
            {
                EnableCrossSessionStore = false,
                InfiniteSessions = new InfiniteSessionConfig { Enabled = false },
            },
            Skills = new SessionSkillOptions { Enabled = false, Directories = [] },
            Hooks = new SessionHookOptions { EnableRepositoryHooks = false, EnableHostHooks = false },
            Git = new SessionGitOptions { EnableHostGitOperations = false },
        };
    }

    /// <summary>
    /// The CLI's environment: Eva's, minus everything that could redirect it, hand it another
    /// identity or export data. Proxy and certificate variables pass through.
    /// </summary>
    internal static Dictionary<string, string> ChildEnvironment(
        IEnumerable<KeyValuePair<string, string>> parent, string tmp)
    {
        var environment = new Dictionary<string, string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var (key, value) in parent)
            if (!StrippedPrefixes.Any(p => key.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                environment[key] = value;
        environment["COPILOT_AUTO_UPDATE"] = "false";
        environment["COPILOT_TELEMETRY_DISABLED"] = "true";
        environment["TEMP"] = environment["TMP"] = environment["TMPDIR"] = tmp;
        return environment;
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            if (_client is { } client)
            {
                _client = null;
                try
                {
                    await client.DisposeAsync().AsTask().WaitAsync(CleanupTimeout).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    await client.ForceStopAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Starts (or restarts) the CLI process. Internal for the no-sign-in checks.</summary>
    internal async Task<CopilotClient> GetClientAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_client is not null)
            {
                try
                {
                    using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    probe.CancelAfter(CleanupTimeout);
                    await _client.PingAsync(cancellationToken: probe.Token).WaitAsync(probe.Token).ConfigureAwait(false);
                    return _client;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _logger.LogWarning("Copilot CLI stopped responding ({Error}) — restarting", ex.GetType().Name);
                    await _client.ForceStopAsync().ConfigureAwait(false);
                    _client = null;
                }
            }

            var cli = FindCli() ?? throw new InvalidOperationException(
                "GitHub Copilot CLI not found — install it or set llm:githubCopilot:cliPath.");
            Directory.CreateDirectory(_workingDir);
            Directory.CreateDirectory(_home);
            Directory.CreateDirectory(_tmp);

            var runtime = RuntimeConnection.ForSpawnedStdio(cli, ["--disable-builtin-mcps"]);
            runtime.BaseDirectory = _home;
            runtime.WorkingDirectory = _workingDir;
            runtime.Environment = ChildEnvironment(
                Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                    .Select(e => KeyValuePair.Create((string)e.Key, (string)e.Value!)),
                _tmp);
            var client = new CopilotClient(new CopilotClientOptions
            {
                Mode = CopilotClientMode.Empty,
                Runtime = runtime,
                GitHub = new ClientGitHubOptions { UseLoggedInUser = false },
                Observability = new ClientObservabilityOptions { LogLevel = CopilotLogLevel.None },
                SessionFs = new SessionFsConfig
                {
                    InitialWorkingDirectory = _workingDir,
                    SessionStatePath = Path.Combine(_root, "ram"), // virtual: served from RAM
                    Conventions = OperatingSystem.IsWindows()
                        ? SessionFsSetProviderConventions.Windows
                        : SessionFsSetProviderConventions.Posix,
                    Capabilities = new SessionFsSetProviderCapabilities { Binary = true },
                },
            });
            try
            {
                await client.StartAsync(ct).ConfigureAwait(false);
                if (OperatingSystem.IsWindows())
                    JoinKillOnCloseJob(cli);
            }
            catch
            {
                await client.ForceStopAsync().ConfigureAwait(false);
                throw;
            }
            return _client = client;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The SDK spawns the CLI itself, so the freshly started child is looked up and put into
    /// Eva's kill-on-close job (its own children inherit it): no orphan after a crash.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private void JoinKillOnCloseJob(string cli)
    {
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(cli)))
        {
            using (process)
            {
                try
                {
                    var info = new ProcessBasicInformation();
                    if (NtQueryInformationProcess(process.SafeHandle, 0, ref info,
                            Marshal.SizeOf<ProcessBasicInformation>(), out _) != 0 ||
                        info.InheritedFromUniqueProcessId != Environment.ProcessId)
                        continue;
                    ChildProcessJob.Shared.Assign(process);
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    _logger.LogWarning(ex, "Could not attach the Copilot CLI to Eva's job object");
                }
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public nint ExitStatus, PebBaseAddress, AffinityMask, BasePriority, UniqueProcessId, InheritedFromUniqueProcessId;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        Microsoft.Win32.SafeHandles.SafeProcessHandle process, int informationClass,
        ref ProcessBasicInformation information, int length, out int returnLength);

    /// <summary>Configured path, COPILOT_CLI_PATH, else `copilot` on PATH (never a batch file, §9).</summary>
    private string? FindCli()
    {
        var configured = _options.CliPath ?? Environment.GetEnvironmentVariable("COPILOT_CLI_PATH");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var isBatch = Path.GetExtension(configured).ToLowerInvariant() is ".cmd" or ".bat";
            return !isBatch && File.Exists(configured) ? Path.GetFullPath(configured) : null;
        }

        var file = OperatingSystem.IsWindows() ? "copilot.exe" : "copilot";
        return (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, file))
            .FirstOrDefault(File.Exists);
    }
}
