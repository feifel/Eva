using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Eva.Backend.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Worklog;

/// <summary>
/// One per-tick X11 connection: open → read → dispose (M2, §16). No <c>Display*</c>
/// survives a stage-0 read, so a dead/reset X server can never leave the pipeline
/// holding a stale connection — the dominant failure mode that a cached connection
/// has. The native implementation talks to libX11; tests substitute a recorder to
/// prove the open/close lifecycle (a thin seam, not fake-libX11 gymnastics).
/// </summary>
public interface IX11Connection : IDisposable
{
    /// <summary>Reads the foreground window title/process on this connection; never throws.</summary>
    bool TryReadForeground(out string? windowTitle, out string? processName);
}

/// <summary>
/// The real stage-0 window context on Linux/X11 (§6.2: "Linux/X11: X11 APIs"): the
/// root window's <c>_NET_ACTIVE_WINDOW</c> property gives the foreground window id,
/// whose <c>_NET_WM_NAME</c> (UTF-8) — falling back to <c>WM_NAME</c> via
/// <c>XFetchName</c> — is the title and <c>_NET_WM_PID</c> → <c>/proc/&lt;pid&gt;/comm</c>
/// the process name. Window titles/processes are the privacy-friendlier primary source
/// (§6.1/§9); nothing here reads pixels.
///
/// Platform discipline (§14): this file is the Linux implementation behind
/// <see cref="IForegroundWindowProvider"/> and is registered ONLY on X11 sessions —
/// the Windows path (user32.dll / WGC) stays Phase 8 behind the same interface.
///
/// Robustness contract (binding for the 60 s tick):
/// <list type="bullet">
///   <item>never throws out of <see cref="TryGetForeground"/> — a failing read is
///     logged and the pipeline tick simply no-ops;</item>
///   <item>tolerates a missing <c>DISPLAY</c> / dead X server — failures are logged
///     ONCE (not every tick) and retried with a 30 s backoff, so a dead DISPLAY can
///     never spam or stall the loop;</item>
///   <item><b>per-tick connection lifecycle (M2, §16):</b> every <see cref="TryGetForeground"/>
///     opens a fresh connection (open → read → <c>XCloseDisplay</c>) and closes it before
///     returning — nothing is cached between ticks. Xlib's DEFAULT I/O error handler
///     calls <c>exit(1)</c> on a socket error (X server crash / GPU driver reset), which
///     no managed <c>catch</c> can intercept; per-tick open/close eliminates the entire
///     stale-connection window, and the custom <c>XSetIOErrorHandler</c> installed at
///     open time makes any remaining socket-error death diagnosable in app.log before
///     the process exits.</item>
///   <item>property reads are local-socket calls bounded to ≤ 50 ms in practice; the
///     chunked reader caps total transfer at 64 KiB so a pathological property can
///     never stall the loop. A local-socket XOpenDisplay is ~1 ms — negligible against
///     the 60 s tick.</item>
/// </list>
/// P/Invoke surface: XOpenDisplay/XCloseDisplay, XSetIOErrorHandler, XInternAtom,
/// XDefaultRootWindow, XGetWindowProperty, XFetchName, XFree — all plain <c>libX11</c>
/// C symbols, no managed X11 binding dependency.
/// </summary>
public sealed class X11ForegroundWindowProvider : IForegroundWindowProvider, IDisposable
{
    /// <summary>Elements requested per XGetWindowProperty round trip (units of actual_format bits).</summary>
    private const long ChunkElements = 4096;

    /// <summary>Hard cap on a single property transfer (a window title never approaches this).</summary>
    private const int MaxPropertyBytes = 64 * 1024;

    /// <summary>Backoff before retrying a failed/absent X server connection.</summary>
    private static readonly TimeSpan OpenRetryBackoff = TimeSpan.FromSeconds(30);

    private readonly ILogger _logger;

    /// <summary>Seam (tests): opens one per-tick connection; null = unavailable.</summary>
    private readonly Func<IX11Connection?> _connectionFactory;

