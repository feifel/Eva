using System.Diagnostics;

namespace Eva.Shell.Services;

/// <summary>Opens URLs in the user's default browser (⛶ Maximized, §5.1/§5.5).</summary>
public interface IBrowserLauncher
{
    void Open(string url);
}

/// <summary>
/// Cross-platform default-browser launch — UseShellExecute maps to xdg-open on Linux
/// and ShellExecute on Windows. No platform-specific code in the shell (AGENTS.md rule).
/// </summary>
public sealed class BrowserLauncher : IBrowserLauncher
{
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
}
