using Eva.Backend.Api;
using Eva.Backend.Services.State;

namespace Eva.Backend.Services.Attachments;

/// <summary>What an attachment holds (§5.2): recorded audio, a screenshot, or text.</summary>
public enum AttachmentKind { Audio, Image, Text }

/// <summary>How an attachment entered the list (§5.2): ● record, 📷 screenshot, + clipboard text, ◎ cache pick.</summary>
public enum AttachmentSource { Record, Screenshot, Clipboard, CachePick }

/// <summary>
/// One attachment-list item. The API surface carries THIS record only — metadata, never
/// bytes (§5.2/§6.1): clients hold the id, the bytes stay in the backend until an action
/// consumes them in-process (Wave 3+).
/// </summary>
public sealed record AttachmentItem(
    string Id,
    AttachmentKind Kind,
    DateTimeOffset CreatedAt,
    long SizeBytes,
    AttachmentSource Source);

/// <summary>
/// The §5.2 attachment list — RAM-ONLY (§6.1/§9): recorded audio, screenshots and text
/// live here until an action consumes or explicitly persists them; the list is never
/// written to the vault, disk, SQLite or any cache table (asserted by tests). Caps come
/// from config (<c>attachments:maxItems</c>, <c>attachments:maxTotalMb</c>); overflow
/// evicts FIFO (oldest first) until BOTH caps hold. Every mutation is announced on the
/// SSE stream as <c>attachments-updated</c> (added/removed/cleared).
///
/// §6.1 exception (user request 2026-12-25): the ⬇ download endpoint
/// (GET /api/attachments/{id}/download) serves the RAM bytes on the user's EXPLICIT
/// request — the same "user explicitly attaches/persists" discipline as screenshots:
/// the egress is user-initiated, into a location the user chooses, with a text-free
/// interaction-log label. The download itself never persists anything backend-side.
///
/// <see cref="TryGetData"/> is the IN-PROCESS consumption seam for Wave 3+ (chat turns,
/// actions) — it is never serialized onto any REST response.
/// </summary>
public sealed class AttachmentStore
{
    private sealed record Entry(AttachmentItem Meta, byte[] Data);

    private readonly AttachmentOptions _options;
    private readonly EvaEventHub? _events;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Dictionary<string, Entry> _items = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public AttachmentStore(AttachmentOptions options, EvaEventHub? events = null, Func<DateTimeOffset>? clock = null)
    {
        _options = options;
        _events = events;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>Current item count (lock-free snapshot — UI hint only).</summary>
    public int Count { get { lock (_gate) return _items.Count; } }

    /// <summary>Total bytes held (lock-free snapshot — UI hint only).</summary>
    public long TotalBytes { get { lock (_gate) return _items.Values.Sum(e => e.Meta.SizeBytes); } }

    /// <summary>
    /// Adds an item and evicts FIFO overflow (oldest first) until both caps hold. A single
    /// new item that alone exceeds <see cref="AttachmentOptions.MaxTotalMb"/> is KEPT
    /// (producers bound their sizes: record ≤ maxSeconds × 32 KB/s, image ≤ 1024 px,
    /// text ≤ maxTextKb) and logged — rejecting a just-captured item because of the
    /// aggregate cap would be worse UX than holding it.
    /// </summary>
    public AttachmentItem Add(AttachmentKind kind, byte[] data, AttachmentSource source)
    {
        ArgumentNullException.ThrowIfNull(data);
        var item = new AttachmentItem(Guid.NewGuid().ToString("N"), kind, _clock(), data.Length, source);
        var evicted = new List<AttachmentItem>();

        lock (_gate)
        {
            _items[item.Id] = new Entry(item, data);
            EvictOverflow(item.Id, evicted);
        }

        foreach (var old in evicted)
            Publish(new { action = "removed", id = old.Id });
        Publish(new { action = "added", item = item.ToDto() });
        return item;
    }

    /// <summary>Removes one item (UI 📎 popup / action consumption). True when it existed.</summary>
    public bool Remove(string id)
    {
        bool removed;
        lock (_gate)
            removed = _items.Remove(id);
        if (removed)
            Publish(new { action = "removed", id });
        return removed;
    }

    /// <summary>
    /// Drops the whole list (announces <c>cleared</c>). Production has no caller yet —
    /// the post-send drop (§5.2 "otherwise it is dropped after send") lands with the Wave 3
    /// action wiring; tests and future waves use this seam.
    /// </summary>
    public int Clear()
    {
        int count;
        lock (_gate)
        {
            count = _items.Count;
            _items.Clear();
        }

        if (count > 0)
            Publish(new { action = "cleared", count });
        return count;
    }

    /// <summary>Metadata list, oldest first — the GET /api/attachments body. NEVER bytes.</summary>
    public IReadOnlyList<AttachmentItem> List()
    {
        lock (_gate)
            return _items.Values.Select(e => e.Meta).OrderBy(i => i.CreatedAt).ThenBy(i => i.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>In-process data access for Wave 3+ consumers (chat/actions). Never serialized.</summary>
    public bool TryGetData(string id, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out byte[] data)
    {
        lock (_gate)
        {
            if (_items.TryGetValue(id, out var entry))
            {
                data = entry.Data;
                return true;
            }
        }

        data = null;
        return false;
    }

    /// <summary>True when an id is currently held (404-vs-204 shaping for consumers).</summary>
    public bool Contains(string id)
    {
        lock (_gate)
            return _items.ContainsKey(id);
    }

    /// <summary>
    /// Metadata lookup for in-process consumers (Wave 4-prep): the chat/refine/todo
    /// paths need the KIND before they resolve the bytes (audio is rejected until
    /// transcribed; text and image map to different payloads). Same MaybeNullWhen
    /// discipline as <see cref="TryGetData"/>; never serialized onto any REST response.
    /// </summary>
    public bool TryGetMeta(string id, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out AttachmentItem item)
    {
        lock (_gate)
        {
            if (_items.TryGetValue(id, out var entry))
            {
                item = entry.Meta;
                return true;
            }
        }

        item = null;
        return false;
    }

    /// <summary>FIFO eviction — oldest first, until both caps hold. Caller holds the gate.</summary>
    private void EvictOverflow(string newestId, List<AttachmentItem> evicted)
    {
        while (_items.Count > _options.MaxItems)
        {
            var oldest = Oldest();
            _items.Remove(oldest.Meta.Id);
            evicted.Add(oldest.Meta);
        }

        while (true)
        {
            var total = _items.Values.Sum(e => e.Meta.SizeBytes);
            if (total <= _options.MaxTotalBytes)
                break;
            var oldest = Oldest();
            if (string.Equals(oldest.Meta.Id, newestId, StringComparison.Ordinal))
                break; // the new item alone exceeds the cap — kept (producer-bounded), see Add()
            _items.Remove(oldest.Meta.Id);
            evicted.Add(oldest.Meta);
        }
    }

    private Entry Oldest()
    {
        Entry? oldest = null;
        foreach (var entry in _items.Values)
        {
            if (oldest is null || entry.Meta.CreatedAt < oldest.Meta.CreatedAt ||
                (entry.Meta.CreatedAt == oldest.Meta.CreatedAt &&
                 string.CompareOrdinal(entry.Meta.Id, oldest.Meta.Id) < 0))
                oldest = entry;
        }

        return oldest!;
    }

    private void Publish(object payload) =>
        _events?.Publish(new ServerEvent("attachments-updated", payload, DateTimeOffset.UtcNow));
}
