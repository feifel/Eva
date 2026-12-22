using Eva.Backend.Abstractions;
using Eva.Backend.Services.Worklog;
using Microsoft.Extensions.DependencyInjection;

namespace Eva.Tests;

/// <summary>
/// Phase-4 Unit 3 DI resolution through the REAL Program.cs wiring (shared hermetic
/// <see cref="EvaApiFactory"/>, collection "eva-api"): on Linux the worklog seams
/// resolve to the REAL platform implementations — the honest environment, the D-Bus
/// idle gate and the session-appropriate stage-0 provider — while the app stays
/// model-free (§13: nothing here spawns a model or a sidecar).
/// </summary>
[Collection("eva-api")]
public sealed class WorklogPlatformDiTests(EvaApiFactory factory)
{
    [Fact]
    public void Linux_HostResolvesRealWorklogPlatform()
    {
        if (!OperatingSystem.IsLinux())
            return; // Phases 0–6 are Linux-only (§14); Windows resolves the §13 fakes

        // The real environment — with the REAL startup session type.
        var environment = factory.Services.GetRequiredService<IWorklogEnvironment>();
        var linux = Assert.IsType<LinuxWorklogEnvironment>(environment);
        Assert.Equal(WorklogSessionType.Detect(), linux.SessionType);
        Assert.False(string.IsNullOrWhiteSpace(linux.SessionType));

        // One environment instance backs both interfaces (the probe extends the env).
        Assert.Same(linux, factory.Services.GetRequiredService<IWorklogCaptureProbe>());

        // The real idle gate (ScreenSaver D-Bus), threshold from config.
        var idle = Assert.IsType<LinuxIdleDetector>(factory.Services.GetRequiredService<IIdleDetector>());
        Assert.Equal(TimeSpan.FromSeconds(WorklogOptions.DefaultIdleAfterSeconds), idle.IdleAfter);

        // Stage 0: X11 sessions get the real libX11 provider; wayland/unknown degrade
        // visibly instead of faking window contexts (§6.2).
        var foreground = factory.Services.GetRequiredService<IForegroundWindowProvider>();
        if (WorklogSessionType.Detect() == WorklogSessionType.X11)
            Assert.IsType<X11ForegroundWindowProvider>(foreground);
        else
            Assert.IsType<DegradedForegroundWindowProvider>(foreground);
    }
}
