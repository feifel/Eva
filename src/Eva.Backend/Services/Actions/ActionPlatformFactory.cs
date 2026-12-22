using Eva.Backend.Abstractions;
using Microsoft.Extensions.Logging;

namespace Eva.Backend.Services.Actions;

/// <summary>
/// OS-selected platform seams for the action handlers (same discipline as
/// <c>WorklogPlatformFactory</c>): Linux and Windows get real clipboard/URL
/// implementations, other platforms get honest "not implemented" placeholders.
/// Tests override both via DI.
/// </summary>
public static class ActionPlatformFactory
{
    public static IClipboardProvider CreateClipboard(ILoggerFactory loggerFactory)
    {
        if (OperatingSystem.IsWindows())
            return new WindowsClipboardProvider(loggerFactory.CreateLogger<WindowsClipboardProvider>());
        return OperatingSystem.IsLinux()
            ? new LinuxClipboardProvider(loggerFactory.CreateLogger<LinuxClipboardProvider>())
            : new UnavailableClipboardProvider(loggerFactory.CreateLogger<UnavailableClipboardProvider>());
    }

    public static IUrlOpener CreateUrlOpener(ILoggerFactory loggerFactory)
    {
        if (OperatingSystem.IsWindows())
            return new WindowsUrlOpener(loggerFactory.CreateLogger<WindowsUrlOpener>());
        return OperatingSystem.IsLinux()
            ? new LinuxUrlOpener(loggerFactory.CreateLogger<LinuxUrlOpener>())
            : new UnavailableUrlOpener(loggerFactory.CreateLogger<UnavailableUrlOpener>());
    }
}
