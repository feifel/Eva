using System.Runtime.InteropServices;
using System.Text;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Worklog;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Capture.Linux;

/// <summary>
/// A rectangle of the X11 screen in physical pixels (root-window coordinates).
/// </summary>
internal readonly record struct X11Rect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
}

/// <summary>One RandR monitor: its rectangle plus the <c>primary</c> flag.</summary>
internal readonly record struct X11Monitor(X11Rect Rect, bool Primary);

/// <summary>
/// One per-call X11 connection for screen capture (the M2 contract from
/// <see cref="X11ForegroundWindowProvider"/>: open → work → dispose inside a single
/// call; no Display is cached). Tests substitute a fake to drive the selection,
/// crop and pixel-conversion logic without libX11.
/// </summary>
internal interface IX11CaptureConnection : IDisposable
{
    /// <summary>
    /// Grabs the root-window rectangle <c>(x, y, width, height)</c> into a tightly
    /// packed BGRA frame (physical pixels). Frame origin is (0, 0) — the caller
    /// knows the requested rectangle.
    /// </summary>
    RawFrame Grab(int x, int y, int width, int height);

    /// <summary>The full virtual desktop (the root window's bounds).</summary>
    X11Rect Desktop();

    /// <summary>Monitors via RandR; empty when RandR is unavailable or fails.</summary>
    IReadOnlyList<X11Monitor> Monitors();

    /// <summary>The active window id (root's <c>_NET_ACTIVE_WINDOW</c>); false when there is none.</summary>
    bool TryGetActiveWindow(out nint window);

    /// <summary>The window's absolute (root-space) rectangle; false when unresolvable.</summary>
    bool TryGetWindowRect(nint window, out X11Rect rect);
}

/// <summary>
/// §6.2 Linux/X11 screen capture: a root-window <c>XGetImage</c> grab (measured
/// working on the X11/KWin dev box 2026-12-26 — 1920×1080, 14 126 distinct colors,
/// ~0.1 s; the Phase-0 "XGetImage broken" finding was about per-window image
/// requests, superseded for root grabs by §16). Per-window capture = root grab +
/// crop to the window's absolute rectangle, so occluded pixels show whatever is
/// on top of the window (inherent to a compositor-independent root grab; the
/// Windows WGC path has no such caveat).
///
/// Pixels live in RAM only and are never logged or persisted (§6.1/§9). The
/// provider never caches a Display: every capture opens its own connection and
/// closes it before returning (M2), so a dead or reset X server can never leave
/// stale state behind. A failed capture surfaces as an exception the API maps
/// (dead display / broken window → 503; unsupported pixel format → 501).
///
/// Platform discipline (§14): registered ONLY on X11 sessions by
/// <see cref="ScreenCaptureFactory"/>; Wayland keeps the PipeWire ScreenCast
/// portal as its (still unimplemented) path and gets the "unavailable" provider.
/// </summary>
public sealed class LinuxScreenCaptureProvider : IScreenCaptureProvider
{
    private readonly ILogger _logger;

    /// <summary>Test seam (§16 M2 pattern): opens the per-call connection; null = the real libX11 open.</summary>
    private readonly Func<IX11CaptureConnection?> _connectionFactory;

    /// <summary>Stage-0 title/process for <see cref="GetForegroundInfo"/> (never throws by contract).</summary>
    private readonly X11ForegroundWindowProvider _foreground;

    /// <summary>Idle state for <see cref="GetForegroundInfo"/> (unavailable source → not idle).</summary>
    private readonly LinuxIdleDetector _idle;

    /// <summary>Log-once state for the "RandR unavailable → full desktop" fallback.</summary>
    private readonly object _gate = new();
    private bool _randrFallbackLogged;

    public LinuxScreenCaptureProvider(ILogger? logger = null)
        : this(logger, null)
    {
    }

