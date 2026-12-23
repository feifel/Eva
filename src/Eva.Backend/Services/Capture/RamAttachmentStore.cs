using System.Collections.Concurrent;
using Eva.Backend.Abstractions;

namespace Eva.Backend.Services.Capture;

/// <summary>
/// Pending screenshot attachments, in RAM only (§5.2/§6.1): the client holds an id, never the
/// pixels. Consumed by the chat turn that uses it; unused ones expire; at most
/// <see cref="Capacity"/> are held.
/// </summary>
public sealed class RamAttachmentStore : IDisposable
{
    public const int Capacity = 4;
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, CaptureResult> _items = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _clock;
    private readonly Timer _sweep;

    public RamAttachmentStore() : this(null) { }

    internal RamAttachmentStore(Func<DateTimeOffset>? clock)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _sweep = new Timer(_ => Purge(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    public int Count => _items.Count;

    public string Add(CaptureResult capture)
    {
        Purge();
        foreach (var oldest in _items.OrderBy(i => i.Value.CapturedAt).Take(Math.Max(0, _items.Count - Capacity + 1)).ToList())
            _items.TryRemove(oldest.Key, out _);

        var id = Guid.NewGuid().ToString("N");
        _items[id] = capture;
        return id;
    }

    public bool TryPeek(string id, out CaptureResult capture)
    {
        Purge();
        return _items.TryGetValue(id, out capture!);
    }

    public bool TryTake(string id, out CaptureResult capture)
    {
        Purge();
        return _items.TryRemove(id, out capture!);
    }

    public bool Remove(string id) => _items.TryRemove(id, out _);

    internal void Purge()
    {
        var cutoff = _clock() - Lifetime;
        foreach (var item in _items)
        {
            if (item.Value.CapturedAt < cutoff)
                _items.TryRemove(item.Key, out _);
        }
    }

    public void Dispose()
    {
        _sweep.Dispose();
        _items.Clear();
    }
}
