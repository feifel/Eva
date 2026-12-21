using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Eva.Backend.Services.Processes;

/// <summary>
/// POSIX signal helper for graceful child shutdown. Binding rule: Eva only ever signals
/// processes it started itself, by PID (§6.6 "never pkill" — a pattern match could hit
/// the user-managed Strata server or any other local process).
/// </summary>
internal static class ProcessSignals
{
    public const int SigTerm = 15;
    public const int SigKill = 9;

    [DllImport("libc", EntryPoint = "kill")]
    private static extern int KillNative(int pid, int signal);

    /// <summary>
    /// Sends <paramref name="signal"/> to the process. Returns <c>false</c> when the
    /// process already exited or the signal could not be delivered (caller falls back
    /// to <see cref="Process.Kill"/>). Only meaningful on Unix-like systems.
    /// </summary>
    public static bool Send(Process process, int signal)
    {
        try
        {
            if (process.HasExited)
                return false;
            return KillNative(process.Id, signal) == 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        {
            return false; // no libc signal API on this platform — caller falls back
        }
    }

    /// <summary>True when the graceful-signal path is available (Linux/macOS).</summary>
    public static bool IsSupported =>
        OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD();
}
