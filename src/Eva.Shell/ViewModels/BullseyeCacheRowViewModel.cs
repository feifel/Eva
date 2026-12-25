using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Eva.Shell.Services;

namespace Eva.Shell.ViewModels;

/// <summary>
/// One row of the ◎ bullseye cache popup (§5.2 "Pick from cache"): a cached ring item
/// (mic audio or screenshot ring) the user can pick into the attachment list. Metadata
/// only — the bytes stay in the backend's ring (§6.1), the pick copies them into the
/// attachment list server-side.
/// </summary>
public sealed partial class BullseyeCacheRowViewModel : ObservableObject
{
    public required BullseyeCacheItemDto Item { get; init; }

    public System.Windows.Input.ICommand? PickCommand { get; init; }

    /// <summary>Kind glyph: 🎙 audio ring · 🖼 screenshot ring.</summary>
    public string Glyph => Item.Kind == "audio" ? "🎙" : "🖼";

    /// <summary>Row text: "🖼 2m ago · 412 KB" (audio rows add the clip duration).</summary>
    public string Display
    {
        get
        {
            var age = Item.AgeSeconds < 60
                ? Strings.Get("cache.age.now")
                : Item.AgeSeconds < 3600
                    ? $"{(int)(Item.AgeSeconds / 60)}m"
                    : $"{(int)(Item.AgeSeconds / 3600)}h {(int)(Item.AgeSeconds % 3600 / 60)}m";
            var size = Item.SizeBytes < 1024
                ? $"{Item.SizeBytes} B"
                : Item.SizeBytes < 1024 * 1024
                    ? $"{Math.Round(Item.SizeBytes / 1024.0)} KB"
                    : $"{Item.SizeBytes / (1024.0 * 1024.0):F1} MB";
            var duration = Item.DurationSeconds is { } seconds
                ? $" · {TimeSpan.FromSeconds(seconds).ToString(@"m\:ss", CultureInfo.InvariantCulture)}"
                : "";
            return $"{Glyph} {age} · {size}{duration}";
        }
    }

    /// <summary>＋ tooltip — pick this cached item into the attachment list.</summary>
    public string PickTooltip => Strings.Get("cache.pick");
}