    /// <param name="connectionFactory">Test seam: substitute the per-call connection factory.</param>
    internal LinuxScreenCaptureProvider(ILogger? logger, Func<IX11CaptureConnection?>? connectionFactory)
    {
        _logger = logger ?? NullLogger.Instance;
        _connectionFactory = connectionFactory ?? NativeX11CaptureConnection.Open;

        // Fatal Xlib I/O errors are diagnosable through the host logger (the handler
        // runs after the pipeline is beyond saving); the request-error handler that
        // keeps a BadWindow race from the default handler's exit(1) is installed by
        // the connection open (X11CaptureNative.EnsureRequestErrorHandlerRegistered).
        // NIT (review): the sinks are process-global and last-constructor-wins — in
        // production there is exactly one provider (DI singleton), so this is inert;
        // in tests the sink simply points at the most recently built provider.
        X11Native.IoErrorLogger = _logger;
        X11CaptureNative.RequestErrorLogger = _logger;

        _foreground = new X11ForegroundWindowProvider(logger);
        // NIT (review): the 300 s default mirrors the worklog detector's default; this
        // provider's GetForegroundInfo has no production caller yet (the worklog
        // pipeline builds its own configured detector in WorklogPlatformFactory), so
        // the configurable Worklog:IdleAfterSeconds value is not threaded through —
        // wire it here the moment a consumer appears.
        _idle = new LinuxIdleDetector(new DbusScreenSaverActivitySource(), LinuxIdleDetector.DefaultIdleAfterSeconds, logger);
    }

    /// <summary>
    /// True on any X11 session (the factory only registers this provider there). A
    /// dead DISPLAY is NOT probed here — it surfaces as a 503 on the actual capture
    /// call rather than a status flip-flop between status calls.
    /// </summary>
    public bool IsAvailable => true;

    public Task<CaptureResult> CaptureForegroundAsync(int maxLongEdge = 1024, CancellationToken ct = default) =>
        CaptureWindowAsync(0, maxLongEdge, ct);

    /// <summary>
    /// Captures one window. <paramref name="window"/> is an X11 window id; 0 means
    /// "the active window" (<c>_NET_ACTIVE_WINDOW</c>). The window's absolute
    /// rectangle is cropped out of a root grab — occluded pixels show the occluder.
    /// </summary>
    public Task<CaptureResult> CaptureWindowAsync(nint window, int maxLongEdge = 1024, CancellationToken ct = default) =>
        Run(ct, () =>
        {
            using var connection = OpenConnection();

            var target = window;
            if (target == 0 && !connection.TryGetActiveWindow(out target))
                throw new InvalidOperationException("there is no active window to capture");
            if (!connection.TryGetWindowRect(target, out var rect))
                throw new InvalidOperationException($"the window (id {target}) could not be resolved — it may have been closed");

            var frame = GrabClamped(connection, new EvaRectangle(rect.X, rect.Y, rect.Width, rect.Height));
            return CaptureImage.Encode(frame, maxLongEdge, "window");
        });

    /// <summary>
    /// Captures the screen. <paramref name="allMonitors"/> = true grabs the whole
    /// virtual desktop (the root window's bounds — on X11 that IS every monitor);
    /// false grabs the primary monitor via RandR, falling back to the full desktop
    /// (logged once) when RandR is unavailable or reports no primary.
    /// </summary>
    public Task<CaptureResult> CaptureScreenAsync(bool allMonitors = false, int maxLongEdge = 1024, CancellationToken ct = default) =>
        Run(ct, () =>
        {
            using var connection = OpenConnection();
            var desktop = connection.Desktop();

            var region = desktop;
            if (!allMonitors)
            {
                var monitors = SafeMonitors(connection);
                X11Monitor? primary = null;
                foreach (var monitor in monitors)
                    if (monitor.Primary)
                    {
                        primary = monitor;
                        break;
                    }

                if (primary is null)
                {
                    // RandR unavailable or no primary reported — full desktop, logged once.
                    NoteRandrFallback(monitors.Count == 0);
                }
                else
                {
                    region = primary.Value.Rect;
                    lock (_gate)
                        _randrFallbackLogged = false; // recovered — re-arm the log
                }
            }

            return CaptureImage.Encode(GrabClamped(connection, ToRectangle(region)), maxLongEdge, "screen");
        });