    /// <summary>Seam (tests): the DISPLAY environment read (default: the real env).</summary>
    private readonly Func<string?> _displayEnvironment;

    // Guards ONLY the backoff / log-once state (per-call data lives in locals — no lock
    // needed for the connection itself, since it is opened and closed within one call).
    private readonly object _gate = new();
    private DateTimeOffset _nextOpenAttempt = DateTimeOffset.MinValue;
    private bool _openFailureLogged;
    private bool _noDisplayLogged;
    private bool _disposed;

    /// <summary>
    /// <paramref name="connectionFactory"/> / <paramref name="displayEnvironment"/> are
    /// test seams (§16 M2): substitute the per-tick connection factory and the DISPLAY
    /// environment read. Null = the real libX11 connection (<see cref="NativeX11Connection.Open"/>)
    /// / the real environment variable.
    /// </summary>
    public X11ForegroundWindowProvider(
        ILogger? logger = null,
        Func<IX11Connection?>? connectionFactory = null,
        Func<string?>? displayEnvironment = null)
    {
        _logger = logger ?? NullLogger.Instance;
        _connectionFactory = connectionFactory ?? NativeX11Connection.Open;
        _displayEnvironment = displayEnvironment ?? (() => Environment.GetEnvironmentVariable("DISPLAY"));

        // Fatal Xlib I/O errors (process-fatal by design, §16) are diagnosable through
        // the host logger (console + app.log file sink) — the handler runs after the
        // managed pipeline is already beyond saving.
        X11Native.IoErrorLogger = _logger;
    }

    /// <inheritdoc/>
    public bool TryGetForeground(out string? windowTitle, out string? processName)
    {
        windowTitle = null;
        processName = null;

        lock (_gate)
        {
            if (_disposed)
                return false;
        }

        try
        {
            // Per-tick open → read → close (M2): no Display is cached between calls.
            var connection = OpenConnection();
            if (connection is null)
                return false; // no X session / dead server / backing off — tick no-ops

            using (connection)
            {
                var ok = connection.TryReadForeground(out windowTitle, out processName);
                if (ok)
                {
                    // A fully successful read re-arms the once-per-episode log (an open
                    // success alone must NOT — a live server with persistently failing
                    // reads would otherwise log once per tick).
                    lock (_gate)
                        _openFailureLogged = false;
                }
                return ok;
            }
        }
        catch (Exception ex)
        {
            // Never escape: log (bounded) and let the next tick retry from scratch.
            LogBounded(ex, "X11 foreground window read failed — stage 0 skips this tick");
            return false;
        }
    }

