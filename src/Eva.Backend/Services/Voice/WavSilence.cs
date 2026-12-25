namespace Eva.Backend.Services.Voice;

/// <summary>
/// Pre-STT energy analysis of one captured/attachment WAV (§6.5 honesty upgrade,
/// 2026-12-25 live-test report): separates "the CAPTURE was silence" (muted or
/// unplugged microphone, wrong default device — nothing to transcribe) from "the STT
/// found no speech in audio that HAS energy" (genuinely empty transcript). Without
/// this split the widget showed the misleading "No speech detected" for a silent
/// capture — the user's mic was fine/unmuted, the DEFAULT SOURCE was a dead device.
/// </summary>
/// <remarks>
/// <para>
/// <b>Threshold (documented decision, 2026-12-25):</b> RMS at or below
/// <see cref="SilenceRmsDbfsThreshold"/> (−50 dBFS) counts as silence. Measured on the
/// dev box: a hardware-muted headset mic captured RMS ≈ −90 dBFS (peak ≈ −64 dBFS); a
/// quiet office with real room tone captured ≈ −35 dBFS. −50 dBFS sits safely between
/// the two: dead devices are flagged, live rooms are still transcribed (the STT/VAD then
/// decides honestly whether speech was present). Peak is NOT the criterion — a single
/// click in an otherwise dead capture would mask the silence.
/// </para>
/// <para>
/// <b>Defensive rule:</b> bytes that are not a canonical 16-bit PCM WAV are reported as
/// NOT silent (measurements NaN) — the sidecar stays the format authority (it answers a
/// clean 400 for undecodable input); this helper never CLAIMS silence about bytes it
/// could not parse. This covers hostile/chunk-walk shapes too: negative or beyond-EOF
/// chunk sizes and the int-overflow trap at ≥ int.MaxValue − 8 are all declined with
/// long arithmetic (M1, review 2026-12-25 — the pre-fix int math wrapped negative and
/// threw a raw 500). The capture paths (● record, ◎ bullseye pick, Talk) all produce
/// canonical WAVs via <see cref="Audio.WavWriter"/>, so the parse succeeds in practice.
/// </para>
/// </remarks>
public static class WavSilence
{
    /// <summary>RMS level (dBFS) at or below which a capture counts as silence.</summary>
    public const double SilenceRmsDbfsThreshold = -50.0;

    /// <summary>
    /// Analyzes one WAV buffer. <see cref="SilenceAnalysis.IsSilent"/> is true only for
    /// canonical PCM WAVs whose overall RMS is at/below the threshold (or that carry no
    /// samples at all — an empty capture is nothing to transcribe either).
    /// </summary>
    public static SilenceAnalysis Analyze(byte[] wav)
    {
        ArgumentNullException.ThrowIfNull(wav);

        if (!TryParsePcm16(wav, out var pcm, out var sampleCount))
            return new SilenceAnalysis(false, 0, double.NaN, double.NaN);

        if (sampleCount == 0)
            return new SilenceAnalysis(true, 0, double.NegativeInfinity, double.NegativeInfinity);

        // Running sums in double — no per-sample allocation (a 900 s recording is
        // 14.4 M samples; §8 keeps the voice path light).
        double sumSquares = 0;
        var maxAbs = 0d;
        var span = pcm.Span;
        for (var i = 0; i + 1 < span.Length; i += 2)
        {
            var sample = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(span[i..]);
            sumSquares += (double)sample * sample;
            var abs = Math.Abs((double)sample);
            if (abs > maxAbs)
                maxAbs = abs;
        }

        // M2 (review 2026-12-25): divide by the VALUES actually read (every int16 in
        // the payload), not by the frame count — the old denominator was off by the
        // channel count (+20·log10(√channels): +3.01 dB stereo), misreporting the
        // honesty log (the verdict direction stayed safe: overestimate → "not silent").
        // The payload is frame-aligned (TryParsePcm16 enforces it), so this is exact.
        var valuesRead = span.Length / 2;
        var rms = Math.Sqrt(sumSquares / valuesRead) / 32768.0;
        var rmsDbfs = rms > 0 ? 20 * Math.Log10(rms) : double.NegativeInfinity;
        var peakDbfs = maxAbs > 0 ? 20 * Math.Log10(maxAbs / 32768.0) : double.NegativeInfinity;

        return new SilenceAnalysis(
            rmsDbfs <= SilenceRmsDbfsThreshold, sampleCount, rmsDbfs, peakDbfs);
    }

