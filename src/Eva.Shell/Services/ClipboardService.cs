using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;

namespace Eva.Shell.Services;

/// <summary>System-clipboard access for the 📋 Text attachment button (§5.2).</summary>
public interface IClipboardService
{
    /// <summary>Current clipboard text, or null when unavailable/empty.</summary>
    Task<string?> GetTextAsync();
}

/// <summary>
/// Cross-platform clipboard via the active window's TopLevel (Windows: CF_TEXT/Unicode,
/// Linux: X11/wayland through Avalonia's platform clipboard). Resolves the window lazily
/// so the service can be registered before the widget exists. Never throws — a missing
/// clipboard yields null (the button then shows the "empty" hint).
/// </summary>
public sealed class ClipboardService : IClipboardService
{
    public async Task<string?> GetTextAsync()
    {
        try
        {
            var desktop = Avalonia.Application.Current?.ApplicationLifetime
                as IClassicDesktopStyleApplicationLifetime;
            var window = desktop?.MainWindow ?? desktop?.Windows.FirstOrDefault();
            var clipboard = TopLevel.GetTopLevel(window)?.Clipboard;
            if (clipboard is null)
                return null;

            var text = await clipboard.TryGetTextAsync();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (Exception)
        {
            // No desktop session / clipboard backend — treat as empty.
            return null;
        }
    }
}
