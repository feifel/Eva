using System.Net;
using System.Net.Sockets;
using Eva.Backend.Services.Processes;

namespace Eva.Tests;

/// <summary>
/// <see cref="ManagedProcessHost"/> lifecycle (§6.5 sidecar / §6.6 llama-server): lazy
/// start, health gate via an injected HTTP fake, crash detection with restart, idle
/// auto-stop, DisposeAsync, per-run API keys — driven by fake <c>sleep</c> children, so
/// no real server is involved. Spawns processes → <c>SerialEnv</c> collection.
/// </summary>
[Collection("SerialEnv")]
public sealed class ManagedProcessHostTests : IDisposable
{
    private readonly TempDirectory _dir = new("eva-prochost");

    public void Dispose() => _dir.Dispose();

    private static ManagedProcessOptions Options(
        string name,
        string fileName,
        Func<int, string?, IReadOnlyList<string>>? buildArguments = null,
        HttpMessageHandler? httpHandler = null,
        string? healthPath = "/health",
        bool useApiKey = false,
        TimeSpan? idleTimeout = null,
        TimeSpan? healthTimeout = null,
        TimeSpan? gracefulStopTimeout = null) => new()
    {
        Name = name,
        FileName = fileName,
        BuildArguments = buildArguments ?? ((_, _) => []),
        HealthPath = healthPath,
        UseApiKey = useApiKey,
        IdleTimeout = idleTimeout,
        HealthTimeout = healthTimeout ?? TimeSpan.FromSeconds(10),
        GracefulStopTimeout = gracefulStopTimeout,
        HttpHandler = httpHandler,
    };

