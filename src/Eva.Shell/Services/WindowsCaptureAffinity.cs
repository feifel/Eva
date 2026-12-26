using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Eva.Shell.Services;

/// <summary>Windows window-property plumbing for capture identity.
/// The Phase-8 WDA_EXCLUDEFROMCAPTURE exclusion members (ExcludeProcessWindows /
/// Exclude / Restore) were removed together with their only caller
/// (IWindowActions.ExcludeFromCaptureAsync) — the region selector's cross-platform
/// hide-until-capture-done contract is the deliberate replacement (review N3).
/// MarkAsEva stays: TrayController marks the widget so the backend recognises it.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsCaptureAffinity
{
    /// <summary>Same property name the backend reads (Win32Desktop.OwnWindowProperty).</summary>
    public static void MarkAsEva(nint window) => SetPropW(window, "Eva.OwnWindow", 1);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetPropW(nint window, string name, nint value);
}
