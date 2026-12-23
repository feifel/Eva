using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Eva.Backend.Services.Capture.Windows;

/// <summary>
/// One-shot Windows.Graphics.Capture grab through the raw WinRT ABI. Deliberately no CsWinRT:
/// that needs a <c>net10.0-windows…</c> target framework, while this file compiles in the
/// cross-platform <c>net10.0</c> build (§16). Vtable slots follow the SDK headers
/// (IUnknown = 0–2, IInspectable = 3–5, first own member = 6).
/// </summary>
[SupportedOSPlatform("windows")]
public static unsafe class WgcCapture
{
    private static readonly Guid IidCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid IidCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IidFramePoolStatics2 = new("589B103F-6BBC-5DF5-A991-02E28B3B66D5");
    private static readonly Guid IidSession2 = new("2C39AE40-7D2E-5044-804E-8B6799D4CF9E");
    private static readonly Guid IidSession3 = new("F2CDD966-22AE-5EA1-9596-3A289344C3BE");
    private static readonly Guid IidClosable = new("30D5A829-7FA4-4026-83BB-D75BAE4EA99E");
    private static readonly Guid IidDxgiDevice = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
    private static readonly Guid IidDxgiAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Guid IidTexture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    private const int FormatB8G8R8A8 = 87;
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(3);