    /// <summary>
    /// Releases the provider on host shutdown. Connections are per-tick (M2) — there is
    /// no cached display to close; the flag only stops further opens.
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
            _disposed = true;
    }

    // -- connection lifecycle --------------------------------------------------------------

    /// <summary>
    /// Opens one per-tick connection, honouring the DISPLAY check and the 30 s open
    /// backoff; returns null when unavailable. Failures are logged ONCE per episode
    /// (not per tick), so a dead X server can never spam or stall the loop.
    /// </summary>
    private IX11Connection? OpenConnection()
    {
        if (_displayEnvironment() is not { Length: > 0 } _)
        {
            lock (_gate)
            {
                if (!_noDisplayLogged)
                {
                    _noDisplayLogged = true;
                    _logger.LogInformation("DISPLAY not set — X11 stage-0 window context unavailable (stage 0 no-ops)");
                }
            }
            return null;
        }

        lock (_gate)
        {
            if (DateTimeOffset.UtcNow < _nextOpenAttempt)
                return null; // backing off after a failed open — suppress per-tick open attempts
        }

        try
        {
            var connection = _connectionFactory();
            if (connection is null)
            {
                NoteOpenFailure(null);
                return null;
            }
            return connection;
        }
        catch (Exception ex)
        {
            NoteOpenFailure(ex);
            return null;
        }
    }

    /// <summary>Records an open failure: 30 s backoff + log once per episode.</summary>
    private void NoteOpenFailure(Exception? ex)
    {
        lock (_gate)
        {
            _nextOpenAttempt = DateTimeOffset.UtcNow.Add(OpenRetryBackoff);
            if (!_openFailureLogged)
            {
                _openFailureLogged = true;
                _logger.LogWarning(ex,
                    "XOpenDisplay failed (DISPLAY={Display}) — stage 0 unavailable; retrying in {Backoff}s (further failures suppressed until recovery)",
                    _displayEnvironment(), OpenRetryBackoff.TotalSeconds);
            }
        }
    }

    private void LogBounded(Exception ex, string message)
    {
        // Bounded logging: a persistently broken X connection must not spam the log.
        lock (_gate)
        {
            if (!_openFailureLogged)
            {
                _openFailureLogged = true;
                _logger.LogWarning(ex, "{Message} (further identical failures suppressed until the connection recovers)", message);
            }
        }
    }

    // -- parsing seams (unit-tested without libX11; P/Invoke stays integration territory)

    /// <summary>
    /// Decodes an X text property payload. Format 8 = UTF-8 (UTF8_STRING; also covers
    /// ASCII-in-STRING), format 16 = UTF-16LE (UTF16_STRING). Other formats (e.g.
    /// COMPOUND_TEXT) return null so the caller falls back to WM_NAME.
    /// </summary>
    public static string? DecodePropertyText(int actualFormat, byte[] data)
    {
        if (data.Length == 0)
            return null;
        var text = actualFormat switch
        {
            8 => Encoding.UTF8.GetString(data),
            16 => Encoding.Unicode.GetString(data),
            _ => null,
        };
        return text?.Trim('\0');
    }

    /// <summary>
    /// Process name for a pid: <c>/proc/&lt;pid&gt;/comm</c> (the kernel's task name,
    /// ≤ 15 chars) with a fallback to the basename of the <c>/proc/&lt;pid&gt;/exe</c>
    /// symlink. <paramref name="procRoot"/> is injectable for tests; never throws.
    /// </summary>
    public static string? ReadProcessName(int pid, string procRoot = "/proc")
    {
        if (pid <= 0)
            return null;
        try
        {
            var processDir = Path.Combine(procRoot, pid.ToString(CultureInfo.InvariantCulture));

            var commPath = Path.Combine(processDir, "comm");
            if (File.Exists(commPath))
            {
                var comm = File.ReadAllText(commPath).Trim();
                if (comm.Length > 0)
                    return comm;
            }

            var exePath = Path.Combine(processDir, "exe");
            if (File.Exists(exePath) || Directory.Exists(exePath))
            {
                try
                {
                    var target = File.ResolveLinkTarget(exePath, returnFinalTarget: true);
                    if (target is not null)
                        return Path.GetFileName(target.FullName);
                }
                catch (IOException) { /* dangling/permission — fall through */ }
                catch (UnauthorizedAccessException) { /* fall through */ }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // pid vanished mid-read — benign
        }
        return null;
    }

    /// <summary>
    /// The real per-tick connection: XOpenDisplay → property reads → XCloseDisplay.
    /// The process-wide custom IO error handler is installed before the first open
    /// (M2: Xlib I/O errors are process-fatal by design — the handler makes them
    /// diagnosable in app.log before exit; §16).
    /// </summary>
    private sealed class NativeX11Connection : IX11Connection
    {
        private readonly IntPtr _display;
        private readonly AtomCache _atoms;

        private NativeX11Connection(IntPtr display)
        {
            _display = display;
            _atoms = new AtomCache(display);
        }

        /// <summary>Factory for the provider: opens one connection, or null if unavailable.</summary>
        public static IX11Connection? Open()
        {
            // Install the custom IO error handler BEFORE opening (process-global, once;
            // XSetIOErrorHandler itself needs no live connection).
            X11Native.EnsureIoErrorHandlerRegistered();

            var display = X11Native.XOpenDisplay(null); // NULL → $DISPLAY
            return display == IntPtr.Zero ? null : new NativeX11Connection(display);
        }

        public bool TryReadForeground(out string? windowTitle, out string? processName)
        {
            windowTitle = null;
            processName = null;

            var root = X11Native.XDefaultRootWindow(_display);
            if (root == UIntPtr.Zero)
                return false;

            // Read the active window id ONCE per tick — title and pid must describe
            // the SAME window (focus could shift between reads otherwise).
            if (!TryReadActiveWindow(_display, root, _atoms.NetActiveWindow, out var activeWindow) ||
                activeWindow == UIntPtr.Zero)
                return false; // no active window (locked screen, everything minimized)

            windowTitle = ReadWindowTitle(activeWindow);
            if (string.IsNullOrWhiteSpace(windowTitle))
                return false; // a rule can only match a window it can name (§6.1)

            processName = TryReadWindowPid(activeWindow, _atoms.NetWmPid) is int pid
                ? X11ForegroundWindowProvider.ReadProcessName(pid)
                : null;
            return true;
        }

        public void Dispose()
        {
            try { X11Native.XCloseDisplay(_display); } catch { /* best effort */ }
        }

        /// <summary>Reads the root window's _NET_ACTIVE_WINDOW property → foreground window id.</summary>
        private static bool TryReadActiveWindow(IntPtr display, UIntPtr rootWindow, UIntPtr property, out UIntPtr window)
        {
            window = UIntPtr.Zero;
            if (!TryReadProperty(display, rootWindow, property, out var format, out var data))
                return false;

            // _NET_ACTIVE_WINDOW is CARDINAL (format 32): one window id.
            if (format != 32 || data.Length < 4)
                return false;
            window = new UIntPtr(BitConverter.ToUInt32(data, 0));
            return true;
        }

        private string? ReadWindowTitle(UIntPtr window)
        {
            // 1) _NET_WM_NAME — UTF-8 by EWMH convention (format 8; some apps use STRING).
            if (TryReadProperty(_display, window, _atoms.NetWmName, out var format, out var data) &&
                data.Length > 0)
            {
                var text = X11ForegroundWindowProvider.DecodePropertyText(format, data);
                if (!string.IsNullOrWhiteSpace(text))
                    return text.Trim();
            }

            // 2) WM_NAME fallback (XFetchName — the legacy STRING property; ASCII-compatible
            //    decode covers the overwhelmingly common case; non-ASCII may garble).
            if (X11Native.XFetchName(_display, window, out var namePtr) != 0 &&
                namePtr != IntPtr.Zero)
            {
                try
                {
                    var text = Marshal.PtrToStringAnsi(namePtr);
                    if (!string.IsNullOrWhiteSpace(text))
                        return text.Trim();
                }
                finally
                {
                    X11Native.XFree(namePtr);
                }
            }

            return null;
        }

        private int? TryReadWindowPid(UIntPtr window, UIntPtr property)
        {
            if (!TryReadProperty(_display, window, property, out var format, out var data) ||
                format != 32 || data.Length < 4)
                return null;

            // _NET_WM_PID is CARDINAL (format 32) — first 4 bytes, native (LE) order on
            // every supported Linux desktop.
            return BitConverter.ToInt32(data, 0);
        }

        /// <summary>
        /// Reads one X property in bounded chunks (XGetWindowProperty truncates at
        /// <see cref="ChunkElements"/> elements; continuation follows <c>bytes_after</c>
        /// up to <see cref="MaxPropertyBytes"/>). Returns the raw bytes; the native
        /// buffer is freed here.
        /// </summary>
        private static bool TryReadProperty(IntPtr display, UIntPtr window, UIntPtr property, out int actualFormat, out byte[] data)
        {
            actualFormat = 0;
            data = [];

            var buffer = new MemoryStream();
            var offset = 0L;
            for (var chunk = 0; chunk < 8; chunk++)
            {
                var status = X11Native.XGetWindowProperty(
                    display, window, property,
                    longOffset: offset, longLength: ChunkElements,
                    delete: 0, reqType: UIntPtr.Zero /* AnyPropertyType */,
                    out var returnedType, out var format,
                    out var nitems, out var bytesAfter, out var propReturn);

                if (status != 0)
                    return false; // BadRequest etc. — property unreadable
                if (propReturn == IntPtr.Zero || nitems == 0)
                    return false; // property absent (prop=None) or empty

                if (chunk == 0)
                    actualFormat = format;

                var byteCount = (int)(nitems * (uint)BitUnitsPerFormat(actualFormat));
                if (byteCount > 0)
                {
                    var slice = new byte[byteCount];
                    Marshal.Copy(propReturn, slice, 0, byteCount);
                    buffer.Write(slice, 0, slice.Length);
                }
                X11Native.XFree(propReturn);

                if (bytesAfter == 0)
                    break; // fully read
                offset += (long)nitems;
                if (buffer.Length >= MaxPropertyBytes)
                    break; // pathological property — truncate rather than stall the tick
            }

            data = buffer.ToArray();
            return actualFormat is 8 or 16 or 32 && data.Length > 0;
        }

        private static int BitUnitsPerFormat(int actualFormat) => actualFormat switch
        {
            8 => 1,
            16 => 2,
            32 => 4,
            _ => 0,
        };
    }

    /// <summary>Interned atoms for one X connection (atoms are per-display).</summary>
    private sealed class AtomCache
    {
        public AtomCache(IntPtr display)
        {
            NetActiveWindow = Intern(display, "_NET_ACTIVE_WINDOW");
            NetWmName = Intern(display, "_NET_WM_NAME");
            NetWmPid = Intern(display, "_NET_WM_PID");
        }

        public UIntPtr NetActiveWindow { get; }
        public UIntPtr NetWmName { get; }
        public UIntPtr NetWmPid { get; }

        private static UIntPtr Intern(IntPtr display, string name)
        {
            // Atom names are pure ASCII; marshal as explicit NUL-terminated ASCII bytes
            // (no code-page ambiguity on any platform).
            var bytes = new byte[name.Length + 1];
            Encoding.ASCII.GetBytes(name, 0, name.Length, bytes, 0);
            return X11Native.XInternAtom(display, bytes, onlyIfExists: 0);
        }
    }
}