    /// <summary>
    /// Captures a region of the virtual desktop. The grab is clamped to the desktop
    /// bounds (XGetImage rejects rectangles outside the screen); a region that lies
    /// entirely outside throws <see cref="RegionOutsideScreenException"/> (400).
    /// </summary>
    public Task<CaptureResult> CaptureRegionAsync(EvaRectangle screenRegion, CancellationToken ct = default, int maxLongEdge = 1024) =>
        Run(ct, () =>
        {
            using var connection = OpenConnection();
            var frame = GrabClamped(connection, screenRegion);
            return CaptureImage.Encode(frame, maxLongEdge, "region");
        });

    /// <summary>
    /// Stage-0 info without a snapshot: title/process via the X11 foreground-window
    /// provider, idle via the ScreenSaver D-Bus gate. Never throws — every leg
    /// degrades honestly to null/false (§6.1).
    /// </summary>
    public ForegroundInfo GetForegroundInfo(CancellationToken ct = default)
    {
        string? title = null;
        string? process = null;
        try
        {
            if (_foreground.TryGetForeground(out var t, out var p))
            {
                title = t;
                process = p;
            }
        }
        catch (Exception ex)
        {
            // TryGetForeground never throws by contract; belt-and-braces so a future
            // change cannot turn a status call into a 500.
            _logger.LogWarning(ex, "X11 foreground read failed — GetForegroundInfo degrades to nulls");
        }

        var idleFor = _idle.TryGetIdleMilliseconds();
        return new ForegroundInfo(
            title,
            process,
            WindowClass: null,
            IsIdle: idleFor is { } ms && ms >= _idle.IdleAfter.TotalMilliseconds,
            IdleFor: idleFor is { } value ? TimeSpan.FromMilliseconds(value) : TimeSpan.Zero);
    }

    // -- capture plumbing -------------------------------------------------------------------------

    /// <summary>
    /// Grabs <paramref name="region"/> clamped to the desktop: only the on-screen
    /// part of the region is fetched with one XGetImage call (the server rejects
    /// rectangles outside the screen), and the result is routed through
    /// <see cref="CaptureImage.Crop"/> — which clamps inside the positioned frame
    /// and throws <see cref="RegionOutsideScreenException"/> for an empty result.
    /// </summary>
    private static RawFrame GrabClamped(IX11CaptureConnection connection, EvaRectangle region)
    {
        var desktop = connection.Desktop();
        var x0 = Math.Clamp((int)Math.Floor(region.X), desktop.X, desktop.Right);
        var y0 = Math.Clamp((int)Math.Floor(region.Y), desktop.Y, desktop.Bottom);
        var x1 = Math.Clamp((int)Math.Ceiling(region.X + region.Width), desktop.X, desktop.Right);
        var y1 = Math.Clamp((int)Math.Ceiling(region.Y + region.Height), desktop.Y, desktop.Bottom);
        if (x1 <= x0 || y1 <= y0)
            throw new RegionOutsideScreenException();

        var grabbed = connection.Grab(x0, y0, x1 - x0, y1 - y0);
        var frame = new RawFrame(grabbed.Bgra, grabbed.Width, grabbed.Height, x0, y0);
        return CaptureImage.Crop(frame, region);
    }

    private static EvaRectangle ToRectangle(X11Rect rect) => new(rect.X, rect.Y, rect.Width, rect.Height);

    private static IReadOnlyList<X11Monitor> SafeMonitors(IX11CaptureConnection connection)
    {
        try
        {
            return connection.Monitors();
        }
        catch (Exception)
        {
            // RandR is best-effort: a broken query must not fail the capture — the
            // caller falls back to the full desktop (logged once there).
            return [];
        }
    }

