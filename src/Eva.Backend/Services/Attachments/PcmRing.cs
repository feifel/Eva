namespace Eva.Backend.Services.Attachments;

/// <summary>One sealed stretch of microphone PCM plus the moment it started (§5.4 ring).</summary>
internal readonly record struct PcmSegment(byte[] Data, DateTimeOffset StartedAt)
{
    public int Length => Data.Length;
}

/// <summary>An immutable snapshot of the bullseye audio ring (one contiguous WAV-ready PCM buffer).</summary>
internal sealed record PcmSnapshot(byte[] Data, DateTimeOffset OldestAt, double DurationSeconds)
{
    public static readonly PcmSnapshot Empty = new([], DateTimeOffset.MinValue, 0);
    public bool HasData => Data.Length > 0;
}

/// <summary>
/// The ◎ bullseye microphone ring buffer (§5.2/§5.4): a fixed-capacity RAM ring over
/// 16 kHz mono PCM 16-bit; when full, the OLDEST samples are dropped. Implemented as
/// sealed ~1-second segments plus one open segment — eviction is exact by age, the
/// oldest retained sample time is known, and a pick is one contiguous copy (bounded by
/// the ring length, ≤ audioRingMinutes × 32 KB/s). Nothing here ever touches disk (§6.1).
///
/// Frame alignment: chunks are appended as they arrive; segments seal at ≥1 s, so the
/// ring never splits a PCM frame across a segment boundary in a way that matters for
/// playback (the snapshot is a flat byte stream; consumers re-header it as WAV).
/// </summary>
internal sealed class PcmRing
{
    private readonly long _capacityBytes;
    private readonly int _bytesPerSecond;
    private readonly object _gate = new();
    private readonly Queue<PcmSegment> _sealed = new();
    private readonly MemoryStream _open = new();
    private long _totalBytes;
    private DateTimeOffset _openStartedAt = DateTimeOffset.MinValue;

    public PcmRing(TimeSpan capacity, int sampleRateHz, int channels, int bytesPerSample = 2)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRateHz);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytesPerSample);
        _bytesPerSecond = sampleRateHz * channels * bytesPerSample;
        // Never below one second of audio — a segment could not seal inside the cap.
        _capacityBytes = Math.Max(_bytesPerSecond, (long)Math.Round(capacity.TotalSeconds * _bytesPerSecond));
    }

    /// <summary>Appends microphone PCM (caller-owned memory is copied), dropping the oldest bytes when full.</summary>
    public void Add(ReadOnlyMemory<byte> pcm, DateTimeOffset at)
    {
        if (pcm.Length == 0)
            return;

        lock (_gate)
        {
            // N4 (Wave 2b review): a single chunk at least as large as the WHOLE ring
            // would otherwise be retained forever — the open segment is never evicted
            // and the eviction loop below only drops SEALED segments. Keep only the
            // newest capacity bytes instead (one sealed segment, backdated to when the
            // dropped prefix would have started).
            if (pcm.Length >= _capacityBytes)
            {
                var keep = (int)Math.Min(pcm.Length, _capacityBytes);
                var dropped = pcm.Length - keep;
                _sealed.Clear();
                _open.SetLength(0);
                var retained = pcm.Slice(pcm.Length - keep).ToArray();
                _sealed.Enqueue(new PcmSegment(
                    retained,
                    at - TimeSpan.FromSeconds((double)dropped / _bytesPerSecond)));
                _totalBytes = _capacityBytes;
                _openStartedAt = at;
                return;
            }

            if (_open.Length == 0 && _openStartedAt == DateTimeOffset.MinValue)
                _openStartedAt = at;

            _open.Write(pcm.Span);
            _totalBytes += pcm.Length;

            if (_open.Length >= _bytesPerSecond) // seal at ≥1 s — keeps segment count bounded (≤ ring length)
            {
                _sealed.Enqueue(new PcmSegment(_open.ToArray(), _openStartedAt));
                _open.SetLength(0);
                _openStartedAt = at;
            }

            while (_totalBytes > _capacityBytes && _sealed.Count > 0)
                _totalBytes -= _sealed.Dequeue().Length;
        }
    }

    /// <summary>Bytes currently retained (cache-list size).</summary>
    public long Bytes { get { lock (_gate) return _totalBytes; } }

    /// <summary>
    /// COPY-FREE cache statistics — the GET /api/bullseye/cache listing path (Wave 4
    /// polls it) must never copy the ring (up to ~19.2 MB per poll). One lock, no
    /// allocation. <see cref="Snapshot"/> stays the pick-path copy.
    /// </summary>
    public (long Bytes, double DurationSeconds, DateTimeOffset OldestAt) Stats()
    {
        lock (_gate)
        {
            if (_totalBytes == 0)
                return (0, 0, DateTimeOffset.MinValue);
            var oldestAt = _sealed.Count > 0 ? _sealed.Peek().StartedAt : _openStartedAt;
            return (_totalBytes, (double)_totalBytes / _bytesPerSecond, oldestAt);
        }
    }

    /// <summary>Whether any audio is retained yet.</summary>
    public bool HasData { get { lock (_gate) return Bytes > 0; } }

    /// <summary>
    /// One contiguous copy of the retained audio, oldest → newest, with the age of the
    /// oldest retained sample and the cached duration. The copy keeps the attachment
    /// IMMUTABLE once picked (the ring keeps writing) — bounded by the ring length.
    /// </summary>
    public PcmSnapshot Snapshot()
    {
        lock (_gate)
        {
            if (_totalBytes == 0)
                return PcmSnapshot.Empty;

            var data = new byte[_totalBytes];
            var offset = 0;
            foreach (var segment in _sealed)
            {
                Buffer.BlockCopy(segment.Data, 0, data, offset, segment.Length);
                offset += segment.Length;
            }

            Buffer.BlockCopy(_open.GetBuffer(), 0, data, offset, (int)_open.Length);

            var oldestAt = _sealed.Count > 0 ? _sealed.Peek().StartedAt : _openStartedAt;
            return new PcmSnapshot(data, oldestAt, (double)_totalBytes / _bytesPerSecond);
        }
    }
}