/// <summary>
/// Raw libX11 P/Invoke surface (Linux only — registered only on X11 sessions; §14).
/// Includes the process-wide custom IO error handler (M2, §16): Xlib's DEFAULT I/O
/// error handler calls <c>exit(1)</c> on a socket error (X server crash / GPU driver
/// reset) with no diagnostic — Eva installs a handler that logs the cause first.
/// </summary>
public static class X11Native
{
    /// <summary>
    /// Native signature of the Xlib IO error callback. Ubuntu 24.04's Xlib.h declares
    /// it returning <c>int</c> ("WARNING, this type not in Xlib spec"); the return
    /// value is ignored by Xlib — the handler is called when the socket to the X
    /// server breaks and MUST NEVER RETURN (Xlib UB); the implementation logs and
    /// exits instead.
    /// </summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int XIOErrorHandlerDelegate(IntPtr display);

    /// <summary>
    /// The process-wide IO error handler — held in a static field for the process
    /// lifetime so the GC can never free the native callback (a collected delegate
    /// would be called into = UB). Installed by <see cref="EnsureIoErrorHandlerRegistered"/>.
    /// </summary>
    public static readonly XIOErrorHandlerDelegate IoErrorHandler = FatalIoError;

    private static bool s_ioErrorHandlerRegistered;