    /// <summary>Fake child: records its own PID, then idles in <c>sleep</c>.</summary>
    private string WriteSleepScript(string pidFile, int sleepSeconds)
    {
        if (OperatingSystem.IsWindows())
            return FakeChild.Create(_dir.Root, $"child-{Guid.NewGuid():N}", pidFile);

        var path = Path.Combine(_dir.Root, $"child-{Guid.NewGuid():N}.sh");
        File.WriteAllText(path, $"#!/bin/sh\necho $$ > '{pidFile}'\nexec sleep {sleepSeconds}\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    // -- lazy start ------------------------------------------------------------------------

    [Fact]
    public async Task LazyStart_NoProcessUntilFirstUse_ThenHealthy()
    {
        var pidFile = _dir.Combine("lazy-child.pid");
        var script = WriteSleepScript(pidFile, 60);
        var handler = new StubHttpHandler(_ => StubHttpHandler.Ok());
        await using var host = new ManagedProcessHost(Options("test-lazy", script, httpHandler: handler));

        // Nothing spawned before first use (§13 MockProvider discipline).
        Assert.False(host.IsRunning);
        Assert.Null(host.ProcessId);
        Assert.Null(host.BaseUrl);
        Assert.Equal(0, handler.RequestCount);

        var url = await host.EnsureRunningAsync();

        Assert.True(host.IsRunning);
        Assert.NotNull(host.ProcessId);
        Assert.Equal(new Uri($"http://127.0.0.1:{host.Port}"), url);
        Assert.True(url.IsLoopback); // §9: 127.0.0.1 only
        Assert.InRange(host.Port, 1024, 65_534);
        Assert.True(handler.RequestCount >= 1); // health-gated startup
        var pid = int.Parse(await TestWait.ReadWhenReadyAsync(pidFile, "child to record its PID"));
        await host.StopAsync();
        await TestWait.UntilAsync(() => TestWait.IsProcessGone(pid), $"pid {pid} to exit after StopAsync");
        Assert.False(host.IsRunning);
        Assert.Null(host.BaseUrl);
    }

    // -- health gate -------------------------------------------------------------------------

    [Fact]
    public async Task HealthGate_RetriesUntilReady_NotBefore()
    {
        var attempts = 0;
        var handler = new StubHttpHandler(_ =>
        {
            var attempt = Interlocked.Increment(ref attempts);
            return attempt < 3
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : StubHttpHandler.Ok();
        });
        await using var host = new ManagedProcessHost(Options(
            "test-healthgate", FakeChild.Sleep, (_, _) => ["60"], httpHandler: handler,
            healthTimeout: TimeSpan.FromSeconds(15)));

        var url = await host.EnsureRunningAsync();

        Assert.True(host.IsRunning);
        Assert.True(url.IsLoopback);
        Assert.True(attempts >= 3); // two 503s, then 200 — only then is it "ready"
    }

    [Fact]
    public async Task HealthGate_ConnectionRefusedDuringBoot_RetriesUntilServerBinds()
    {
        // llama-server loads its model before binding the port — early probes get
        // "connection refused" (HttpRequestException), not an HTTP response. The gate
        // must treat that as "not ready yet" and keep polling until the health timeout
        // (found by the Phase-3 smoke test against a real 463 MB model load).
        var attempts = 0;
        var handler = new StubHttpHandler(_ =>
        {
            var attempt = Interlocked.Increment(ref attempts);
            if (attempt < 3)
                throw new HttpRequestException(
                    "Connection refused (127.0.0.1:0)",
                    new SocketException((int)SocketError.ConnectionRefused));
            return StubHttpHandler.Ok();
        });
        await using var host = new ManagedProcessHost(Options(
            "test-refused", FakeChild.Sleep, (_, _) => ["60"], httpHandler: handler,
            healthTimeout: TimeSpan.FromSeconds(15)));

        var url = await host.EnsureRunningAsync();

        Assert.True(host.IsRunning);
        Assert.True(url.IsLoopback);
        Assert.True(attempts >= 3); // two refused, then 200 — only then is it "ready"
    }

    [Fact]
    public async Task HealthGate_Timeout_ThrowsAndKillsChild_NoOrphans()
    {
        var pidFile = _dir.Combine("timeout-child.pid");
        var script = WriteSleepScript(pidFile, 60);
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        await using var host = new ManagedProcessHost(Options(
            "test-healthgate-timeout", script, httpHandler: handler,
            healthTimeout: TimeSpan.FromSeconds(1)));

        var ex = await Assert.ThrowsAsync<ManagedProcessException>(() => host.EnsureRunningAsync());

        Assert.Contains("timed out", ex.Message);
        var pid = int.Parse(await TestWait.ReadWhenReadyAsync(pidFile, "child to record its PID"));
        await TestWait.UntilAsync(() => TestWait.IsProcessGone(pid), $"failed start's pid {pid} to be killed");
        Assert.False(host.IsRunning);
    }

    // -- crash detection → restart on next use ---------------------------------------------------

    [Fact]
    public async Task Crash_RestartsOnNextUse_WithFreshProcess()
    {
        // Child exits after ~1 s; the 750 ms startup grace elapses while it is still
        // alive, so the first EnsureRunningAsync succeeds — then it "crashes".
        await using var host = new ManagedProcessHost(Options(
            "test-crash", FakeChild.Sleep, (_, _) => ["1"], healthPath: null));

        await host.EnsureRunningAsync();
        var firstPid = host.ProcessId!.Value;

        await TestWait.UntilAsync(() => host.Crashed, "crash detection via Exited event", TimeSpan.FromSeconds(5));
        Assert.False(host.IsRunning);

        var secondUrl = await host.EnsureRunningAsync(); // restart on next use (§6.6)

        Assert.True(host.IsRunning);
        var secondPid = host.ProcessId!.Value;
        Assert.NotEqual(firstPid, secondPid);
        Assert.False(host.Crashed); // reset by the fresh start
        Assert.True(secondUrl.IsLoopback);

        await host.StopAsync();
        await TestWait.UntilAsync(() => TestWait.IsProcessGone(secondPid), $"pid {secondPid} to exit");
        await TestWait.UntilAsync(() => TestWait.IsProcessGone(firstPid), "first pid gone");
    }

    // -- idle auto-stop (§6.5) ----------------------------------------------------------------------

    [Fact]
    public async Task IdleAutoStop_StopsProcessByPid_NoOrphans()
    {
        var pidFile = _dir.Combine("idle-child.pid");
        var script = WriteSleepScript(pidFile, 60);
        await using var host = new ManagedProcessHost(Options(
            "test-idle", script, idleTimeout: TimeSpan.FromSeconds(1), healthPath: null));

        await host.EnsureRunningAsync();
        var pid = host.ProcessId!.Value;
        Assert.True(host.IsRunning);

        // Idle timeout 1 s → the monitor (2 s tick) must stop it without any further call.
        await TestWait.UntilAsync(() => !host.IsRunning, "idle auto-stop", TimeSpan.FromSeconds(10));

        await TestWait.UntilAsync(() => TestWait.IsProcessGone(pid), $"idle-stopped pid {pid} to be gone");
        Assert.Null(host.ProcessId);
    }

    /// <summary>
    /// M2 regression: the idle auto-stop used to run StopCoreAsync WITHOUT the gate and
    /// WITHOUT _stopping — every graceful idle stop was flagged as a crash (the Exited
    /// handler's `!_stopping` branch) and raced explicit Stop/Dispose. The stop must now
    /// be graceful (Crashed stays false) and the next use must start a fresh instance.
    /// </summary>
    [Fact]
    public async Task IdleAutoStop_NotFlaggedCrash_RestartsFreshOnNextUse()
    {
        var pidFile = _dir.Combine("idle-nocrash-child.pid");
        var script = WriteSleepScript(pidFile, 60); // `exec sleep` exits promptly on SIGTERM
        await using var host = new ManagedProcessHost(Options(
            "test-idle-nocrash", script, idleTimeout: TimeSpan.FromSeconds(1),
            healthPath: null, gracefulStopTimeout: TimeSpan.FromSeconds(2)));

        await host.EnsureRunningAsync();
        var firstPid = host.ProcessId!.Value;

        // Idle window 1 s → the monitor (2 s tick clamp) auto-stops without any call.
        await TestWait.UntilAsync(() => !host.IsRunning, "idle auto-stop", TimeSpan.FromSeconds(10));
        await TestWait.UntilAsync(() => TestWait.IsProcessGone(firstPid), $"idle-stopped pid {firstPid} to be gone");

        Assert.False(host.Crashed); // graceful idle stop — NOT a crash (M2)

        // Restart-on-next-use still works: fresh PID, running, unflagged.
        await host.EnsureRunningAsync();
        Assert.True(host.IsRunning);
        var secondPid = host.ProcessId!.Value;
        Assert.NotEqual(firstPid, secondPid);
        Assert.False(host.Crashed);

        await host.StopAsync();
        await TestWait.UntilAsync(() => TestWait.IsProcessGone(secondPid), $"second pid {secondPid} to be gone");
    }

    [Fact]
    public async Task ExplicitStop_Graceful_NotFlaggedCrash()
    {
        var pidFile = _dir.Combine("explicit-stop-child.pid");
        var script = WriteSleepScript(pidFile, 60);
        await using var host = new ManagedProcessHost(Options(
            "test-stop-nocrash", script, healthPath: null));

        await host.EnsureRunningAsync();
        var pid = host.ProcessId!.Value;

        await host.StopAsync();

        Assert.False(host.Crashed); // explicit stop is graceful, never a crash
        await TestWait.UntilAsync(() => TestWait.IsProcessGone(pid), $"stopped pid {pid} to be gone");
    }

    [Fact]
    public async Task IdleTimeout_Null_Resident_NoAutoStop()
    {
        await using var host = new ManagedProcessHost(Options(
            "test-resident", FakeChild.Sleep, (_, _) => ["60"], healthPath: null, idleTimeout: null));

        await host.EnsureRunningAsync();

        // Resident policy (§6.6 VisionPsy2): stays up well beyond any idle window.
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.True(host.IsRunning);

        await host.StopAsync();
    }

    // -- DisposeAsync ------------------------------------------------------------------------------

    [Fact]
    public async Task DisposeAsync_StopsEverything_AndRejectsFurtherUse()
    {
        var pidFile = _dir.Combine("dispose-child.pid");
        var script = WriteSleepScript(pidFile, 60);
        var host = new ManagedProcessHost(Options("test-dispose", script, healthPath: null));

        await host.EnsureRunningAsync();
        var pid = host.ProcessId!.Value;

        await host.DisposeAsync();

        Assert.False(host.IsRunning);
        await TestWait.UntilAsync(() => TestWait.IsProcessGone(pid), $"disposed pid {pid} to be gone");

        await host.DisposeAsync(); // idempotent
        await Assert.ThrowsAsync<ObjectDisposedException>(() => host.EnsureRunningAsync());
    }

    // -- API key (§9) --------------------------------------------------------------------------------

    [Fact]
    public async Task ApiKey_RandomPerStart_SentAsBearerOnHealthProbe()
    {
        string? lastAuthorization = null;
        var handler = new StubHttpHandler(request =>
        {
            lastAuthorization = request.Headers.Authorization?.ToString();
            return StubHttpHandler.Ok();
        });
        await using var host = new ManagedProcessHost(Options(
            "test-apikey", FakeChild.Sleep, (_, _) => ["60"],
            httpHandler: handler, useApiKey: true));

        await host.EnsureRunningAsync();
        var firstKey = host.ApiKey!;
        Assert.Matches("^[0-9a-fA-F]{64}$", firstKey); // 32 random bytes, hex
        Assert.Equal($"Bearer {firstKey}", lastAuthorization); // §6.6 API-key header

        await host.StopAsync();
        await host.EnsureRunningAsync();
        var secondKey = host.ApiKey!;

        Assert.NotEqual(firstKey, secondKey); // random per start — never reused
        Assert.Equal($"Bearer {secondKey}", lastAuthorization);
    }
}
