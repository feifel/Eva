using System.Runtime.InteropServices;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Capture;
using Eva.Backend.Services.Capture.Linux;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace Eva.Tests;

/// <summary>
/// Linux/X11 screen capture (2026-12-26): pure-logic unit tests over the
/// injectable connection seam (monitor selection, crop bounds, pixel conversion),
/// factory wiring, and — when a real display is reachable — real captures.
/// RAM-only discipline: no test writes pixels to disk.
/// </summary>
public sealed class LinuxScreenCaptureProviderTests
{
    // -- primary-monitor selection (fake connection seam) ------------------------------------------

    [Fact]
    public async Task Screen_PrimaryMonitor_GrabsTheRandRPrimaryRect()
    {
        var (provider, connection) = Rig();
        connection.MonitorList =
        [
            new(new X11Rect(1920, 0, 1280, 1024), Primary: false),
            new(new X11Rect(0, 0, 1920, 1080), Primary: true),
        ];

        await provider.CaptureScreenAsync(allMonitors: false);

        Assert.Equal((0, 0, 1920, 1080), connection.Grabbed.Single());
    }

    [Fact]
    public async Task Screen_AllMonitors_GrabsTheFullVirtualDesktop()
    {
        var (provider, connection) = Rig();
        connection.MonitorList =
        [
            new(new X11Rect(0, 0, 1920, 1080), Primary: true),
            new(new X11Rect(1920, 0, 1280, 1024), Primary: false),
        ];
        connection.DesktopRect = new(0, 0, 3200, 1080);

        await provider.CaptureScreenAsync(allMonitors: true);

        Assert.Equal((0, 0, 3200, 1080), connection.Grabbed.Single());
    }