    private void NoteRandrFallback(bool randrUnavailable)
    {
        lock (_gate)
        {
            if (_randrFallbackLogged)
                return;
            _randrFallbackLogged = true;
            _logger.LogWarning(
                randrUnavailable
                    ? "RandR reports no monitors — screen capture falls back to the full virtual desktop (further notices suppressed until a primary is found)"
                    : "no primary monitor reported by RandR — screen capture falls back to the full virtual desktop (further notices suppressed until a primary is found)");
        }
    }

    /// <summary>
    /// Opens one connection or throws a clear exception (mapped to 503 by the API):
    /// a dead/missing DISPLAY is a transient service failure, not "unsupported".
    /// </summary>
    private IX11CaptureConnection OpenConnection()
    {
        var connection = _connectionFactory();
        if (connection is null)
            throw new InvalidOperationException(
                "cannot open the X display (DISPLAY unset or the X server is unreachable) — screen capture is unavailable");
        return connection;
    }

    private Task<CaptureResult> Run(CancellationToken ct, Func<CaptureResult> capture) =>
        Task.Run(() =>
        {
            var result = capture();
            _logger.LogDebug("Screen capture {Source}: {Width}x{Height} (RAM only)", result.Source, result.Width, result.Height);
            return result;
        }, ct);
}

/// <summary>
/// The real per-call X11 connection: <c>XOpenDisplay</c> → root grab / monitor
/// enumeration → <c>XCloseDisplay</c> (the M2 contract — nothing is cached between
/// calls). X11Native's process-wide IO-error handler is reused; the request-error
/// handler below turns a BadWindow race (window closed mid-capture) into a failed
/// call instead of the Xlib default handler's <c>exit(1)</c>.
/// </summary>
internal sealed class NativeX11CaptureConnection : IX11CaptureConnection
{
    private readonly IntPtr _display;
    private readonly UIntPtr _root;

    private NativeX11CaptureConnection(IntPtr display)
    {
        _display = display;
        _root = X11Native.XDefaultRootWindow(display);
    }

    /// <summary>Opens one connection, or returns null when the display is unreachable.</summary>
    public static IX11CaptureConnection? Open()
    {
        // Both process-wide handlers must be installed before the first open
        // (XSetIOErrorHandler/XSetErrorHandler need no live connection).
        X11Native.EnsureIoErrorHandlerRegistered();
        X11CaptureNative.EnsureRequestErrorHandlerRegistered();

        var display = X11Native.XOpenDisplay(null); // NULL → $DISPLAY
        return display == IntPtr.Zero ? null : new NativeX11CaptureConnection(display);
    }

    public RawFrame Grab(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "the grab rectangle must be positive");

        var image = X11CaptureNative.XGetImage(_display, _root, x, y, (uint)width, (uint)height,
            X11CaptureNative.AllPlanes, X11CaptureNative.ZPixmap);
        if (image == IntPtr.Zero)
            throw new InvalidOperationException(
                $"XGetImage returned no image for {width}x{height} at ({x},{y}) — the rectangle may lie outside the screen");

