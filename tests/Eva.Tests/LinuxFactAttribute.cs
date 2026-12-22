namespace Eva.Tests;

/// <summary>A test of a genuinely Linux-only facility; reported as skipped elsewhere.</summary>
internal sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute(string reason)
    {
        if (!OperatingSystem.IsLinux())
            Skip = $"Linux only: {reason}";
    }
}
