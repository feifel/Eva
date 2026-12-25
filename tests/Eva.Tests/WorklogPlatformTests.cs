using System.Globalization;
using System.Text;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Vision;
using Eva.Backend.Services.Worklog;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Eva.Tests;

/// <summary>
/// Phase-4 Unit 3 — the real platform providers for the worklog pipeline (§6.2
/// degradation, §5.4 idle-vs-toggle): option binding for the new keys, the idle
/// threshold/gating logic (injectable clock + fake activity source), the D-Bus
/// activity-time wrapper (fake subprocess runner), the X11 parsing seams (property
/// text decode + /proc process name), session-type detection (env-injectable), the
/// honest degraded environment reasons, the platform factory wiring and the
/// pipeline gate driven by the REAL idle detector.
///
/// P/Invoke itself (libX11, qdbus) stays integration-probe territory — no fake
/// native-library gymnastics; the manual box probe covers the live read path.
/// </summary>
public sealed class WorklogPlatformTests
{
    // -- config binding (§6.9) ----------------------------------------------------------------

    [Fact]
    public void WorklogOptionsBind_NewKeys_ParseAndDefault()
    {
        var empty = WorklogOptions.Bind(new ConfigurationBuilder().Build());
        Assert.Equal(300, empty.IdleAfterSeconds); // 5 min default (§6.1 idle gate)
        Assert.False(empty.Stage1Capture);         // X11 auto capture off by default (§6.2)

        var configured = WorklogOptions.Bind(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Worklog:IdleAfterSeconds"] = "42",
                ["Worklog:Stage1Capture"] = "true",
            })
            .Build());
        Assert.Equal(42, configured.IdleAfterSeconds);
        Assert.True(configured.Stage1Capture);
    }

    [Fact]
    public void WorklogOptionsBind_InvalidIdle_ClampedOrDefault()
    {
        var negative = WorklogOptions.Bind(
            Config(("Worklog:IdleAfterSeconds", "-5")));
        Assert.Equal(LinuxIdleDetector.MinIdleAfterSeconds, negative.IdleAfterSeconds);

        var garbage = WorklogOptions.Bind(
            Config(("Worklog:IdleAfterSeconds", "abc"), ("Worklog:Stage1Capture", "maybe")));
        Assert.Equal(WorklogOptions.DefaultIdleAfterSeconds, garbage.IdleAfterSeconds);
        Assert.False(garbage.Stage1Capture);
    }

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value))
            .Build();

    // -- LinuxIdleDetector: threshold logic with an injectable clock --------------------------

    [Fact]
    public void LinuxIdleDetector_AtOrAboveThreshold_IsIdle_Below_IsNot()
    {
        var now = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        var source = new StubActivitySource { Milliseconds = 300_000 }; // exactly 5 min
        var detector = new LinuxIdleDetector(source, idleAfterSeconds: 300, clock: () => now);

        Assert.True(detector.IsIdle);

        now = now.AddSeconds(11); // past the TTL cache → refetch
        source.Milliseconds = 299_999;
        Assert.False(detector.IsIdle);

        now = now.AddSeconds(11);
        source.Milliseconds = 4_000_000;
        Assert.True(detector.IsIdle);
    }

    [Fact]
    public void LinuxIdleDetector_SourceUnavailable_NotIdle_LoggedOnce()
    {
        // §5.4: the toggle is authoritative — an unavailable idle source must NOT
        // suppress ticks, and the failure is logged ONCE (not per tick).
        var source = new StubActivitySource(); // unavailable (null)
        var logger = new CollectingLogger();
        var detector = new LinuxIdleDetector(source, 300, logger, clock: () => DateTimeOffset.UtcNow);

        Assert.False(detector.IsIdle);
        Assert.False(detector.IsIdle);
        Assert.False(detector.IsIdle);

        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Equal(1, source.Calls); // unavailability cached for the TTL
    }

    [Fact]
    public void LinuxIdleDetector_CachesWithinTtl_RefetchesAfter()
    {
        var now = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        var source = new StubActivitySource { Milliseconds = 1000 };
        var detector = new LinuxIdleDetector(source, 300, clock: () => now);

        Assert.False(detector.IsIdle); // call 1 → source
        Assert.False(detector.IsIdle); // cached
        Assert.False(detector.IsIdle); // cached
        Assert.Equal(1, source.Calls);

        now = now.AddSeconds(11); // past the 10 s TTL
        Assert.False(detector.IsIdle);
        Assert.Equal(2, source.Calls);
    }

    // -- D-Bus activity source: thin wrapper, fake runner -------------------------------------

    [Fact]
    public void DbusSource_ParsesMilliseconds_WithSessionIdleTimeFallback()
    {
        var runner = new StubDbusRunner();
        runner.Results.Enqueue((0, "1649866\n")); // KScreenLocker returns ms (verified on the box)
        var source = new DbusScreenSaverActivitySource(runner: runner.Run);

        Assert.Equal(1649866, source.TryGetIdleMilliseconds());

        var call = Assert.Single(runner.Calls);
        Assert.Equal("qdbus", call[0]);
        Assert.Equal("org.freedesktop.ScreenSaver", call[1]);
        Assert.Equal("/org/freedesktop/ScreenSaver", call[2]);
        Assert.Equal("org.freedesktop.ScreenSaver.GetSessionIdleTime", call[3]);
    }

    [Fact]
    public void DbusSource_FirstMethodMissing_FallsBackToActiveTime_ThenGivesUp()
    {
        // The Phase-4 brief assumed GetActivityTime; this box's KScreenLocker does not
        // expose it — the wrapper must degrade to GetActiveTime, then to unavailable.
        var runner = new StubDbusRunner();
        runner.Results.Enqueue((1, string.Empty));  // GetSessionIdleTime: UnknownMethod
        runner.Results.Enqueue((0, "5000\n"));       // GetActiveTime: ok (ms)
        var source = new DbusScreenSaverActivitySource(runner: runner.Run);
        Assert.Equal(5000, source.TryGetIdleMilliseconds());
        Assert.Equal("org.freedesktop.ScreenSaver.GetActiveTime", runner.Calls[1][3]);

        runner.Results.Clear();
        runner.Results.Enqueue((1, string.Empty));
        runner.Results.Enqueue((-1, string.Empty)); // timeout
        Assert.Null(source.TryGetIdleMilliseconds());
    }

    [Fact]
    public void DbusSource_GarbageOrNegative_IsUnavailable()
    {
        var runner = new StubDbusRunner();
        runner.Results.Enqueue((0, "not-a-number"));
        runner.Results.Enqueue((0, "-5"));
        var source = new DbusScreenSaverActivitySource(runner: runner.Run);
        Assert.Null(source.TryGetIdleMilliseconds());
    }

    [LinuxFact("needs Linux session/process facilities (X11, qdbus, sh)")]
    public void DbusSubprocess_HangingChild_KilledAndReaped_NoZombie()
    {
        // m3: after the timeout the child is killed AND reaped — it must not linger as a
        // zombie until process exit. The child reports its own PID ($$; the exec into
        // sleep keeps the same PID).
        var pidFile = Path.Combine(Path.GetTempPath(), $"eva-zombie-{Guid.NewGuid():N}.pid");
        try
        {
            var result = DbusSubprocess.Run(
                "/bin/sh",
                ["-c", $"echo $$ > '{pidFile}'; exec sleep 30"],
                TimeSpan.FromMilliseconds(200));

            Assert.Equal(-1, result.ExitCode); // timed out → kill path taken
            Assert.True(File.Exists(pidFile), "child never wrote its pid file");
            var childPid = int.Parse(File.ReadAllText(pidFile), CultureInfo.InvariantCulture);

            // Poll /proc: the PID must transition to GONE (reaped). Observing 'Z' (zombie)
            // or a permanently live PID (never killed) fails; a vanishing PID entry is
            // positive proof the runtime reaped it (waitpid completed).
            var deadline = DateTime.UtcNow.AddSeconds(5);
            var reaped = false;
            while (DateTime.UtcNow < deadline && !reaped)
            {
                var state = TryReadProcessState(childPid);
                Assert.NotEqual('Z', state); // a zombie means the kill path did not reap
                reaped = state is null;      // /proc entry gone → reaped
                if (!reaped)
                    Thread.Sleep(50);
            }
            Assert.True(reaped, $"child pid {childPid} was not reaped within 5 s (zombie or still alive)");
        }
        finally
        {
            try { File.Delete(pidFile); } catch (IOException) { }
        }
    }

    /// <summary>Reads <c>/proc/&lt;pid&gt;/stat</c> state; null = the entry is gone (reaped).</summary>
    private static char? TryReadProcessState(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            var commEnd = stat.LastIndexOf(')'); // comm may contain spaces/parens — state follows the LAST ')'
            return commEnd >= 0 && commEnd + 2 < stat.Length ? stat[commEnd + 2] : null;
        }
        catch (IOException) { return null; }               // no /proc entry → reaped
        catch (UnauthorizedAccessException) { return null; }
    }

    // -- X11 parsing seams (P/Invoke stays integration territory) ------------------------------

    [Fact]
    public void X11_DecodePropertyText_Utf8_Utf16_NulPadded_Unknown()
    {
        Assert.Equal("Eva — Rider",
            X11ForegroundWindowProvider.DecodePropertyText(8, Encoding.UTF8.GetBytes("Eva — Rider")));
        Assert.Equal("Rider",
            X11ForegroundWindowProvider.DecodePropertyText(16, Encoding.Unicode.GetBytes("Rider")));

        // NUL padding (X property buffers) is trimmed.
        Assert.Equal("x", X11ForegroundWindowProvider.DecodePropertyText(8, [(byte)'x', 0, 0]));

        // Empty / unsupported format (COMPOUND_TEXT etc.) → null → WM_NAME fallback.
        Assert.Null(X11ForegroundWindowProvider.DecodePropertyText(8, []));
        Assert.Null(X11ForegroundWindowProvider.DecodePropertyText(99, [1, 2, 3]));
    }

    [LinuxFact("/proc layout with a symlink; creating symlinks needs elevation on Windows")]
    public void X11_ReadProcessName_Comm_ThenExeFallback()
    {
        var root = Path.Combine(Path.GetTempPath(), $"eva-proc-{Guid.NewGuid():N}");
        try
        {
            // comm wins (kernel task name).
            Directory.CreateDirectory(Path.Combine(root, "4242"));
            File.WriteAllText(Path.Combine(root, "4242", "comm"), "konsole\n");
            Assert.Equal("konsole", X11ForegroundWindowProvider.ReadProcessName(4242, root));

            // No comm → basename of the /proc/<pid>/exe symlink.
            Directory.CreateDirectory(Path.Combine(root, "5252"));
            var target = Path.Combine(root, "real-binary");
            File.WriteAllText(target, string.Empty);
            File.CreateSymbolicLink(Path.Combine(root, "5252", "exe"), target);
            Assert.Equal("real-binary", X11ForegroundWindowProvider.ReadProcessName(5252, root));

            // Missing process / invalid pid → null, never throws.
            Assert.Null(X11ForegroundWindowProvider.ReadProcessName(999_999, root));
            Assert.Null(X11ForegroundWindowProvider.ReadProcessName(0, root));
            Assert.Null(X11ForegroundWindowProvider.ReadProcessName(-1, root));
        }
        finally
        {
            TestDirectory.Delete(root);
        }
    }

    // -- X11 per-tick connection lifecycle + IO error handler (§16 M2) --------------------------
    //    The seam is the connection factory itself (a thin recorder, not fake-libX11
    //    gymnastics): M2's contract is that NO Display survives between TryGetForeground
    //    calls — every call opens a fresh connection and closes it before returning.

    [Fact]
    public void X11_Provider_PerTickConnectionLifecycle_OpensAndClosesEveryCall()
    {
        var opened = 0;
        var closed = 0;
        var provider = new X11ForegroundWindowProvider(
            connectionFactory: () =>
            {
                opened++;
                return new RecordingX11Connection(onDispose: () => closed++);
            },
            displayEnvironment: () => ":0");

        Assert.True(provider.TryGetForeground(out var title, out var process));
        Assert.Equal("Eva — Rider", title);
        Assert.Equal("rider", process);

        Assert.True(provider.TryGetForeground(out _, out _));

        // One open + one close PER CALL — nothing is cached between ticks, so a dead/reset
        // X server can never leave the pipeline holding a stale connection (M2).
        Assert.Equal(2, opened);
        Assert.Equal(2, closed);
    }

    [Fact]
    public void X11_Provider_DeadServer_LogsOnce_BackoffSuppressesPerTickOpens()
    {
        // Log-once + 30 s backoff semantics survive the per-tick redesign: a dead server
        // never spams (one warning) and never burns a per-tick open attempt.
        var factoryCalls = 0;
        var logger = new CollectingLogger();
        var provider = new X11ForegroundWindowProvider(
            logger,
            connectionFactory: () =>
            {
                factoryCalls++;
                return null; // XOpenDisplay failed
            },
            displayEnvironment: () => ":0");

        Assert.False(provider.TryGetForeground(out _, out _));
        Assert.False(provider.TryGetForeground(out _, out _)); // within backoff — no second open
        Assert.False(provider.TryGetForeground(out _, out _)); // still within backoff

        Assert.Equal(1, factoryCalls);
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public void X11_Provider_NoDisplay_FactoryNeverCalled_LoggedOnce()
    {
        var factoryCalls = 0;
        var logger = new CollectingLogger();
        var provider = new X11ForegroundWindowProvider(
            logger,
            connectionFactory: () =>
            {
                factoryCalls++;
                return new RecordingX11Connection();
            },
            displayEnvironment: () => null); // DISPLAY unset

        Assert.False(provider.TryGetForeground(out _, out _));
        Assert.False(provider.TryGetForeground(out _, out _));

        Assert.Equal(0, factoryCalls); // no pointless P/Invoke without a display
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Information);
        Assert.Contains("DISPLAY not set", logger.Entries[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void X11_Provider_ReadFailure_NeverThrows_LoggedOnce()
    {
        // A throwing connection read must collapse to false (the pipeline tick no-ops),
        // never escape into the scheduler, and the failure is logged once per episode.
        var factoryCalls = 0;
        var logger = new CollectingLogger();
        var provider = new X11ForegroundWindowProvider(
            logger,
            connectionFactory: () =>
            {
                factoryCalls++;
                return new ThrowingX11Connection();
            },
            displayEnvironment: () => ":0");

        Assert.False(provider.TryGetForeground(out _, out _));
        Assert.False(provider.TryGetForeground(out _, out _)); // no backoff on read failure — retry allowed

        Assert.Equal(2, factoryCalls);
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
    }

    [LinuxFact("needs Linux session/process facilities (X11, qdbus, sh)")]
    public void X11Native_IoErrorHandler_DelegatePinned_RegistrationIdempotent()
    {
        try
        {
            // The handler delegate lives in a static field for the process lifetime (a GC'd
            // delegate called into by Xlib = UB), and XSetIOErrorHandler registration is
            // idempotent — the provider installs it before the first open.
            var handler = X11Native.IoErrorHandler;
            Assert.NotNull(handler);

            X11Native.EnsureIoErrorHandlerRegistered();
            Assert.True(X11Native.IsIoErrorHandlerRegistered);

            X11Native.EnsureIoErrorHandlerRegistered(); // second call: no re-registration
            Assert.True(X11Native.IsIoErrorHandlerRegistered);
            Assert.Same(handler, X11Native.IoErrorHandler);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // libX11 absent on this runner — the native registration is integration-probe
            // territory (the manual box probe covers it).
        }
    }

    // -- session-type detection (§6.2, env-injectable) ------------------------------------------

    [LinuxFact("needs Linux session/process facilities (X11, qdbus, sh)")]
    public void WorklogSessionType_Detect_EnvPrecedenceAndFallbacks()
    {
        string Env(params (string Key, string? Value)[] pairs) =>
            WorklogSessionType.Detect(key =>
            {
                foreach (var (k, v) in pairs)
                    if (k == key)
                        return v;
                return null;
            });

        // XDG_SESSION_TYPE wins, normalised.
        Assert.Equal("wayland", Env(("XDG_SESSION_TYPE", "wayland"), ("DISPLAY", ":0")));
        Assert.Equal("x11", Env(("XDG_SESSION_TYPE", " X11 "), ("WAYLAND_DISPLAY", "wayland-0")));

        // Fallbacks for stripped environments.
        Assert.Equal("x11", Env(("DISPLAY", ":0")));
        Assert.Equal("wayland", Env(("WAYLAND_DISPLAY", "wayland-0")));
        Assert.Equal("unknown", Env());
    }

    // -- honest degraded environment (§6.2 / Phase-4 item 4) ------------------------------------

    [Fact]
    public void LinuxWorklogEnvironment_ReasonsPerSession()
    {
        var x11 = new LinuxWorklogEnvironment("x11", stage1Capture: false, portalProbe: () => true);
        Assert.Equal("x11", x11.SessionType);
        Assert.False(x11.CaptureAvailable);
        Assert.Equal(LinuxWorklogEnvironment.X11Stage1OffReason, x11.Reason);

        // Stage1Capture flips ONLY the X11 path (Wayland pixel capture = portal, later).
        var x11On = new LinuxWorklogEnvironment("x11", stage1Capture: true);
        Assert.True(x11On.CaptureAvailable);
        Assert.Null(x11On.Reason);

        var waylandNoPortal = new LinuxWorklogEnvironment("wayland", stage1Capture: false, portalProbe: () => false);
        Assert.False(waylandNoPortal.CaptureAvailable);
        Assert.Equal(LinuxWorklogEnvironment.WaylandNoPortalReason, waylandNoPortal.Reason);

        var waylandPortal = new LinuxWorklogEnvironment("wayland", stage1Capture: true, portalProbe: () => true);
        Assert.False(waylandPortal.CaptureAvailable); // portal implementation is NOT this phase's scope
        Assert.Equal(LinuxWorklogEnvironment.WaylandPortalReason, waylandPortal.Reason);

        var unknown = new LinuxWorklogEnvironment("unknown", stage1Capture: false);
        Assert.False(unknown.CaptureAvailable);
        Assert.Equal(LinuxWorklogEnvironment.UnknownSessionReason, unknown.Reason);
    }

    [Fact]
    public async Task LinuxWorklogEnvironment_Stage1Enabled_SnapshotNull_LoggedOnce()
    {
        // The seam reports available when the operator enables it, but the XGetImage
        // snapshot path is unimplemented on this machine class — an honest null,
        // logged once (never per tick).
        var logger = new CollectingLogger();
        var env = new LinuxWorklogEnvironment("x11", stage1Capture: true, logger: logger);

        Assert.Null(await env.TryCaptureSnapshotAsync());
        Assert.Null(await env.TryCaptureSnapshotAsync());

        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
    }

    // -- platform factory wiring -----------------------------------------------------------------

    [LinuxFact("needs Linux session/process facilities (X11, qdbus, sh)")]
    public void WorklogPlatformFactory_X11Session_RealProviders()
    {
        var platform = WorklogPlatformFactory.Create(new ConfigurationBuilder().Build(), sessionType: "x11");
        try
        {
            Assert.IsType<X11ForegroundWindowProvider>(platform.Foreground);
            Assert.IsType<LinuxIdleDetector>(platform.Idle);
            var env = Assert.IsType<LinuxWorklogEnvironment>(platform.Environment);
            Assert.Equal("x11", env.SessionType);
            Assert.False(env.CaptureAvailable);
            Assert.Equal("linux-x11", platform.Description);
        }
        finally
        {
            (platform.Environment as IDisposable)?.Dispose();
            (platform.Foreground as IDisposable)?.Dispose();
        }
    }

    [LinuxFact("needs Linux session/process facilities (X11, qdbus, sh)")]
    public void WorklogPlatformFactory_WaylandAndUnknown_DegradeVisibly()
    {
        var config = new ConfigurationBuilder().Build();

        var wayland = WorklogPlatformFactory.Create(config, sessionType: "wayland");
        Assert.IsType<DegradedForegroundWindowProvider>(wayland.Foreground);
        Assert.IsType<LinuxIdleDetector>(wayland.Idle);
        var waylandEnv = Assert.IsType<LinuxWorklogEnvironment>(wayland.Environment);
        Assert.Equal("wayland", waylandEnv.SessionType);

        // §6.2: Wayland blocks window enumeration BY DESIGN — never fake a context.
        Assert.False(wayland.Foreground.TryGetForeground(out var title, out var process));
        Assert.Null(title);
        Assert.Null(process);

        var unknown = WorklogPlatformFactory.Create(config, sessionType: "unknown");
        Assert.IsType<DegradedForegroundWindowProvider>(unknown.Foreground);
        Assert.IsType<LinuxWorklogEnvironment>(unknown.Environment);
    }

    [LinuxFact("needs Linux session/process facilities (X11, qdbus, sh)")]
    public void WorklogPlatformFactory_Stage1Capture_FlipsX11Availability()
    {
        var platform = WorklogPlatformFactory.Create(
            Config(("Worklog:Stage1Capture", "true")), sessionType: "x11");
        try
        {
            var env = Assert.IsType<LinuxWorklogEnvironment>(platform.Environment);
            Assert.True(env.CaptureAvailable);
            Assert.Null(env.Reason);
        }
        finally
        {
            (platform.Environment as IDisposable)?.Dispose();
            (platform.Foreground as IDisposable)?.Dispose();
        }
    }

    // -- pipeline gate driven by the REAL idle detector ------------------------------------------

    [Fact]
    public async Task Pipeline_RealIdleDetector_GatesTicks_AlwaysOn()
    {
        using var rig = new WorklogTestRig();
        var now = DateTimeOffset.UtcNow;
        var source = new StubActivitySource { Milliseconds = 400_000 }; // idle: 400 s > 300 s
        var idle = new LinuxIdleDetector(source, idleAfterSeconds: 300, clock: () => now);

        var pipeline = new WorklogPipelineService(
            idle, rig.Foreground, rig.Capture,
            new MockVisionProvider(available: false), new VisionOptions(),
            rig.Session, rig.VaultService,
            new WorklogOptions { Rules = [WorklogTestRig.Rule("Eva", ".*")] },
            clock: () => rig.Now);

        // Wave 2b: no recording-toggle gate anymore — the IDLE detector is the only
        // gate left until Wave 3's real segment model.

        // Idle → the tick is suppressed (gate, §6.1).
        await pipeline.TickOnceAsync();
        Assert.Empty(rig.Entries());

        // Active → the very same pipeline records with the stage-0 context.
        now = now.AddSeconds(11); // past the detector's TTL cache
        source.Milliseconds = 1000;
        await pipeline.TickOnceAsync();
        Assert.Single(rig.Entries());
    }

    // -- helpers --------------------------------------------------------------------------------

    /// <summary>Activity source stub (milliseconds + availability + call count).</summary>
    private sealed class StubActivitySource : IIdleActivitySource
    {
        public long? Milliseconds { get; set; }
        public int Calls { get; private set; }

        public long? TryGetIdleMilliseconds()
        {
            Calls++;
            return Milliseconds;
        }
    }

    /// <summary>
    /// Per-tick connection recorder (M2 seam): succeeds with a canned context and
    /// reports dispose, so tests can prove every open is closed within its call.
    /// </summary>
    private sealed class RecordingX11Connection : IX11Connection
    {
        private readonly Action? _onDispose;

        public RecordingX11Connection(Action? onDispose = null) => _onDispose = onDispose;

        public bool TryReadForeground(out string? windowTitle, out string? processName)
        {
            windowTitle = "Eva — Rider";
            processName = "rider";
            return true;
        }

        public void Dispose() => _onDispose?.Invoke();
    }

    /// <summary>Connection whose read throws — proves TryGetForeground never escapes.</summary>
    private sealed class ThrowingX11Connection : IX11Connection
    {
        public bool TryReadForeground(out string? windowTitle, out string? processName)
        {
            windowTitle = null;
            processName = null;
            throw new InvalidOperationException("simulated X read failure");
        }

        public void Dispose() { /* nothing to release */ }
    }

    /// <summary>qdbus runner stub: queued results + recorded calls.</summary>
    private sealed class StubDbusRunner
    {
        public Queue<(int ExitCode, string StdOut)> Results { get; } = new();
        public List<string[]> Calls { get; } = [];

        public (int ExitCode, string StdOut) Run(string executable, IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            Calls.Add([executable, ..arguments]);
            return Results.Count > 0 ? Results.Dequeue() : (-1, string.Empty);
        }
    }

    /// <summary>Minimal ILogger that records entries for log-once assertions.</summary>
    private sealed class CollectingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        private readonly object _gate = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_gate)
                Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
