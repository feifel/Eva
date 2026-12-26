using Eva.Backend.Services.Attachments;

namespace Eva.Backend.Api;

/// <summary>
/// Wire mapping for the §5.2 attachment enums — strings, never ordinal ints, so the
/// widget/Blazor contract stays stable across builds.
/// </summary>
public static class AttachmentWire
{
    public static string Kind(AttachmentKind kind) => kind switch
    {
        AttachmentKind.Audio => "audio",
        AttachmentKind.Image => "image",
        _ => "text",
    };

    public static string Source(AttachmentSource source) => source switch
    {
        AttachmentSource.Record => "record",
        AttachmentSource.Screenshot => "screenshot",
        AttachmentSource.Clipboard => "clipboard",
        _ => "cache-pick",
    };

    public static AttachmentDto ToDto(this AttachmentItem item) =>
        new(item.Id, Kind(item.Kind), item.CreatedAt, item.SizeBytes, Source(item.Source));
}

/// <summary>
/// One attachment-list item as the clients see it (GET /api/attachments, the add/pick
/// responses). METADATA ONLY — the bytes never leave the backend (§5.2/§6.1); in-process
/// consumers (Wave 3+ chat/actions) reach them through <c>AttachmentStore.TryGetData</c>.
/// </summary>
public sealed record AttachmentDto(
    string Id,
    string Kind,
    DateTimeOffset CreatedAt,
    long SizeBytes,
    string Source);

/// <summary>POST /api/attachments/text — the + menu "text from clipboard" producer.</summary>
public sealed record AttachmentTextRequestDto(string? Text = null);

/// <summary>
/// GET /api/recordings/state + the folded-in <c>recordings</c> block of GET /api/state —
/// the widget red ● (§5.4): recording live, elapsed seconds, hard cap, bullseye state.
/// </summary>
public sealed record RecordingsStateDto(
    bool Recording,
    double ElapsedSeconds,
    int MaxSeconds,
    bool BullseyeActive);

/// <summary>POST /api/bullseye/pick — one cached item into the attachment list.</summary>
public sealed record BullseyePickRequestDto(string? Id = null);

/// <summary>
/// POST /api/capture/screenshot-region — the widget's "Partial Screenshot" region:
/// PHYSICAL virtual-desktop pixels (X/Y may be negative on multi-monitor); the crop
/// happens backend-side, the pixels stay in the backend (§6.1).
/// </summary>
public sealed record ScreenshotRegionRequestDto(
    double X = 0,
    double Y = 0,
    double Width = 0,
    double Height = 0);

/// <summary>
/// POST /api/capture/screenshot — the attachment metadata plus the capture geometry
/// (the pixels stay in the backend, §6.1).
/// </summary>
public sealed record ScreenshotAttachmentDto(
    string Id,
    string Kind,
    DateTimeOffset CreatedAt,
    long SizeBytes,
    string Source,
    int Width,
    int Height);
