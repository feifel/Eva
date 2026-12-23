using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Eva.Shell.Services;

/// <summary>WDA_EXCLUDEFROMCAPTURE on Eva's own windows, only for the duration of a capture.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsCaptureAffinity
{
    private const uint None = 0x00, ExcludeFromCapture = 0x11;

    /// <summary>Every visible top-level window of this process — popups, flyouts and tooltips too.</summary>
    public static IReadOnlyList<nint> ExcludeProcessWindows()
    {
        var windows = new List<nint>();
        EnumWindows((window, unused) =>
        {
            _ = GetWindowThreadProcessId(window, out var pid);
            if (pid == Environment.ProcessId && IsWindowVisible(window)
                && SetWindowDisplayAffinity(window, ExcludeFromCapture))
                windows.Add(window);
            return true;
        }, 0);
        return windows;
    }

    public static void Exclude(nint window) => SetWindowDisplayAffinity(window, ExcludeFromCapture);

    /// <summary>Same property name the backend reads (Win32Desktop.OwnWindowProperty).</summary>
    public static void MarkAsEva(nint window) => SetPropW(window, "Eva.OwnWindow", 1);

    public static void Restore(IReadOnlyList<nint> windows)
    {
        foreach (var window in windows)
            SetWindowDisplayAffinity(window, None);
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);

    private delegate bool EnumWindowProc(nint window, nint param);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowProc callback, nint param);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetPropW(nint window, string name, nint value);
}