        try
        {
            // The struct prefix we need is read with one blittable copy; the trailing
            // function-pointer table is never touched.
            return ConvertToFrame(Marshal.PtrToStructure<X11Image>(image));
        }
        finally
        {
            X11CaptureNative.XDestroyImage(image);
        }
    }

    public X11Rect Desktop()
    {
        if (X11CaptureNative.XGetGeometry(_display, _root, out _, out var x, out var y,
                out var width, out var height, out _, out _) == 0)
            throw new InvalidOperationException("XGetGeometry on the root window failed");
        return new X11Rect(x, y, (int)width, (int)height);
    }

    public IReadOnlyList<X11Monitor> Monitors()
    {
        var count = 0;
        var pointer = X11CaptureNative.XRRGetMonitors(_display, _root, getActive: 1, out count);
        if (pointer == IntPtr.Zero || count <= 0)
            return [];

        try
        {
            var stride = Marshal.SizeOf<XRRMonitorInfo>();
            var monitors = new List<X11Monitor>(count);
            for (var i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<XRRMonitorInfo>(pointer + (nint)(i * stride));
                monitors.Add(new X11Monitor(
                    new X11Rect(info.X, info.Y, info.Width, info.Height),
                    Primary: info.Primary != 0));
            }
            return monitors;
        }
        finally
        {
            X11CaptureNative.XRRFreeMonitors(pointer);
        }
    }

    public bool TryGetActiveWindow(out nint window)
    {
        window = 0;

        // _NET_ACTIVE_WINDOW is CARDINAL (format 32): one window id. Absent atom or
        // absent property (locked screen, everything minimized) → false.
        var atom = X11Native.XInternAtom(_display, AsciiBytes("_NET_ACTIVE_WINDOW"), onlyIfExists: 1);
        if (atom == UIntPtr.Zero)
            return false;

        var status = X11Native.XGetWindowProperty(
            _display, _root, atom,
            longOffset: 0, longLength: 1,
            delete: 0, reqType: UIntPtr.Zero,
            out _, out var format, out var nitems, out _, out var data);
        if (status != 0 || data == IntPtr.Zero || format != 32 || (long)nitems < 1)
            return false;

        try
        {
            var bytes = new byte[4];
            Marshal.Copy(data, bytes, 0, 4);
            window = (nint)BitConverter.ToUInt32(bytes, 0);
            return window != 0;
        }
        finally
        {
            X11Native.XFree(data);
        }
    }

    public bool TryGetWindowRect(nint window, out X11Rect rect)
    {
        rect = default;
        var target = (UIntPtr)(ulong)window;
        if (target == UIntPtr.Zero)
            return false;

        // Absolute position: one translate into the root window's space (no parent walk).
        if (X11CaptureNative.XTranslateCoordinates(_display, target, _root, 0, 0, out var rootX, out var rootY, out _) == 0)
            return false;

        // Size: XGetGeometry (no XWindowAttributes struct marshaling needed).
        if (X11CaptureNative.XGetGeometry(_display, target, out _, out _, out _, out var width, out var height, out _, out _) == 0)
            return false;

        rect = new X11Rect(rootX, rootY, (int)width, (int)height);
        return rect.Width > 0 && rect.Height > 0;
    }

    public void Dispose()
    {
        try { X11Native.XCloseDisplay(_display); } catch { /* best effort */ }
    }

    private static byte[] AsciiBytes(string value)
    {
        var bytes = new byte[value.Length + 1];
        Encoding.ASCII.GetBytes(value, 0, value.Length, bytes, 0);
        return bytes;
    }

    /// <summary>
    /// Converts a ZPixmap image header + data to a tightly packed BGRA frame
    /// (internal for direct unit testing). 32 bpp is already [B,G,R,X] per pixel
    /// (little-endian) — copied row by row, honoring <c>bytes_per_line</c> padding,
    /// and the unused X byte is STAMPED to 255: the X server zero-fills it, and a
    /// zero alpha would make <c>SKBitmap.Resize</c>'s premultiplied filtering turn
    /// the downscaled capture transparent-black (measured 2026-12-26; the Opaque
    /// encoder path ignores alpha, but Resize does not). 24 bpp gains alpha=255.
    /// Anything else (16 bpp, MSBFirst, non-ZPixmap) throws a clear
    /// <see cref="NotSupportedException"/> (mapped to 501).
    /// </summary>
    internal static RawFrame ConvertToFrame(X11Image header)
    {
        if (header.Format != X11CaptureNative.ZPixmap)
            throw new InvalidOperationException($"unexpected X11 image format {header.Format} (expected ZPixmap)");
        if (header.ByteOrder != X11CaptureNative.LSBFirst)
            throw new NotSupportedException($"big-endian X11 images are not supported (byte_order={header.ByteOrder})");

        var width = header.Width;
        var height = header.Height;
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException($"X11 returned a degenerate image ({width}x{height})");

        var pixels = new byte[checked(width * height * 4)];
        var rowBytes = header.BitsPerPixel switch
        {
            32 => width * 4,
            24 => width * 3,
            var bpp => throw new NotSupportedException(
                $"X11 pixel format {bpp} bpp is not supported — Eva expects 32 or 24 bits per pixel"),
        };

        if (header.BitsPerPixel == 32)
        {
            for (var row = 0; row < height; row++)
            {
                var dst = row * width * 4;
                Marshal.Copy(header.Data + (nint)(row * (long)header.BytesPerLine), pixels, dst, rowBytes);
                for (var i = 0; i < rowBytes; i += 4)
                    pixels[dst + i + 3] = 255; // opaque framebuffer — see doc remark
            }
        }
        else
        {
            // 24 bpp: stage the raw rows, then expand [B,G,R] → [B,G,R,255].
            var staged = new byte[checked(header.BytesPerLine * height)];
            Marshal.Copy(header.Data, staged, 0, staged.Length);
            for (var row = 0; row < height; row++)
            {
                var src = row * header.BytesPerLine;
                var dst = row * width * 4;
                for (var col = 0; col < width; col++)
                {
                    pixels[dst] = staged[src];
                    pixels[dst + 1] = staged[src + 1];
                    pixels[dst + 2] = staged[src + 2];
                    pixels[dst + 3] = 255;
                    src += 3;
                    dst += 4;
                }
            }
        }

        return new RawFrame(pixels, width, height);
    }
}

