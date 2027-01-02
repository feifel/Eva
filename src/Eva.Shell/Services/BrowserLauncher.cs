using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Eva.Shell.Services;

/// <summary>Opens URLs in the user's default browser (⛶ Maximized, §5.1/§5.5).</summary>
public interface IBrowserLauncher
{
    void Open(string url);

    /// <summary>Opens <paramref name="url"/> preferring a DEDICATED, REUSED window —
    /// the user's 2027-01-02 request: "try to always open it in the same tab". On
    /// Windows a Chromium browser (Edge first — the corporate default — then Chrome)
    /// is launched in app mode for the fixed Eva URL; the window this launcher opened
    /// is REMEMBERED and re-activated on every later call instead of spawning
    /// duplicates (Chromium's own app-window reuse proved unreliable on the work
    /// machine's Edge — startup boost hands the launch off to the running browser,
    /// which opened a fresh window per click). Every other platform (or no Chromium
    /// browser found) falls back to <see cref="Open"/> (default-browser shell
    /// execute).</summary>
    void OpenSticky(string url);
}

/// <summary>
/// Cross-platform default-browser launch — UseShellExecute maps to xdg-open on Linux
/// and ShellExecute on Windows. The sticky (same-window) path adds a Windows-only
/// Chromium app-mode branch behind the SAME interface (runtime OS guard — the shell
/// stays cross-platform net10.0, the pattern TrayController.AttachWindow already uses).
/// </summary>
public sealed class BrowserLauncher : IBrowserLauncher
{
    /// <summary>The hwnd of the app window this launcher opened last (0 = none).
    /// Static because the launcher is a long-lived singleton, but the state belongs
    /// to the browser session, not to an instance — two widget instances on one
    /// desktop must share ONE remembered window.</summary>
    private static long _stickyWindowHwnd;

    /// <summary>The pid owning <see cref="_stickyWindowHwnd"/> at track time. Windows
    /// RECYCLES HWNDs: without this, a closed app window's handle can come back as
    /// another application's window and every 🗖 click would re-activate that foreign
    /// window until restart (review m3).</summary>
    private static int _stickyWindowPid;

