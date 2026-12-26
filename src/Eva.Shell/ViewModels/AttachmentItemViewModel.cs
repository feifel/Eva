using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Eva.Shell.Services;

namespace Eva.Shell.ViewModels;

/// <summary>
/// One row of the 📎 attachments popup (§5.2): metadata only (kind/source/age/size —
/// the bytes never leave the backend until an explicit user action, §6.1; deliberately
/// NO inline preview — a thumbnail would be the only pixel surface in the shell, and
/// metadata chips keep the privacy discipline trivially airtight).
/// Remove → DELETE /api/attachments/{id}. Clicking the NAME (rendered as a link)
/// downloads → opens the backend download URL in the default browser (user request
/// 2026-12-26 — the separate ⬇ button was replaced by the link; the browser's save
/// dialog is the user's choice of location).
/// </summary>
public sealed partial class AttachmentItemViewModel : ObservableObject
{
    public required AttachmentDto Item { get; init; }

    public System.Windows.Input.ICommand? RemoveCommand { get; init; }

    public System.Windows.Input.ICommand? DownloadCommand { get; init; }

    /// <summary>Kind glyph: 🎙 audio · 🖼 image · 📄 text.</summary>
    public string Glyph => Item.Kind switch
    {
        "audio" => "🎙",
        "image" => "🖼",
        _ => "📄",
    };

    /// <summary>Localized source label (record/screenshot/clipboard/cache-pick).</summary>
    public string SourceLabel => Strings.Get("attachment.source." + Item.Source);

    /// <summary>Age since capture ("just now" / "2m" / "1h 5m"), invariant.</summary>
    public string AgeLabel => FormatAge(DateTimeOffset.UtcNow - Item.CreatedAt);

    /// <summary>Human size ("412 KB" / "1.2 MB").</summary>
    public string SizeLabel => FormatSize(Item.SizeBytes);

    /// <summary>Popup row text: "🖼 screenshot · 2m · 412 KB".</summary>
    public string Display => $"{Glyph} {SourceLabel} · {AgeLabel} · {SizeLabel}";

    /// <summary>✕ tooltip — remove this attachment from the list.</summary>
    public string RemoveTooltip => Strings.Get("attachments.remove");

    /// <summary>Link tooltip — download this attachment via the backend (browser save
    /// dialog); the attachment NAME is the clickable link (no separate ⬇ button).</summary>
    public string DownloadTooltip => Strings.Get("attachments.download");

    private static string FormatAge(TimeSpan age)
    {
        if (age < TimeSpan.FromMinutes(1))
            return Strings.Get("attachment.age.now");
        if (age < TimeSpan.FromHours(1))
            return $"{(int)age.TotalMinutes}m";
        return $"{(int)age.TotalHours}h {age.Minutes}m";
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024)
            return $"{bytes} B";
        if (bytes < 1024 * 1024)
            return $"{Math.Round(bytes / 1024.0)} KB";
        return $"{bytes / (1024.0 * 1024.0):F1} MB";
    }
}