/// <summary>
/// The ZPixmap image struct as declared in <c>&lt;X11/Xlib.h&gt;</c>
/// (<c>width, height, xoffset, format, char* data, byte_order, bitmap_unit,
/// bitmap_bit_order, bitmap_pad, depth, bytes_per_line, bits_per_pixel,
/// red_mask, green_mask, blue_mask, obdata</c>, then the function-pointer table —
/// never declared or touched here). On x64 the managed layout below matches the C
/// layout exactly (data pointer at offset 16, masks at 56/64/72, obdata at 80).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct X11Image
{
    public int Width;
    public int Height;
    public int XOffset;
    public int Format;       // ZPixmap = 2
    public IntPtr Data;      // char* — pixel bytes
    public int ByteOrder;    // LSBFirst = 0
    public int BitmapUnit;
    public int BitmapBitOrder;
    public int BitmapPad;
    public int Depth;
    public int BytesPerLine; // row stride in bytes (>= width * bitsPerPixel / 8)
    public int BitsPerPixel; // 32 or 24 on the supported paths
    public ulong RedMask;
    public ulong GreenMask;
    public ulong BlueMask;
    public IntPtr ObData;
}

/// <summary>
/// The monitor struct as declared in <c>&lt;X11/Xrandr.h&gt;</c>
/// (<c>Atom name; Bool primary; Bool automatic; int noutput,x,y,width,height,
/// mwidth,mheight; RROutput* outputs</c>). Bool is int; on x64 the outputs pointer
/// sits at offset 48 (four bytes of padding after the seven ints) — reproduced by
/// the default Sequential layout.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct XRRMonitorInfo
{
    public UIntPtr Name;     // Atom = unsigned long
    public int Primary;      // Bool = int
    public int Automatic;    // Bool = int
    public int NOutput;
    public int X;
    public int Y;
    public int Width;
    public int Height;
    public int MWidth;       // millimeters (unused)
    public int MHeight;      // millimeters (unused)
    public IntPtr Outputs;   // RROutput* — never dereferenced
}

/// <summary>
/// libX11/libXrandr entry points that <see cref="X11Native"/> does not already
/// cover, plus the process-wide REQUEST-error handler (the IO handler lives in
/// X11Native and is reused as-is).
/// </summary>
internal static class X11CaptureNative
{
    public const int ZPixmap = 2;
    public const int LSBFirst = 0;
    public const ulong AllPlanes = ulong.MaxValue; // XGetImage plane mask (Xlib: AllPlanes)