    /// <summary>True once <c>XSetIOErrorHandler</c> has accepted the handler (idempotent).</summary>
    public static bool IsIoErrorHandlerRegistered => s_ioErrorHandlerRegistered;

    /// <summary>
    /// Log sink for the fatal IO-error diagnostic — the host's ILogger (console +
    /// app.log file sink). Set by the provider on construction; falls back to
    /// Console.Error when unset.
    /// </summary>
    internal static ILogger? IoErrorLogger { get; set; }

    /// <summary>
    /// Installs the custom IO error handler once per process (XSetIOErrorHandler
    /// replaces the process-global handler and returns the previous one). Called
    /// before XOpenDisplay; the native call itself needs no live connection. If the
    /// call throws (no libX11), the flag stays unset and the provider's open path
    /// catches + backs off — the never-throws contract holds.
    /// </summary>
    public static void EnsureIoErrorHandlerRegistered()
    {
        if (Volatile.Read(ref s_ioErrorHandlerRegistered))
            return;
        XSetIOErrorHandler(IoErrorHandler);
        Volatile.Write(ref s_ioErrorHandlerRegistered, true);
    }

    /// <summary>
    /// Fatal Xlib I/O error: the connection to the X server is broken (server crash /
    /// GPU driver reset). This is process-fatal BY DESIGN (§16) — no managed catch can
    /// prevent it. Log the cause (which display, why it is fatal) through the host
    /// logger, then exit. Must never return to Xlib (UB); Environment.Exit runs the
    /// ProcessExit chain before termination.
    /// </summary>
    private static int FatalIoError(IntPtr display)
    {
        var displayVar = Environment.GetEnvironmentVariable("DISPLAY") ?? "(null)";
        var message =
            $"FATAL: Xlib I/O error on display '{displayVar}' — " +
            $"the connection to the X server broke (server crash / GPU driver reset; Display*={display}). " +
            "Xlib I/O errors are process-fatal by design (§16): Eva minimizes the window with a per-tick " +
            "open/close and installs this handler so the cause lands in app.log before exit. " +
            "No managed catch can prevent this.";
        try
        {
            var logger = IoErrorLogger;
            if (logger is not null)
                logger.LogCritical(message);
            else
                Console.Error.WriteLine(message);
        }
        catch
        {
            // Best effort — the process is dying anyway.
            try { Console.Error.WriteLine(message); } catch { /* nothing left to do */ }
        }
        Environment.Exit(1);
        return 1; // unreachable: the delegate must never return (Xlib UB); satisfies the int signature
    }

