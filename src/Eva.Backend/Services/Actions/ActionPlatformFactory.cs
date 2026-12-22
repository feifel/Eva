using Eva.Backend.Abstractions;
using Microsoft.Extensions.Logging;

namespace Eva.Backend.Services.Actions;

/// <summary>
/// OS-selected platform seams for the action handlers (same discipline as
/// <c>WorklogPlatformFactory</c>): Linux gets the real clipboard/URL implementations,
/// other platforms get honest "not implemented yet" placeholders — Windows lands in
/// Phase 7/8 behind the same interfaces. Tests override both via DI.
/// </summary>
public static class ActionPlatformFactory
{
    public static IClipboardProvider CreateClipboard(ILoggerFactory loggerFactory) =>
        OperatingSystem.IsLinux()
            ? new LinuxClipboardProvider(loggerFactory.CreateLogger<LinuxClipboardProvider>())
            : new UnavailableClipboardProvider(loggerFactory.CreateLogger<UnavailableClipboardProvider>());

    public static IUrlOpener CreateUrlOpener(ILoggerFactory loggerFactory) =>
        OperatingSystem.IsLinux()
            ? new LinuxUrlOpener(loggerFactory.CreateLogger<LinuxUrlOpener>())
            : new UnavailableUrlOpener(loggerFactory.CreateLogger<UnavailableUrlOpener>());
}