    /// <summary>
    /// Xlib's default request-error handler prints the error and calls
    /// <c>exit(1)</c> — a BadWindow race (the active window closed between the
    /// property read and the geometry read) would kill the app. This handler logs
    /// and RETURNS, which makes the failed X request return 0/None to its caller
    /// (the capture call then throws a mappable exception → 503) instead of
    /// terminating the process. Same static-delegate-lifetime pattern as
    /// <see cref="X11Native.XIOErrorHandlerDelegate"/> (the delegate must never be
    /// collected while Xlib may call it).
    /// </summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int XRequestErrorHandlerDelegate(IntPtr display, ref XErrorEvent errorEvent);

    /// <summary>Held for the process lifetime — see the delegate's remarks.</summary>
    private static readonly XRequestErrorHandlerDelegate RequestErrorHandler = LogRequestError;

    private static bool s_requestErrorHandlerRegistered;

    /// <summary>True once XSetErrorHandler has accepted the handler (idempotent).</summary>
    public static bool IsRequestErrorHandlerRegistered => Volatile.Read(ref s_requestErrorHandlerRegistered);

    /// <summary>Log sink set by the provider on construction (host logger: console + app.log).</summary>
    internal static ILogger? RequestErrorLogger { get; set; }

    /// <summary>
    /// Installs the request-error handler once per process (XSetErrorHandler
    /// replaces the previous handler and returns it — the previous one is discarded,
    /// which is fine: the only other candidate was Xlib's exit(1) default).
    /// </summary>
    public static void EnsureRequestErrorHandlerRegistered()
    {
        if (Volatile.Read(ref s_requestErrorHandlerRegistered))
            return;
        XSetErrorHandler(RequestErrorHandler);
        Volatile.Write(ref s_requestErrorHandlerRegistered, true);
    }

    private static int LogRequestError(IntPtr display, ref XErrorEvent errorEvent)
    {
        try
        {
            RequestErrorLogger?.LogWarning(
                "X11 request error code {ErrorCode} (request {RequestCode}, minor {MinorCode}) — the failing capture call degrades instead of exiting",
                errorEvent.ErrorCode, errorEvent.RequestCode, errorEvent.MinorCode);
        }
        catch
        {
            // Logging must never throw into Xlib's dispatch.
        }
        return 0; // never exit: the request fails gracefully for its caller
    }

    /// <summary>XErrorEvent as declared in Xlib.h (only the fields we log).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct XErrorEvent
    {
        public int Type;
        public IntPtr Display;    // Xlib pads after `type` on x64
        public UIntPtr ResourceId;
        public ulong Serial;
        public byte ErrorCode;
        public byte RequestCode;
        public byte MinorCode;
    }

    [DllImport("libX11", EntryPoint = "XGetImage")]
    public static extern IntPtr XGetImage(
        IntPtr display, UIntPtr drawable, int x, int y, uint width, uint height, ulong planeMask, int format);

    /// <summary>Frees an XImage returned by XGetImage. The C signature returns int
    /// (Xlib.h); the managed caller ignores the value.</summary>
    [DllImport("libX11", EntryPoint = "XDestroyImage")]
    public static extern int XDestroyImage(IntPtr image);

    [DllImport("libX11", EntryPoint = "XGetGeometry")]
    public static extern int XGetGeometry(
        IntPtr display, UIntPtr drawable, out UIntPtr rootReturn, out int xReturn, out int yReturn,
        out uint widthReturn, out uint heightReturn, out int borderWidthReturn, out int depthReturn);

    [DllImport("libX11", EntryPoint = "XTranslateCoordinates")]
    public static extern int XTranslateCoordinates(
        IntPtr display, UIntPtr srcWindow, UIntPtr destWindow, int srcX, int srcY,
        out int destX, out int destY, out UIntPtr childReturn);

    [DllImport("libX11", EntryPoint = "XSetErrorHandler")]
    private static extern IntPtr XSetErrorHandler(XRequestErrorHandlerDelegate handler);

    [DllImport("libXrandr", EntryPoint = "XRRGetMonitors")]
    public static extern IntPtr XRRGetMonitors(IntPtr display, UIntPtr window, int getActive, out int nMonitors);

    [DllImport("libXrandr", EntryPoint = "XRRFreeMonitors")]
    public static extern void XRRFreeMonitors(IntPtr monitors);
}
