using Eva.Backend.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Diagnostics;

namespace Eva.Backend.Services.Worklog;

/// <summary>
/// Idle-time source seam (§6.1 tick gate): milliseconds since the last user activity,
/// or <c>null</c> when the source is unavailable. The D-Bus implementation is the
/// platform detail; tests fake this interface (the thin-wrapper rule from the Phase-4
/// unit brief — no fake-libX11/D-Bus gymnastics at the detector level).
/// </summary>
public interface IIdleActivitySource
{
    /// <summary>Milliseconds since the last user activity, or null when unavailable.</summary>
    long? TryGetIdleMilliseconds();
}

/// <summary>
/// Real Linux idle source (§6.2 platform unit): the KScreenLocker/freedesktop
/// <c>org.freedesktop.ScreenSaver</c> D-Bus service. NOTE (verified on the KDE dev box,
/// 2026-12-21): the service does NOT expose the <c>GetActivityTime</c> method the
/// Phase-4 brief assumed — introspection shows <c>GetSessionIdleTime</c> and
/// <c>GetActiveTime</c>, BOTH returning MILLISECONDS (measured: +5013 ms over a 5 s
/// interval). <c>GetSessionIdleTime</c> ("time since last user input") is the correct
/// idle signal and is tried first; <c>GetActiveTime</c> ("time since the screen became
/// active") is a last-resort fallback — it never resets on input, so it can over-report
/// idle on long-running sessions; that is acceptable because the recording toggle stays
/// authoritative (§5.4) and unavailability degrades to NOT-idle, never to suppressed.
///
/// Transport: one <c>qdbus</c> subprocess per probe with a hard timeout (a once-per-tick
/// call is cheap; no new DBus package dependency earns its keep here). Never throws —
/// every failure collapses to <c>null</c> and the detector decides the semantics.
/// </summary>
public sealed class DbusScreenSaverActivitySource : IIdleActivitySource
{
    private const string QdbusExecutable = "qdbus";
    private const string ServiceName = "org.freedesktop.ScreenSaver";
    private const string ObjectPath = "/org/freedesktop/ScreenSaver";

    /// <summary>Method call names, in preference order (see class remarks).</summary>
    private static readonly string[] MethodCalls =
    [
        "org.freedesktop.ScreenSaver.GetSessionIdleTime",
        "org.freedesktop.ScreenSaver.GetActiveTime",
    ];

    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Runner seam: (executable, arguments, timeout) → (exitCode, stdout).</summary>
    private readonly Func<string, IReadOnlyList<string>, TimeSpan, (int ExitCode, string StdOut)> _runner;
    private readonly TimeSpan _timeout;

    public DbusScreenSaverActivitySource(
        TimeSpan? timeout = null,
        Func<string, IReadOnlyList<string>, TimeSpan, (int ExitCode, string StdOut)>? runner = null)
    {
        _timeout = timeout ?? DefaultTimeout;
        _runner = runner ?? DbusSubprocess.Run;
    }

    /// <inheritdoc/>
    public long? TryGetIdleMilliseconds()
    {
        foreach (var method in MethodCalls)
        {
            var (exitCode, stdout) = _runner(
                QdbusExecutable,
                [ServiceName, ObjectPath, method],
                _timeout);

            if (exitCode == 0 &&
                long.TryParse(stdout.Trim(), out var milliseconds) &&
                milliseconds >= 0)
                return milliseconds;
        }
        return null; // no D-Bus, unknown method, timeout or garbage output
    }
}

/// <summary>
/// Tiny subprocess wrapper for D-Bus probes (qdbus). Bounded, kill-on-timeout, never
/// throws. Shared by the idle source and the Wayland portal probe. Public seam: tests
/// drive the kill/reap path directly with a real hanging child (m3).
/// </summary>
public static class DbusSubprocess
{
    /// <summary>Bounded reap after Kill — a killed child must not linger as a zombie.</summary>
    private const int ReapTimeoutMilliseconds = 500;

    public static (int ExitCode, string StdOut) Run(
        string executable, IReadOnlyList<string> arguments, TimeSpan timeout)
    {
        try
        {
            using var process = new Process();
            process.StartInfo = new ProcessStartInfo(executable)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var argument in arguments)
                process.StartInfo.ArgumentList.Add(argument);

            process.Start();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync(); // drain: never block the child

            if (!process.WaitForExit((int)timeout.TotalMilliseconds))
            {
                try
                {
                    process.Kill(entireProcessTree: false);
                    // m3: reap the killed child (bounded, never throws) — without this the
                    // child lingers as a zombie until this process exits.
                    try { process.WaitForExit(ReapTimeoutMilliseconds); } catch { /* best effort */ }
                }
                catch { /* already gone */ }
                return (-1, string.Empty);
            }

            return (process.ExitCode, stdout.GetAwaiter().GetResult());
        }
        catch (Exception)
        {
            return (-1, string.Empty); // qdbus missing, spawn denied — unavailable
        }
    }
}

