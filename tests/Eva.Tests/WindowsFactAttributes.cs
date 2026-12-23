namespace Eva.Tests;

/// <summary>A test of a Windows-only behaviour; reported as skipped elsewhere.</summary>
internal sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "Windows only";
    }
}

/// <summary>Needs a real, unlocked desktop with a monitor and WGC; skipped otherwise.</summary>
internal sealed class InteractiveDesktopFactAttribute : FactAttribute
{
    public InteractiveDesktopFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "Windows only";
        else if (!Environment.UserInteractive || Eva.Backend.Services.Capture.Windows.Win32Desktop.IsSessionLocked()
                 || Eva.Backend.Services.Capture.Windows.Win32Desktop.Monitors().Count == 0
                 || !Eva.Backend.Services.Capture.Windows.WgcCapture.IsSupported)
            Skip = "needs an unlocked interactive desktop with screen capture";
    }
}

/// <summary>Runs alone, so process-wide handle/memory measurements are meaningful.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class DesktopCollection
{
    public const string Name = "desktop";
}

/// <summary>Theory counterpart of <see cref="WindowsFactAttribute"/>.</summary>
internal sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "Windows only";
    }
}