    public static bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041);

    /// <summary>Size of a capture item in physical pixels — creates the item, acquires no pixels.</summary>
    public static (int Width, int Height) ItemSize(nint handle, bool isMonitor)
    {
        var item = CreateItem(handle, isMonitor);
        try
        {
            SizeInt32 size;
            Check(((delegate* unmanaged<nint, SizeInt32*, int>)Slot(item, 7))(item, &size), "get_Size");
            return (size.Width, size.Height);
        }
        finally
        {
            Release(item);
        }
    }

    /// <summary>Consumer of the mapped BGRA pixels; the memory is valid only during the call.</summary>
    public delegate T PixelReader<out T>(nint pixels, int rowBytes, int width, int height);

    /// <summary>Guards the cached device: the immediate context is single threaded.</summary>
    private static readonly object Gate = new();

    private static nint _device, _context, _winrtDevice, _poolStatics;

    public static T Grab<T>(nint handle, bool isMonitor, PixelReader<T> read, CancellationToken ct)
    {
        lock (Gate)
        {
            try
            {
                return GrabOnce(handle, isMonitor, read, ct);
            }
            catch (InvalidOperationException) when (DeviceRemoved())
            {
                DropDevice(); // driver reset / GPU change: recreate and retry once
                return GrabOnce(handle, isMonitor, read, ct);
            }
        }
    }

    private static bool DeviceRemoved() =>
        _device != 0 && ((delegate* unmanaged<nint, int>)Slot(_device, 39))(_device) < 0; // GetDeviceRemovedReason

    private static void DropDevice()
    {
        Release(_winrtDevice);
        Release(_context);
        Release(_device);
        _winrtDevice = _context = _device = 0;
    }

    private static void EnsureDevice()
    {
        if (DeviceRemoved())
            DropDevice();
        if (_winrtDevice != 0)
            return;

        nint dxgi = 0;
        try
        {
            CreateDevice(out _device, out _context);
            dxgi = QueryInterface(_device, IidDxgiDevice);
            Check(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out _winrtDevice), "CreateDirect3D11Device");
        }
        catch
        {
            DropDevice();
            throw;
        }
        finally
        {
            Release(dxgi);
        }
    }

    private static T GrabOnce<T>(nint handle, bool isMonitor, PixelReader<T> read, CancellationToken ct)
    {
        nint item = 0, pool = 0, session = 0, frame = 0;
        try
        {
            item = CreateItem(handle, isMonitor);
            SizeInt32 size;
            Check(((delegate* unmanaged<nint, SizeInt32*, int>)Slot(item, 7))(item, &size), "get_Size");
            if (size.Width <= 0 || size.Height <= 0)
                throw new InvalidOperationException("the capture target has no size");

            EnsureDevice();
            if (_poolStatics == 0)
                _poolStatics = ActivationFactory("Windows.Graphics.Capture.Direct3D11CaptureFramePool", IidFramePoolStatics2);
            Check(((delegate* unmanaged<nint, nint, int, int, SizeInt32, nint*, int>)Slot(_poolStatics, 6))(
                _poolStatics, _winrtDevice, FormatB8G8R8A8, 1, size, &pool), "CreateFreeThreaded");
            Check(((delegate* unmanaged<nint, nint, nint*, int>)Slot(pool, 10))(pool, item, &session), "CreateCaptureSession");

            // Best effort: no cursor, no yellow capture border (older builds lack the interfaces).
            TrySetBool(session, IidSession2, false);
            TrySetBool(session, IidSession3, false);
            Check(((delegate* unmanaged<nint, int>)Slot(session, 6))(session), "StartCapture");

            var waited = Stopwatch.StartNew();
            while (frame == 0)
            {
                ct.ThrowIfCancellationRequested();
                nint next;
                Check(((delegate* unmanaged<nint, nint*, int>)Slot(pool, 7))(pool, &next), "TryGetNextFrame");
                frame = next;
                if (frame != 0)
                    break;
                if (waited.Elapsed > FrameTimeout)
                    throw new TimeoutException("no capture frame arrived");
                Thread.Sleep(10);
            }

            return ReadPixels(frame, read);
        }
        finally
        {
            Close(frame);
            Close(session);
            Close(pool);
            Release(item);
        }
    }

    private static T ReadPixels<T>(nint frame, PixelReader<T> read)
    {
        nint surface = 0, access = 0, texture = 0, staging = 0;
        try
        {
            SizeInt32 content;
            Check(((delegate* unmanaged<nint, nint*, int>)Slot(frame, 6))(frame, &surface), "get_Surface");
            Check(((delegate* unmanaged<nint, SizeInt32*, int>)Slot(frame, 8))(frame, &content), "get_ContentSize");
            access = QueryInterface(surface, IidDxgiAccess);
            var textureIid = IidTexture2D;
            Check(((delegate* unmanaged<nint, Guid*, nint*, int>)Slot(access, 3))(access, &textureIid, &texture), "GetInterface");

            TextureDesc desc;
            ((delegate* unmanaged<nint, TextureDesc*, void>)Slot(texture, 10))(texture, &desc);
            desc.Usage = 3;                // staging
            desc.BindFlags = 0;
            desc.CpuAccessFlags = 0x20000; // read
            desc.MiscFlags = 0;
            Check(((delegate* unmanaged<nint, TextureDesc*, nint, nint*, int>)Slot(_device, 5))(_device, &desc, 0, &staging), "CreateTexture2D");
            ((delegate* unmanaged<nint, nint, nint, void>)Slot(_context, 47))(_context, staging, texture); // CopyResource

            MappedResource mapped;
            Check(((delegate* unmanaged<nint, nint, uint, int, uint, MappedResource*, int>)Slot(_context, 14))(
                _context, staging, 0, 1, 0, &mapped), "Map");
            try
            {
                return read(mapped.Data, (int)mapped.RowPitch,
                    Math.Min(content.Width, (int)desc.Width), Math.Min(content.Height, (int)desc.Height));
            }
            finally
            {
                ((delegate* unmanaged<nint, nint, uint, void>)Slot(_context, 15))(_context, staging, 0); // Unmap
            }
        }
        finally
        {
            Release(staging);
            Release(texture);
            Release(access);
            Release(surface);
        }
    }

    private static nint CreateItem(nint handle, bool isMonitor)
    {
        var factory = ActivationFactory("Windows.Graphics.Capture.GraphicsCaptureItem", IidCaptureItemInterop);
        try
        {
            var iid = IidCaptureItem;
            nint item;
            // IGraphicsCaptureItemInterop (IUnknown based): 3 = CreateForWindow, 4 = CreateForMonitor.
            Check(((delegate* unmanaged<nint, nint, Guid*, nint*, int>)Slot(factory, isMonitor ? 4 : 3))(
                factory, handle, &iid, &item), isMonitor ? "CreateForMonitor" : "CreateForWindow");
            return item;
        }
        finally
        {
            Release(factory);
        }
    }

    private static void CreateDevice(out nint device, out nint context)
    {
        const uint BgraSupport = 0x20;
        var hr = D3D11CreateDevice(0, 1 /* hardware */, 0, BgraSupport, 0, 0, 7, out device, out _, out context);
        if (hr < 0)
            hr = D3D11CreateDevice(0, 5 /* WARP */, 0, BgraSupport, 0, 0, 7, out device, out _, out context);
        Check(hr, "D3D11CreateDevice");
    }

    private static nint ActivationFactory(string className, Guid iid)
    {
        Check(WindowsCreateString(className, className.Length, out var name), "WindowsCreateString");
        try
        {
            Check(RoGetActivationFactory(name, ref iid, out var factory), "RoGetActivationFactory");
            return factory;
        }
        finally
        {
            _ = WindowsDeleteString(name);
        }
    }

    private static void TrySetBool(nint session, Guid iid, bool value)
    {
        if (Marshal.QueryInterface(session, in iid, out var extended) < 0)
            return;
        _ = ((delegate* unmanaged<nint, byte, int>)Slot(extended, 7))(extended, value ? (byte)1 : (byte)0);
        Release(extended);
    }

    private static void* Slot(nint instance, int index) => (*(void***)instance)[index];

    private static nint QueryInterface(nint instance, Guid iid)
    {
        Check(Marshal.QueryInterface(instance, in iid, out var result), "QueryInterface");
        return result;
    }

    private static void Close(nint instance)
    {
        if (instance == 0)
            return;
        var iid = IidClosable;
        if (Marshal.QueryInterface(instance, in iid, out var closable) >= 0)
        {
            _ = ((delegate* unmanaged<nint, int>)Slot(closable, 6))(closable);
            Release(closable);
        }

        Release(instance);
    }

    private static void Release(nint instance)
    {
        if (instance != 0)
            Marshal.Release(instance);
    }

    private static void Check(int hr, string step)
    {
        if (hr < 0)
            throw new InvalidOperationException($"screen capture failed at {step} (0x{hr:X8})");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SizeInt32 { public int Width, Height; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TextureDesc
    {
        public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MappedResource { public nint Data; public uint RowPitch, DepthPitch; }

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(nint adapter, int driverType, nint software, uint flags,
        nint featureLevels, uint featureLevelCount, uint sdkVersion, out nint device, out int featureLevel, out nint context);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);

    [DllImport("combase.dll")]
    private static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string source, int length, out nint hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(nint hstring);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(nint classId, ref Guid iid, out nint factory);
}