    [Fact]
    public async Task Screen_NoRandR_FallsBackToTheDesktop_LoggedOnce()
    {
        var logger = new CollectingLogger();
        var (provider, connection) = Rig(logger);
        connection.MonitorList = [];

        await provider.CaptureScreenAsync();
        await provider.CaptureScreenAsync();

        Assert.Equal(2, connection.Grabbed.Count);
        Assert.All(connection.Grabbed, r => Assert.Equal((0, 0, 1920, 1080), r));
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("falls back"));
    }

    [Fact]
    public async Task Screen_RandRFailure_FallsBackToTheDesktop()
    {
        var (provider, connection) = Rig();
        connection.ThrowOnMonitors = true;

        await provider.CaptureScreenAsync();

        Assert.Equal((0, 0, 1920, 1080), connection.Grabbed.Single());
    }

    [Fact]
    public async Task Screen_NoPrimaryFlag_FallsBackToTheDesktop()
    {
        var (provider, connection) = Rig();
        connection.MonitorList = [new(new X11Rect(0, 0, 800, 600), Primary: false)];

        await provider.CaptureScreenAsync();

        Assert.Equal((0, 0, 1920, 1080), connection.Grabbed.Single());
    }

    // -- region crop bounds -------------------------------------------------------------------------

    [Fact]
    public async Task Region_ClampsToTheDesktop()
    {
        var (provider, connection) = Rig();

        var result = await provider.CaptureRegionAsync(new EvaRectangle(-100, -50, 500, 400));

        Assert.Equal((0, 0, 400, 350), connection.Grabbed.Single());
        Assert.Equal((400, 350), (result.Width, result.Height));
        Assert.Equal("region", result.Source);
    }

    [Fact]
    public async Task Region_FullyOutside_ThrowsRegionOutsideScreen()
    {
        var (provider, connection) = Rig();

        await Assert.ThrowsAsync<RegionOutsideScreenException>(
            () => provider.CaptureRegionAsync(new EvaRectangle(5000, 5000, 100, 100)));

        Assert.Empty(connection.Grabbed);
    }

    [Fact]
    public async Task Region_InsideDesktop_GrabsExactlyTheRegion()
    {
        var (provider, connection) = Rig();

        await provider.CaptureRegionAsync(new EvaRectangle(10, 20, 300, 200));

        Assert.Equal((10, 20, 300, 200), connection.Grabbed.Single());
    }

    // -- window capture ------------------------------------------------------------------------------

    [Fact]
    public async Task Window_ZeroResolvesTheActiveWindow()
    {
        var (provider, connection) = Rig();
        connection.ActiveWindow = 4711;
        connection.Windows[4711] = new X11Rect(10, 20, 300, 200);

        var result = await provider.CaptureForegroundAsync();

        Assert.Equal((10, 20, 300, 200), connection.Grabbed.Single());
        Assert.Equal("window", result.Source);
    }

    [Fact]
    public async Task Window_NoActiveWindow_Throws()
    {
        var (provider, _) = Rig();

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.CaptureForegroundAsync());
    }

    [Fact]
    public async Task Window_VanishedMidCapture_Throws()
    {
        var (provider, connection) = Rig();
        connection.ActiveWindow = 99; // the id exists, but the geometry read fails

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.CaptureForegroundAsync());
    }

    [Fact]
    public async Task Window_OffscreenRectangle_IsClampedToTheDesktop()
    {
        var (provider, connection) = Rig();
        connection.Windows[5] = new X11Rect(1800, 900, 400, 400); // mostly off the 1920x1080 desktop

        await provider.CaptureWindowAsync(5);

        Assert.Equal((1800, 900, 120, 180), connection.Grabbed.Single());
    }

    // -- connection lifecycle (M2 contract) -----------------------------------------------------------

    [Fact]
    public async Task EveryCapture_OpensAndClosesItsOwnConnection()
    {
        var opens = 0;
        var closes = 0;
        var provider = new LinuxScreenCaptureProvider(NullLogger.Instance, () =>
        {
            opens++;
            return new CountingConnection(() => closes++);
        });

        await provider.CaptureScreenAsync(allMonitors: true);
        await provider.CaptureScreenAsync(allMonitors: true);

        Assert.Equal(2, opens);
        Assert.Equal(2, closes);
    }

    [Fact]
    public async Task DeadDisplay_ThrowsMappableInvalidOperationException()
    {
        var provider = new LinuxScreenCaptureProvider(NullLogger.Instance, () => null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.CaptureScreenAsync());
    }

    // -- pixel conversion (pure, no libX11) -------------------------------------------------------------

    [Fact]
    public void Convert_32bpp_CopiesRowsHonoringTheStride()
    {
        const int width = 3, height = 2;
        var stride = width * 4 + 5; // padded rows
        var buffer = new byte[stride * height];
        for (var row = 0; row < height; row++)
            for (var col = 0; col < width; col++)
            {
                var pixel = row * 10 + col;
                var at = row * stride + col * 4;
                buffer[at] = (byte)pixel;           // B
                buffer[at + 1] = (byte)(pixel + 50); // G
                buffer[at + 2] = (byte)(pixel + 100); // R
                buffer[at + 3] = 0;                 // X — the X server zero-fills this byte
            }

        var frame = Convert(buffer, width, height, stride, bitsPerPixel: 32);

        Assert.Equal((width, height), (frame.Width, frame.Height));
        for (var row = 0; row < height; row++)
            for (var col = 0; col < width; col++)
            {
                var pixel = row * 10 + col;
                var at = (row * width + col) * 4;
                Assert.Equal((byte)pixel, frame.Bgra[at]);
                Assert.Equal((byte)(pixel + 50), frame.Bgra[at + 1]);
                Assert.Equal((byte)(pixel + 100), frame.Bgra[at + 2]);
                Assert.Equal(255, frame.Bgra[at + 3]); // stamped opaque (Resize would filter a 0 alpha away)
            }
    }

    [Fact]
    public void Convert_24bpp_PadsEveryPixelToOpaque()
    {
        const int width = 2, height = 2;
        var stride = width * 3;
        var buffer = new byte[stride * height];
        for (var i = 0; i < width * height; i++)
        {
            buffer[i * 3] = (byte)(i + 1);
            buffer[i * 3 + 1] = (byte)(i + 50);
            buffer[i * 3 + 2] = (byte)(i + 100);
        }

        var frame = Convert(buffer, width, height, stride, bitsPerPixel: 24);

        for (var i = 0; i < width * height; i++)
        {
            var at = i * 4;
            Assert.Equal((byte)(i + 1), frame.Bgra[at]);
            Assert.Equal((byte)(i + 50), frame.Bgra[at + 1]);
            Assert.Equal((byte)(i + 100), frame.Bgra[at + 2]);
            Assert.Equal(255, frame.Bgra[at + 3]);
        }
    }

    [Theory]
    [InlineData(16)]
    [InlineData(8)]
    public void Convert_UnsupportedDepth_ThrowsNotSupportedException(int bitsPerPixel)
    {
        var header = Header(2, 2, 4, bitsPerPixel);

        var ex = Assert.Throws<NotSupportedException>(() => NativeX11CaptureConnection.ConvertToFrame(header));

        Assert.Contains("bpp", ex.Message);
    }

    [Fact]
    public void Convert_BigEndian_ThrowsNotSupportedException()
    {
        var header = Header(2, 2, 8, 32);
        header.ByteOrder = 1; // MSBFirst

        Assert.Throws<NotSupportedException>(() => NativeX11CaptureConnection.ConvertToFrame(header));
    }

    [Fact]
    public void Convert_NonZPixmap_Throws()
    {
        var header = Header(2, 2, 8, 32);
        header.Format = 0; // XYBitmap

        Assert.Throws<InvalidOperationException>(() => NativeX11CaptureConnection.ConvertToFrame(header));
    }

    // -- factory wiring -------------------------------------------------------------------------------

    [Fact]
    public void Factory_E2eFlag_StaysSynthetic()
    {
        var config = Config(("capture:e2e:enabled", "true"));

        var provider = ScreenCaptureFactory.Create(config, NullLogger.Instance, sessionType: "x11");

        Assert.IsType<SyntheticScreenCaptureProvider>(provider);
    }

    [LinuxFact("X11 session provider selection")]
    public void Factory_X11Session_SelectsTheLinuxProvider()
    {
        var provider = ScreenCaptureFactory.Create(Config([]), NullLogger.Instance, sessionType: "x11");

        Assert.IsType<LinuxScreenCaptureProvider>(provider);
    }

    [LinuxFact("Wayland stays unavailable until the portal lands")]
    public void Factory_WaylandSession_StaysUnavailable()
    {
        var provider = ScreenCaptureFactory.Create(Config([]), NullLogger.Instance, sessionType: "wayland");

        Assert.IsType<UnavailableScreenCaptureProvider>(provider);
    }

    [LinuxFact("unknown sessions stay unavailable")]
    public void Factory_UnknownSession_StaysUnavailable()
    {
        var provider = ScreenCaptureFactory.Create(Config([]), NullLogger.Instance, sessionType: "unknown");

        Assert.IsType<UnavailableScreenCaptureProvider>(provider);
    }

    // -- real captures (skipped when no live X display) -------------------------------------------------

    [X11DisplayFact]
    public async Task RealScreen_ReturnsAPngAtTheDesktopGeometry()
    {
        var provider = new LinuxScreenCaptureProvider();

        var shot = await provider.CaptureScreenAsync(maxLongEdge: 4096);

        Assert.Equal(0x89, shot.PngBytes[0]); // PNG magic — RAM only, nothing saved
        Assert.True(shot.Width > 0 && shot.Height > 0);
        using var bitmap = SKBitmap.Decode(shot.PngBytes);
        Assert.NotNull(bitmap);
        Assert.Equal((shot.Width, shot.Height), (bitmap.Width, bitmap.Height));
        Assert.Equal("screen", shot.Source);
    }

    [X11DisplayFact]
    public async Task RealScreen_RespectsMaxLongEdge()
    {
        var shot = await new LinuxScreenCaptureProvider().CaptureScreenAsync(maxLongEdge: 64);

        Assert.Equal(64, Math.Max(shot.Width, shot.Height));
        Assert.True(Math.Min(shot.Width, shot.Height) <= 64);
    }

    [X11DisplayFact]
    public async Task RealRegion_CropsTheRequestedRectangle()
    {
        var shot = await new LinuxScreenCaptureProvider().CaptureRegionAsync(new EvaRectangle(100, 100, 320, 240));

        Assert.Equal((320, 240), (shot.Width, shot.Height));
        Assert.Equal(0x89, shot.PngBytes[0]);
    }

    [X11DisplayFact]
    public void RealForeground_DoesNotThrow()
    {
        var info = new LinuxScreenCaptureProvider().GetForegroundInfo();

        Assert.NotNull(info);
        Assert.True(info.IdleFor >= TimeSpan.Zero);
        // Title/process may legitimately be null (locked screen, no active window);
        // idle honesty: an unavailable source reports NOT idle.
    }

    [X11DisplayFact]
    public async Task RealScreen_RepeatedCaptures_StayHealthy()
    {
        var provider = new LinuxScreenCaptureProvider();

        for (var i = 0; i < 3; i++)
        {
            var shot = await provider.CaptureScreenAsync(maxLongEdge: 256);
            Assert.True(shot.Width > 0 && shot.Height > 0);
        }
    }

    // -- helpers ------------------------------------------------------------------------------------------

    private static (LinuxScreenCaptureProvider Provider, FakeX11CaptureConnection Connection) Rig(
        ILogger? logger = null)
    {
        var connection = new FakeX11CaptureConnection();
        var provider = new LinuxScreenCaptureProvider(logger ?? NullLogger.Instance, () => connection);
        return (provider, connection);
    }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value))
            .Build();

    private static X11Image Header(int width, int height, int bytesPerLine, int bitsPerPixel) => new()
    {
        Width = width,
        Height = height,
        Format = 2,       // ZPixmap
        ByteOrder = 0,    // LSBFirst
        BytesPerLine = bytesPerLine,
        BitsPerPixel = bitsPerPixel,
        Data = IntPtr.Zero, // never read for the rejection paths
    };

    /// <summary>Runs the real conversion over a pinned managed buffer.</summary>
    private static RawFrame Convert(byte[] buffer, int width, int height, int bytesPerLine, int bitsPerPixel)
    {
        var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            var header = Header(width, height, bytesPerLine, bitsPerPixel);
            header.Data = handle.AddrOfPinnedObject();
            return NativeX11CaptureConnection.ConvertToFrame(header);
        }
        finally
        {
            handle.Free();
        }
    }

    private sealed class CollectingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class FakeX11CaptureConnection : IX11CaptureConnection
    {
        public List<(int X, int Y, int Width, int Height)> Grabbed { get; } = [];
        public X11Rect DesktopRect { get; set; } = new(0, 0, 1920, 1080);
        public IReadOnlyList<X11Monitor> MonitorList { get; set; } = [];
        public bool ThrowOnMonitors { get; set; }
        public nint ActiveWindow { get; set; }
        public Dictionary<nint, X11Rect> Windows { get; } = [];

        public RawFrame Grab(int x, int y, int width, int height)
        {
            Grabbed.Add((x, y, width, height));
            return new RawFrame(new byte[width * height * 4], width, height);
        }

        public X11Rect Desktop() => DesktopRect;

        public IReadOnlyList<X11Monitor> Monitors()
        {
            if (ThrowOnMonitors)
                throw new InvalidOperationException("RandR is broken");
            return MonitorList;
        }

        public bool TryGetActiveWindow(out nint window)
        {
            window = ActiveWindow;
            return window != 0;
        }

        public bool TryGetWindowRect(nint window, out X11Rect rect) => Windows.TryGetValue(window, out rect);

        public void Dispose() { }
    }

    private sealed class CountingConnection(Action onClose) : IX11CaptureConnection
    {
        public RawFrame Grab(int x, int y, int width, int height) => new(new byte[4], 1, 1);
        public X11Rect Desktop() => new(0, 0, 1, 1);
        public IReadOnlyList<X11Monitor> Monitors() => [];
        public bool TryGetActiveWindow(out nint window) { window = 0; return false; }
        public bool TryGetWindowRect(nint window, out X11Rect rect) { rect = default; return false; }
        public void Dispose() => onClose();
    }
}

/// <summary>A real-capture test: skipped when no live X display can be opened.</summary>
internal sealed class X11DisplayFactAttribute : FactAttribute
{
    public X11DisplayFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "Linux/X11 only";
            return;
        }

        try
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")))
            {
                Skip = "DISPLAY not set — no X11 session";
                return;
            }

            // Probe once at discovery: open → close. A dead server or missing libX11
            // skips instead of failing the suite.
            Eva.Backend.Services.Worklog.X11Native.EnsureIoErrorHandlerRegistered();
            var display = Eva.Backend.Services.Worklog.X11Native.XOpenDisplay(null);
            if (display == IntPtr.Zero)
                Skip = "XOpenDisplay failed — the X server is unreachable";
            else
                Eva.Backend.Services.Worklog.X11Native.XCloseDisplay(display);
        }
        catch (Exception ex)
        {
            Skip = $"X11 probe failed: {ex.Message}";
        }
    }
}