/// <summary>
/// The real idle gate (§6.1: "a tick runs only while the user is NOT idle"). Threshold:
/// idle once <c>Worklog:IdleAfterSeconds</c> (default 300 s = 5 min) have passed since
/// the last user activity.
///
/// Failure semantics (binding, §5.4): when the activity source is unavailable (no D-Bus,
/// timeout, garbage) the user is treated as NOT idle — the recording toggle stays the
/// authoritative signal and idle may only ever SUPPRESS ticks, never invent activity.
/// Unavailability is logged ONCE per episode (not per tick); recovery re-arms the log.
///
/// Results are TTL-cached (default 10 s) so back-to-back <see cref="IsIdle"/> reads
/// never spawn extra subprocesses; the pipeline's 60 s tick is the only real caller.
/// The clock is injectable for unit tests.
/// </summary>
public sealed class LinuxIdleDetector : IIdleDetector
{
    public const int DefaultIdleAfterSeconds = 300;
    public const int MinIdleAfterSeconds = 1;
    public const int MaxIdleAfterSeconds = 86_400;

    private static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromSeconds(10);

    private readonly IIdleActivitySource _source;
    private readonly long _idleAfterMilliseconds;
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _cacheTtl;
    private readonly ILogger _logger;

    private readonly object _gate = new();
    private bool _hasCachedResult;
    private long? _cachedIdleMilliseconds;
    private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;
    private bool _unavailabilityLogged;

    public LinuxIdleDetector(
        IIdleActivitySource source,
        int idleAfterSeconds = DefaultIdleAfterSeconds,
        ILogger? logger = null,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? cacheTtl = null)
    {
        _source = source;
        _idleAfterMilliseconds = Math.Clamp(idleAfterSeconds, MinIdleAfterSeconds, MaxIdleAfterSeconds) * 1000L;
        _logger = logger ?? NullLogger.Instance;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _cacheTtl = cacheTtl ?? DefaultCacheTtl;
    }

    /// <summary>The configured threshold (tests assert the config binding).</summary>
    public TimeSpan IdleAfter => TimeSpan.FromMilliseconds(_idleAfterMilliseconds);

    /// <inheritdoc/>
    public bool IsIdle
    {
        get
        {
            var idleMilliseconds = ProbeIdleMilliseconds();
            // §5.4: the toggle is authoritative — an unavailable idle source must NOT
            // suppress ticks (cached unavailability → NOT idle).
            return idleMilliseconds is { } ms ? ms >= _idleAfterMilliseconds : false;
        }
    }

    /// <summary>
    /// The RAW idle reading (Wave 3a §6.1 inactivity sampler): milliseconds since the
    /// last user activity, or null when unavailable. Shares the TTL cache + the
    /// once-per-episode unavailability log with <see cref="IsIdle"/> — back-to-back
    /// reads never spawn extra subprocesses.
    /// </summary>
    public long? TryGetIdleMilliseconds() => ProbeIdleMilliseconds();

    private long? ProbeIdleMilliseconds()
    {
        lock (_gate)
        {
            var now = _clock();
            if (_hasCachedResult && now - _cachedAt < _cacheTtl)
                return _cachedIdleMilliseconds;

            var idleMilliseconds = _source.TryGetIdleMilliseconds();
            if (idleMilliseconds is null)
            {
                // §5.4: the toggle is authoritative — an unavailable idle source must
                // NOT suppress work. Log once per episode, cache the unavailability
                // for the TTL so a broken D-Bus can't spawn a subprocess per call.
                if (!_unavailabilityLogged)
                {
                    _unavailabilityLogged = true;
                    _logger.LogWarning(
                        "Idle detection unavailable (org.freedesktop.ScreenSaver activity time) — treating the user as NOT idle; the recording toggle remains authoritative (§5.4)");
                }
            }
            else
            {
                _unavailabilityLogged = false; // recovered — re-arm the once-per-episode log
            }

            _hasCachedResult = true;
            _cachedIdleMilliseconds = idleMilliseconds;
            _cachedAt = now;
            return idleMilliseconds;
        }
    }
}
