using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Eva.Backend.Services.Capture.Windows;
using SkiaSharp;

namespace Eva.Tests;

/// <summary>
/// Real Windows.Graphics.Capture. PRIVACY: only the test's OWN solid-colour fixture window is
/// ever captured (in memory, nothing saved). Monitors are only measured, never captured.
/// </summary>
[SupportedOSPlatform("windows")] // reached through Windows-only attributes
[Collection(DesktopCollection.Name)]
public sealed class WindowsCaptureRealTests
{
    [InteractiveDesktopFact]
    public async Task Wgc_CapturesOwnFixtureWindow_PhysicalPixels_AndDownscales()
    {
        using var fixture = new FixtureWindow(400, 300);
        var provider = new WindowsScreenCaptureProvider();

        var full = await provider.CaptureWindowAsync(fixture.Handle, maxLongEdge: 4096);
        using (var bitmap = SKBitmap.Decode(full.PngBytes))
        {
            // Per-monitor aware fixture: physical pixels == requested size.
            Assert.InRange(bitmap.Width, 398, 402);
            Assert.InRange(bitmap.Height, 298, 302);
            var centre = bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
            Assert.Equal((255, 0, 0), (centre.Red, centre.Green, centre.Blue));
        }

        var small = await provider.CaptureWindowAsync(fixture.Handle, maxLongEdge: 100);
        Assert.Equal((100, 75), (small.Width, small.Height));
        Assert.Equal("window", small.Source);
        Assert.Equal((byte)0x89, small.PngBytes[0]);

        Assert.True(Win32Desktop.TryDescribe(fixture.Handle, out var title, out var process));
        Assert.Equal(FixtureWindow.Title, title);
        Assert.False(string.IsNullOrEmpty(process));
    }

    [InteractiveDesktopFact]
    public void Wgc_RepeatedCaptures_DoNotLeakHandlesOrMemory()
    {
        using var fixture = new FixtureWindow(400, 300);
        var provider = new WindowsScreenCaptureProvider();
        void Capture(int times)
        {
            for (var i = 0; i < times; i++)
                provider.CaptureWindowAsync(fixture.Handle, maxLongEdge: 200).GetAwaiter().GetResult();
        }

        static (int Handles, long Bytes) Measure()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            using var process = Process.GetCurrentProcess();
            return (process.HandleCount, process.PrivateMemorySize64);
        }

        Capture(50); // warm up: device, factories, driver caches
        var before = Measure();
        Capture(300);
        // WGC/D3D release per-capture handles lazily (seen: up to two minutes later), so wait
        // for them to drain. A real leak (>= 1 handle per capture) never does.
        var after = Measure();
        for (var waited = 0; after.Handles - before.Handles >= 100 && waited < 240; waited += 10)
        {
            Thread.Sleep(TimeSpan.FromSeconds(10));
            after = Measure();
        }
        Assert.True(after.Handles - before.Handles < 100, $"handles {before.Handles} → {after.Handles}");
        // One leaked 400x300 frame per capture alone would be ~140 MB.
        Assert.True(after.Bytes - before.Bytes < 60_000_000, $"private bytes {before.Bytes} → {after.Bytes}");
    }

    [InteractiveDesktopFact]
    public void OwnWindowMarker_IsRecognised()
    {
        using var fixture = new FixtureWindow(100, 80);
        Assert.True(Win32Desktop.IsEvaWindow(fixture.Handle)); // same process
    }

    [InteractiveDesktopFact]
    public void Wgc_MonitorItems_MatchPhysicalMonitorSizes_WithoutCapturing()
    {
        var monitors = Win32Desktop.Monitors();

        Assert.Single(monitors, m => m.Primary);
        foreach (var monitor in monitors)
            Assert.Equal((monitor.Width, monitor.Height), WgcCapture.ItemSize(monitor.Handle, isMonitor: true));
    }

    [WindowsFact]
    public void Idle_ProbesAnswer()
    {
        var idle = Win32Desktop.IdleTime();
        Assert.NotNull(idle);
        Assert.True(idle >= TimeSpan.Zero);
        _ = Win32Desktop.IsSessionLocked();
    }

    /// <summary>A borderless, non-activating red window with its own message pump.</summary>
    private sealed class FixtureWindow : IDisposable
    {
        public const string Title = "Eva WGC test fixture";

        private readonly Thread _thread;
        private readonly ManualResetEventSlim _ready = new();
        private volatile bool _stop;

        public FixtureWindow(int width, int height)
        {
            _thread = new Thread(() => Run(width, height)) { IsBackground = true };
            _thread.Start();
            _ready.Wait(TimeSpan.FromSeconds(5));
            Assert.NotEqual(0, Handle);
            Thread.Sleep(500); // first paint + composition
        }

        public nint Handle { get; private set; }

        private void Run(int width, int height)
        {
            SetThreadDpiAwarenessContext(-4);
            var name = "EvaWgcFixture" + Guid.NewGuid().ToString("N");
            var brush = CreateSolidBrush(0x0000FF); // COLORREF 0x00BBGGRR = red
            var wc = new WNDCLASSEXW
            {
                cbSize = Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = NativeLibrary.GetExport(NativeLibrary.Load("user32.dll"), "DefWindowProcW"),
                hbrBackground = brush,
                lpszClassName = name,
            };
            RegisterClassExW(ref wc);
            // TOPMOST | TOOLWINDOW | NOACTIVATE; POPUP | VISIBLE
            Handle = CreateWindowExW(0x08000088, name, Title, 0x90000000, 60, 60, width, height, 0, 0, 0, 0);
            UpdateWindow(Handle);
            _ready.Set();

            while (!_stop)
            {
                while (PeekMessageW(out var message, 0, 0, 0, 1))
                    DispatchMessageW(ref message);
                Thread.Sleep(10);
            }

            DestroyWindow(Handle);
            UnregisterClassW(name, 0);
            DeleteObject(brush);
        }

        public void Dispose()
        {
            _stop = true;
            _thread.Join(TimeSpan.FromSeconds(5));
            _ready.Dispose();
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEXW
        {
            public int cbSize, style;
            public nint lpfnWndProc;
            public int cbClsExtra, cbWndExtra;
            public nint hInstance, hIcon, hCursor, hbrBackground;
            public string? lpszMenuName;
            public string lpszClassName;
            public nint hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public nint hwnd;
            public uint message;
            public nint wParam, lParam;
            public uint time;
            public int x, y;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool UnregisterClassW(string name, nint instance);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern nint CreateWindowExW(uint exStyle, string cls, string title, uint style,
            int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
        [DllImport("user32.dll")] private static extern bool UpdateWindow(nint window);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
        [DllImport("user32.dll")] private static extern bool PeekMessageW(out MSG message, nint window, uint min, uint max, uint remove);
        [DllImport("user32.dll")] private static extern nint DispatchMessageW(ref MSG message);
        [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
        [DllImport("gdi32.dll")] private static extern nint CreateSolidBrush(uint color);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint handle);
    }
}
