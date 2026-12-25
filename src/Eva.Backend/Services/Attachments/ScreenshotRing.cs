namespace Eva.Backend.Services.Attachments;

/// <summary>One cached bullseye screenshot — id, PNG bytes (shared, never copied on pick), age.</summary>
internal sealed record ScreenshotCacheEntry(string Id, byte[] Png, DateTimeOffset CreatedAt)
{
    public int SizeBytes => Png.Length;
}

/// <summary>
/// The ◎ bullseye screenshot ring (§5.2/§5.4): a RAM ring of full-screen PNGs, oldest
/// dropped beyond <c>bullseye:maxScreenshots</c>. PNG bytes are immutable once produced —
/// a pick SHARES them with the attachment list (zero copy, §8 memory discipline).
/// Nothing here ever touches disk (§6.1).
/// </summary>
internal sealed class ScreenshotRing
{
    private readonly int _max;
    private readonly object _gate = new();
    private readonly Queue<ScreenshotCacheEntry> _items = new();
    private long _totalBytes;

    public ScreenshotRing(int max)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(max);
        _max = max;
    }

    public int Count { get { lock (_gate) return _items.Count; } }

    public long TotalBytes { get { lock (_gate) return _totalBytes; } }

    /// <summary>Pushes one screenshot; drops the oldest beyond the cap.</summary>
    public void Push(string id, byte[] png, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(png);
        lock (_gate)
        {
            _items.Enqueue(new ScreenshotCacheEntry(id, png, at));
            _totalBytes += png.Length;
            while (_items.Count > _max)
                _totalBytes -= _items.Dequeue().SizeBytes;
        }
    }

    /// <summary>Oldest → newest snapshot (the GET /api/bullseye/cache body source).</summary>
    public IReadOnlyList<ScreenshotCacheEntry> Snapshot()
    {
        lock (_gate)
            return _items.ToArray();
    }

    /// <summary>Finds one cached screenshot by id (the pick path).</summary>
    public bool TryFind(string id, out ScreenshotCacheEntry entry)
    {
        lock (_gate)
        {
            foreach (var candidate in _items)
            {
                if (string.Equals(candidate.Id, id, StringComparison.Ordinal))
                {
                    entry = candidate;
                    return true;
                }
            }
        }

        entry = null!;
        return false;
    }
}
