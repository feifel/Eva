using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Eva.Backend.Services.Capture.Windows;

/// <summary>A monitor in physical (per-monitor DPI aware) screen coordinates.</summary>
public sealed record MonitorInfo(nint Handle, int X, int Y, int Width, int Height, bool Primary);

/// <summary>user32 / wtsapi32 access: foreground window, monitors, input idle time, session lock.</summary>
[SupportedOSPlatform("windows")]
public static class Win32Desktop
{
    public static bool TryGetForeground(out nint window, out string? title, out string? processName)
    {
        window = GetForegroundWindow();
        title = null;
        processName = null;
        return window != 0 && TryDescribe(window, out title, out processName);
    }

    /// <summary>Title and process name of one window.</summary>
    public static bool TryDescribe(nint window, out string? title, out string? processName)
    {
        var buffer = new char[1024];
        var length = GetWindowTextW(window, buffer, buffer.Length);
        title = length > 0 ? new string(buffer, 0, length) : null;
        _ = GetWindowThreadProcessId(window, out var pid);
        processName = ProcessName(pid);

        // UWP apps are hosted: the real process owns a child window.
        if (string.Equals(processName, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
        {
            uint hosted = 0;
            var host = pid;
            EnumChildWindows(window, (child, unused) =>
            {
                _ = GetWindowThreadProcessId(child, out var childPid);
                if (childPid == host)
                    return true;
                hosted = childPid;
                return false;
            }, 0);
            if (hosted != 0)
                processName = ProcessName(hosted) ?? processName;
        }

        return title is not null || processName is not null;
    }

    public static bool IsMinimized(nint window) => IsIconic(window);

    /// <summary>Window property the shell sets on its widget (same literal in Eva.Shell).</summary>
    public const string OwnWindowProperty = "Eva.OwnWindow";

    /// <summary>True when the window belongs to this process, an Eva.* process, or a process
    /// owning a marked window (covers a <c>dotnet</c>-hosted shell and its popups).</summary>
    public static bool IsEvaWindow(nint window)
    {
        _ = GetWindowThreadProcessId(window, out var pid);
        if (pid == Environment.ProcessId || ProcessName(pid) is "Eva.Shell" or "Eva.Backend")
            return true;

        var marked = false;
        EnumWindows((candidate, unused) =>
        {
            _ = GetWindowThreadProcessId(candidate, out var owner);
            if (owner == pid && GetPropW(candidate, OwnWindowProperty) != 0)
                marked = true;
            return !marked;
        }, 0);
        return marked;
    }

    public static IReadOnlyList<MonitorInfo> Monitors()
    {
        var monitors = new List<MonitorInfo>();
        // Physical pixels regardless of the host's DPI awareness (-4 = per-monitor v2).
        var previous = SetThreadDpiAwarenessContext(-4);
        try
        {
            EnumDisplayMonitors(0, 0, (handle, _, _, _) =>
            {
                var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfoW(handle, ref info))
                {
                    var r = info.rcMonitor;
                    monitors.Add(new MonitorInfo(handle, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top,
                        (info.dwFlags & 1) != 0));
                }

                return true;
            }, 0);
        }
        finally
        {
            if (previous != 0)
                SetThreadDpiAwarenessContext(previous);
        }

        return monitors;
    }

    /// <summary>Time since the last keyboard/mouse input of this session; null when unavailable.</summary>
    public static TimeSpan? IdleTime()
    {
        var info = new LASTINPUTINFO { cbSize = 8 };
        if (!GetLastInputInfo(ref info))
            return null;
        // Both are 32-bit millisecond tick counts; unsigned subtraction survives the wrap.
        return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.dwTime));
    }

    /// <summary>True when the session is locked or not the active one; false when unknown.</summary>
    public static bool IsSessionLocked()
    {
        const int WtsSessionInfoEx = 25;
        if (!WTSQuerySessionInformationW(0, -1, WtsSessionInfoEx, out var buffer, out var bytes))
            return false;
        try
        {
            // WTSINFOEXW: Level, (padding), SessionId @8, SessionState @12, SessionFlags @16.
            if (bytes < 20 || Marshal.ReadInt32(buffer) != 1)
                return false;
            return IsLockedState(Marshal.ReadInt32(buffer, 12), Marshal.ReadInt32(buffer, 16));
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    /// <summary>WTS_CONNECTSTATE_CLASS 0 = active; SessionFlags 0 = WTS_SESSIONSTATE_LOCK.</summary>
    public static bool IsLockedState(int sessionState, int sessionFlags) =>
        sessionState != 0 || sessionFlags == 0;

    private static string? ProcessName(uint pid)
    {
        if (pid == 0)
            return null;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private delegate bool EnumWindowProc(nint window, nint param);
    private delegate bool MonitorEnumProc(nint monitor, nint hdc, nint rect, nint data);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO { public uint cbSize, dwTime; }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(nint window, [Out] char[] text, int max);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, EnumWindowProc callback, nint param);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowProc callback, nint param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint GetPropW(nint window, string name);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(nint hdc, nint clip, MonitorEnumProc callback, nint data);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfoW(nint monitor, ref MONITORINFO info);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
    [DllImport("wtsapi32.dll")] private static extern bool WTSQuerySessionInformationW(nint server, int sessionId, int infoClass, out nint buffer, out int bytes);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(nint buffer);
}