    /// <summary>
    /// Canonical 44-byte-header PCM WAV (the <see cref="Audio.WavWriter"/> layout) →
    /// the PCM payload slice. Returns false for anything else (non-RIFF, non-"fmt "/PCM,
    /// non-16-bit, chunk walk overrun) — the caller then declines to judge silence.
    /// </summary>
    private static bool TryParsePcm16(byte[] wav, out ReadOnlyMemory<byte> pcm, out int sampleCount)
    {
        pcm = ReadOnlyMemory<byte>.Empty;
        sampleCount = 0;

        if (wav.Length < 44 ||
            wav[0] != (byte)'R' || wav[1] != (byte)'I' || wav[2] != (byte)'F' || wav[3] != (byte)'F' ||
            wav[8] != (byte)'W' || wav[9] != (byte)'A' || wav[10] != (byte)'V' || wav[11] != (byte)'E')
            return false;

        var i = 12;
        var channels = (short)0;
        var bitsPerSample = 0;
        var audioFormat = (short)0;
        var dataOffset = -1;
        var dataSize = -1;

        while (i + 8 <= wav.Length)
        {
            var chunkSize = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(i + 4, 4));
            if (chunkSize < 0)
                return false;
            // M1 (review 2026-12-25): LONG arithmetic — `i + 8 + chunkSize` wrapped
            // negative for chunkSize ≥ int.MaxValue − 8, which let hostile sizes pass
            // the guard and threw ArgumentOutOfRangeException on the next negative
            // index (a raw 500; reviewer-executed crash buffer: "data"@12 with
            // chunkSize = 0x7FFFFFFF). The same wrap applied to the increment below.
            long end = (long)i + 8 + chunkSize;
            if (end > wav.Length)
                return false; // hostile/truncated size field

            var id = wav.AsSpan(i, 4); // NIT (review): span — array range-indexing copies
            if (id.SequenceEqual("fmt "u8))
            {
                if (chunkSize < 16)
                    return false;
                // fmt data starts at i+8 (WavWriter layout): audioFormat @ i+8,
                // channels @ i+10, sampleRate @ i+12 (4 B), byteRate @ i+16,
                // blockAlign @ i+20, bitsPerSample @ i+22.
                audioFormat = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(i + 8, 2));
                channels = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(i + 10, 2));
                bitsPerSample = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(i + 22, 2));
            }
            else if (id.SequenceEqual("data"u8))
            {
                dataOffset = i + 8;
                dataSize = chunkSize;
            }

            long next = end + (chunkSize & 1); // word-aligned pad (may be absent at EOF)
            if (next > wav.Length)
                break;
            i = (int)next;
        }

        if (dataOffset < 0 || dataSize < 0 || audioFormat != 1 || bitsPerSample != 16 ||
            channels is < 1 or > 8)
            return false; // PCM 16-bit, sane channel count (1–8) — anything else: the sidecar decides

        // Truncated data chunk: judge what is actually present (a valid header with a
        // zero/short payload carries no samples — that IS silence, not a parse failure).
        var data = dataSize > wav.Length - dataOffset ? wav.Length - dataOffset : dataSize;
        // NIT-1 (review 2026-12-25): the payload must be frame-aligned — a ragged tail
        // (or a degenerate channel count that makes the math meaningless) means the
        // bytes are not a canonical PCM stream; decline to judge instead of answering
        // a bogus verdict (channels=300 over 4 bytes once judged "silent").
        if (data % (2 * channels) != 0)
            return false;
        pcm = wav.AsMemory(dataOffset, data);
        sampleCount = data / (2 * channels);
        return true;
    }
}

/// <summary>
/// Result of <see cref="WavSilence.Analyze"/>: whether the capture was silence, plus the
/// measurements for honest logging (<see cref="RmsDbfs"/>/<see cref="PeakDbfs"/> are
/// NaN when the bytes were not analysable).
/// </summary>
/// <param name="FrameCount">PCM frames in the payload (bytes ÷ 2 ÷ channels; 0 = none).
/// RMS is computed over the individual channel VALUES — see the M2 note in
/// <see cref="WavSilence.Analyze"/>.</param>
public sealed record SilenceAnalysis(
    bool IsSilent,
    int FrameCount,
    double RmsDbfs,
    double PeakDbfs);
