using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Eva.Backend.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Actions;

/// <summary>
/// Windows clipboard sink for <c>text.copy</c> (§6.8): the Win32 clipboard API with
/// <c>CF_UNICODETEXT</c> — no child process, no code page, no shell.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsClipboardProvider : IClipboardProvider
{
    private readonly Action<string> _write;
    private readonly ILogger<WindowsClipboardProvider> _logger;

    public WindowsClipboardProvider(ILogger<WindowsClipboardProvider>? logger = null)
        : this(Win32Clipboard.SetText, logger)
    {
    }

    /// <summary>Test seam: replaces the native write so tests never touch the user's clipboard.</summary>
    internal WindowsClipboardProvider(Action<string> write, ILogger<WindowsClipboardProvider>? logger = null)
    {
        _write = write;
        _logger = logger ?? NullLogger<WindowsClipboardProvider>.Instance;
    }

    public async Task<ActionOutcome> CopyAsync(string text, CancellationToken ct = default)
    {
        try
        {
            // Windows applications expect CRLF. One pool thread for the whole call: the
            // clipboard is owned by the thread that opened it.
            await Task.Run(() => _write(text.ReplaceLineEndings("\r\n")), ct);
            return new ActionOutcome(true, ResultText: "Copied to clipboard");
        }
        catch (Win32Exception ex)
        {
            _logger.LogWarning(ex, "writing the clipboard failed");
            return new ActionOutcome(false, Error: $"clipboard unavailable: {ex.Message}");
        }
    }

    private static class Win32Clipboard
    {
        private const uint CfUnicodeText = 13;
        private const uint GmemMoveable = 0x0002;
        private static readonly IntPtr MessageOnlyParent = new(-3);

        public static void SetText(string text)
        {
            // EmptyClipboard needs an owner window, else SetClipboardData may fail.
            var window = CreateWindowEx(0, "STATIC", null, 0, 0, 0, 0, 0,
                MessageOnlyParent, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (window == IntPtr.Zero)
                throw new Win32Exception();

            var memory = IntPtr.Zero;
            try
            {
                memory = Allocate(text);
                Open(window);
                try
                {
                    if (!EmptyClipboard() || SetClipboardData(CfUnicodeText, memory) == IntPtr.Zero)
                        throw new Win32Exception();
                    memory = IntPtr.Zero; // the system owns it now
                }
                finally
                {
                    CloseClipboard();
                }
            }
            finally
            {
                if (memory != IntPtr.Zero)
                    GlobalFree(memory);
                DestroyWindow(window);
            }
        }

        private static IntPtr Allocate(string text)
        {
            var chars = (text + '\0').ToCharArray();
            var memory = GlobalAlloc(GmemMoveable, (nuint)(chars.Length * sizeof(char)));
            if (memory == IntPtr.Zero)
                throw new Win32Exception();
            var target = GlobalLock(memory);
            if (target == IntPtr.Zero)
            {
                var error = new Win32Exception();
                GlobalFree(memory);
                throw error;
            }
            Marshal.Copy(chars, 0, target, chars.Length);
            GlobalUnlock(memory);
            return memory;
        }

        /// <summary>Another process may hold the clipboard briefly — retry for ~0.5 s.</summary>
        private static void Open(IntPtr window)
        {
            for (var attempt = 1; !OpenClipboard(window); attempt++)
            {
                if (attempt >= 10)
                    throw new Win32Exception();
                Thread.Sleep(50);
            }
        }

        [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(int exStyle, string className, string? windowName, int style,
            int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr window);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(IntPtr newOwner);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool EmptyClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetClipboardData(uint format, IntPtr memory);

        [DllImport("user32.dll")]
        private static extern bool CloseClipboard();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalAlloc(uint flags, nuint bytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalLock(IntPtr memory);

        [DllImport("kernel32.dll")]
        private static extern bool GlobalUnlock(IntPtr memory);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GlobalFree(IntPtr memory);
    }
}