    public void Open(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            // No browser / no desktop session — must not take the widget down.
            Debug.WriteLine($"[Eva.Shell] failed to open '{url}': {ex.Message}");
        }
    }

    public void OpenSticky(string url)
    {
        if (OperatingSystem.IsWindows() && TryFindChromiumBrowser(out var exe))
        {
            if (TryActivateStickyWindow())
                return; // the remembered window is still open — no duplicate launch

            try
            {
                // review n1: the before-snapshot enumerates browser processes on the
                // CALLING (UI) thread — milliseconds at desktop scale, acceptable; only
                // the polling tracking pass below is guaranteed off-thread.
                var before = SnapshotBrowserWindows();
                Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    // review n3: the URL is a fixed loopback literal today, but strip
                    // quotes anyway so a future free-form config cannot break out of
                    // the --app argument.
                    Arguments = $"--app=\"{url.Replace("\"", string.Empty)}\"",
                    UseShellExecute = false,
                });
                TrackStickyWindow(before);
                return;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Eva.Shell] app-mode launch failed, falling back to shell execute: {ex.Message}");
            }
        }

        Open(url);
    }

    // -- sticky-window tracking (Windows-only) ------------------------------------------

    /// <summary>Re-activates the remembered app window (restore + foreground). True
    /// when the window is still alive AND still owned by the same browser process —
    /// the caller then skips the launch entirely. Anything else clears the memory so
    /// the next click launches a fresh app window.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool TryActivateStickyWindow()
    {
        var hwnd = Interlocked.Read(ref _stickyWindowHwnd);
        var pid = _stickyWindowPid;
        if (hwnd == 0 || pid == 0)
            return false;

        var handle = (nint)hwnd;
        if (!NativeMethods.IsWindow(handle) || !NativeMethods.IsWindowVisible(handle))
        {
            ForgetStickyWindow();
            return false;
        }

        // HWND recycling guard (review m3): the handle must still belong to the
        // process that owned it at track time, and that process must still be a
        // Chromium browser. Otherwise the memory points at a foreign window.
        NativeMethods.GetWindowThreadProcessId(handle, out var currentPid);
        if (currentPid != (uint)pid || !IsLiveBrowserProcess(pid))
        {
            ForgetStickyWindow();
            return false;
        }

        NativeMethods.ShowWindow(handle, NativeMethods.SwRestore);
        NativeMethods.SetForegroundWindow(handle);
        return true;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void ForgetStickyWindow()
    {
        Interlocked.Exchange(ref _stickyWindowHwnd, 0);
        Interlocked.Exchange(ref _stickyWindowPid, 0);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool IsLiveBrowserProcess(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.ProcessName.Equals("msedge", StringComparison.OrdinalIgnoreCase)
                || process.ProcessName.Equals("chrome", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false; // process gone
        }
        catch (Exception)
        {
            return false; // permission quirks — treat as unverifiable
        }
    }

    /// <summary>How long the tracking pass keeps polling for the handed-off window.
    /// Measured app-mode handoff latencies on the work machine (startup-boost handoff
    /// to the running browser): 1.0-2.1 s — a SINGLE diff at a fixed delay would sit
    /// right inside that band and miss the slow end, which is exactly the duplicate-
    /// window complaint this feature fixes. Poll instead (500 ms cadence, bounded);
    /// a newer launch cancels the earlier pass (its before-set would be stale).</summary>
    private const int TrackWindowSeconds = 10;

    private static CancellationTokenSource? _stickyTrackCts;
    private static readonly object StickyTrackSync = new();

    /// <summary>The browser's own app-window handoff is asynchronous: the launched
    /// process exits after handing the URL to the running browser, and the window
    /// appears ~1-2 s later (measured 1.0-2.1 s on the work machine). Poll the visible
    /// browser windows for a new one from a background thread (the UI thread never
    /// blocks) and remember the first one. Best effort: if the user opens a browser
    /// window in the same moment, the wrong hwnd may be remembered — the consequence
    /// is at most a misdirected re-activation on a later click, never data loss.
    /// NOTE: the launched bootstrap inherits the shell's kill-on-close job object —
    /// closing the widget within the handoff window aborts it (the window may arrive
    /// via Edge's late recovery instead); in normal use the widget stays open.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void TrackStickyWindow(HashSet<nint> before)
    {
        var cts = new CancellationTokenSource();
        lock (StickyTrackSync)
        {
            _stickyTrackCts?.Cancel();
            _stickyTrackCts = cts;
        }
        var token = cts.Token;
        Task.Run(async () =>
        {
            try
            {
                for (var elapsedMs = 0; elapsedMs < TrackWindowSeconds * 1000 && !token.IsCancellationRequested; elapsedMs += 500)
                {
                    await Task.Delay(500).ConfigureAwait(false);
                    if (token.IsCancellationRequested)
                        return;
                    var after = SnapshotBrowserWindows();
                    after.ExceptWith(before);
                    foreach (var candidate in after)
                    {
                        // Remember the owner too (review m3): the HWND-recycling guard in
                        // TryActivateStickyWindow needs it to tell our app window from a
                        // recycled handle that now belongs to someone else.
                        NativeMethods.GetWindowThreadProcessId(candidate, out var pid);
                        Interlocked.Exchange(ref _stickyWindowPid, (int)pid);
                        Interlocked.Exchange(ref _stickyWindowHwnd, (long)candidate);
                        return; // the first new window wins
                    }
                }
            }
            catch
            {
                // tracking is best effort — a missed window just means the next
                // click launches a fresh app window instead of re-activating
            }
        });
    }

    /// <summary>Visible top-level windows owned by a Chromium browser process.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static HashSet<nint> SnapshotBrowserWindows()
    {
        var browserPids = new HashSet<int>();
        foreach (var name in new[] { "msedge", "chrome" })
        {
            try
            {
                foreach (var process in Process.GetProcessesByName(name))
                {
                    browserPids.Add(process.Id);
                    process.Dispose();
                }
            }
            catch
            {
                // permission/lookup quirks — the other candidates still count
            }
        }

        var windows = new HashSet<nint>();
        NativeMethods.EnumWindows((handle, _) =>
        {
            if (!NativeMethods.IsWindowVisible(handle))
                return true;
            NativeMethods.GetWindowThreadProcessId(handle, out var pid);
            if (browserPids.Contains((int)pid))
                windows.Add(handle);
            return true;
        }, nint.Zero);
        return windows;
    }

    /// <summary>Edge first (the corporate default on the work machine), then Chrome —
    /// resolved through the App Paths registry key (both registry views) so
    /// install-location changes do not matter. False when neither is registered.
    /// Only called behind the caller's <c>OperatingSystem.IsWindows()</c> guard.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool TryFindChromiumBrowser(out string exe)
    {
        exe = string.Empty;
        foreach (var name in new[] { "msedge.exe", "chrome.exe" })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                    using var key = baseKey.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{name}");
                    var path = key?.GetValue(null) as string;
                    if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                    {
                        exe = path;
                        return true;
                    }
                }
                catch (Exception)
                {
                    // Missing/corrupt registry key → try the next candidate.
                }
            }
        }

        return false;
    }

    /// <summary>Minimal Win32 surface for the sticky-window branch.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static class NativeMethods
    {
        public const int SwRestore = 9;

        [DllImport("user32.dll")]
        public static extern bool IsWindow(nint hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(nint hWnd);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(nint hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(nint hWnd);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

        public delegate bool EnumWindowsProc(nint hWnd, nint lParam);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc callback, nint lParam);
    }
}