    /// <summary>XOpenDisplay(NULL) → $DISPLAY. NULL on failure.</summary>
    [DllImport("libX11", EntryPoint = "XOpenDisplay")]
    public static extern IntPtr XOpenDisplay(string? displayName);

    [DllImport("libX11", EntryPoint = "XCloseDisplay")]
    public static extern int XCloseDisplay(IntPtr display);

    /// <summary>
    /// Replaces the process-wide IO error handler (returns the previous one). Xlib
    /// calls it on a socket error to the X server; the handler must never return.
    /// </summary>
    [DllImport("libX11", EntryPoint = "XSetIOErrorHandler")]
    private static extern IntPtr XSetIOErrorHandler(XIOErrorHandlerDelegate handler);

    /// <summary>Atom name as NUL-terminated ASCII; 0 = don't intern if absent.</summary>
    [DllImport("libX11", EntryPoint = "XInternAtom")]
    public static extern UIntPtr XInternAtom(IntPtr display, byte[] atomName, int onlyIfExists);

    [DllImport("libX11", EntryPoint = "XDefaultRootWindow")]
    public static extern UIntPtr XDefaultRootWindow(IntPtr display);

    /// <summary>
    /// Status 0 = success. Property data is <c>propReturn</c> (caller frees with XFree);
    /// <c>bytesAfter</c> reports bytes remaining past the returned chunk.
    /// Window/Atom are <c>unsigned long</c> (UIntPtr on 64-bit), C <c>long</c> is Int64.
    /// </summary>
    [DllImport("libX11", EntryPoint = "XGetWindowProperty")]
    public static extern int XGetWindowProperty(
        IntPtr display,
        UIntPtr window,
        UIntPtr property,
        long longOffset,
        long longLength,
        int delete,
        UIntPtr reqType,
        out UIntPtr actualType,
        out int actualFormat,
        out UIntPtr nitems,
        out UIntPtr bytesAfter,
        out IntPtr propReturn);

    /// <summary>Legacy WM_NAME fetch (STRING property). Non-zero + buffer on success; free with XFree.</summary>
    [DllImport("libX11", EntryPoint = "XFetchName")]
    public static extern int XFetchName(IntPtr display, UIntPtr window, out IntPtr name);

    [DllImport("libX11", EntryPoint = "XFree")]
    public static extern void XFree(IntPtr pointer);
}
