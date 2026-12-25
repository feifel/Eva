using System.Buffers.Binary;
using Eva.Backend.Services.Audio;
using Eva.Backend.Services.Voice;

namespace Eva.Tests;

/// <summary>
/// §6.5 honesty-upgrade unit tests (2026-12-25 live-test report): the pre-STT energy
/// analysis that separates "the CAPTURE was silence" (muted/unplugged mic, wrong default
/// device) from "the STT found no speech in audio that HAS energy". The threshold values
/// are the ones measured on the dev box: a hardware-muted headset captured RMS ≈ −90 dBFS,
/// a quiet office with room tone ≈ −35 dBFS.
/// </summary>
public sealed class WavSilenceTests
{
    // -- the silence side ----------------------------------------------------------------

    [Fact]
    public void DigitalSilence_IsSilent()
    {
        var wav = FakeSidecarStub.BuildToneWav(16000, 1.0, amplitude: 0.0); // all-zero samples
        var analysis = WavSilence.Analyze(wav);

        Assert.True(analysis.IsSilent);
        Assert.Equal(16000, analysis.FrameCount);
        Assert.True(double.IsNegativeInfinity(analysis.RmsDbfs)); // no energy at all
    }

    [Fact]
    public void MutedHeadsetLevel_IsSilent()
    {
        // The exact failure of the live report: the default source was a hardware-muted
        // headset — peak 20/32767 (−64 dBFS), RMS ≈ 1 (−90 dBFS). Far below the −50 dBFS
        // threshold → "captured silence", never "no speech detected".
        var wav = ConstantWav(1.0, value: 1);
        var analysis = WavSilence.Analyze(wav);

        Assert.True(analysis.IsSilent);
        Assert.Equal(16000, analysis.FrameCount);
        Assert.True(analysis.RmsDbfs <= WavSilence.SilenceRmsDbfsThreshold);
    }

    [Fact]
    public void JustBelowThreshold_IsSilent_JustAbove_IsNot()
    {
        // Constant samples: RMS == |value|/32768 exactly. −51 dBFS → 92; −49 dBFS → 117.
        var silent = WavSilence.Analyze(ConstantWav(0.5, value: 92));
        var audible = WavSilence.Analyze(ConstantWav(0.5, value: 117));

        Assert.True(silent.IsSilent);
        Assert.True(silent.RmsDbfs < WavSilence.SilenceRmsDbfsThreshold);
        Assert.False(audible.IsSilent);
        Assert.True(audible.RmsDbfs > WavSilence.SilenceRmsDbfsThreshold);
    }

    [Fact]
    public void ZeroSamplePayload_IsSilent()
    {
        // A valid canonical header with a zero-length data chunk: nothing was captured.
        var wav = WavWriter.BuildWav([], 16000, 1);
        var analysis = WavSilence.Analyze(wav);

        Assert.True(analysis.IsSilent);
        Assert.Equal(0, analysis.FrameCount);
    }

    // -- the audible side -----------------------------------------------------------------

    [Fact]
    public void QuietRoomTone_IsNotSilent()
    {
        // The measured quiet-office level (RMS ≈ −35 dBFS): real room tone must still be
        // transcribed — the STT/VAD then decides honestly whether speech was present.
        var wav = FakeSidecarStub.BuildToneWav(16000, 1.0, amplitude: 0.024);
        var analysis = WavSilence.Analyze(wav);

        Assert.False(analysis.IsSilent);
        Assert.InRange(analysis.RmsDbfs, -45.0, -25.0);
    }

    [Fact]
    public void NormalTone_IsNotSilent_MeasurementsAreReturned()
    {
        var wav = FakeSidecarStub.BuildToneWav(16000, 0.5, amplitude: 0.3);
        var analysis = WavSilence.Analyze(wav);

        Assert.False(analysis.IsSilent);
        Assert.Equal(8000, analysis.FrameCount);
        // 0.3-amplitude sine: RMS = 0.3/√2 ≈ 0.212 → ≈ −13.5 dBFS
        Assert.InRange(analysis.RmsDbfs, -16.0, -11.0);
        Assert.InRange(analysis.PeakDbfs, -12.0, -8.0); // peak 0.3 → ≈ −10.5 dBFS
    }

    [Fact]
    public void StereoPayload_IsJudgedOnAllChannels_RmsUsesTheValueDenominator()
    {
        // One silent channel + one loud channel: the mixdown has energy → not silence.
        var pcm = new byte[16000 * 2 * 2];
        for (var i = 0; i < pcm.Length; i += 4)
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i + 2, 2), 8000); // right loud, left silent
        var wav = WavWriter.BuildWav(pcm, 16000, 2);

        var analysis = WavSilence.Analyze(wav);

        Assert.False(analysis.IsSilent);
        Assert.Equal(16000, analysis.FrameCount); // frames, not samples-per-channel
        // M2 (review 2026-12-25): RMS divides by the VALUES read (16000), not the frame
        // count (8000). True level: mean of {0², 8000²} per frame → √(8000²/2)/32768
        // ≈ −15.26 dBFS. The pre-fix frame denominator reported −12.25 (+3.01 dB —
        // exactly 20·log10(√2)); the reviewer executed both.
        Assert.Equal(-15.26, analysis.RmsDbfs, 1);
    }

    // -- the defensive side ----------------------------------------------------------------

    [Fact]
    public void HeaderlessRawPcm_IsNotSilent_SidecarStaysTheFormatAuthority()
    {
        // The pre-fix Bullseye shape (raw PCM, no header): the helper must NOT claim
        // silence about bytes it cannot parse — the sidecar answers the format honestly
        // (400). (After the Pick re-header fix this shape never reaches the gate.)
        var raw = new byte[16000 * 2]; // 1 s of zeros, no RIFF header
        var analysis = WavSilence.Analyze(raw);

        Assert.False(analysis.IsSilent);
        Assert.True(double.IsNaN(analysis.RmsDbfs));
    }

    [Fact]
    public void Garbage_IsNotSilent()
    {
        var analysis = WavSilence.Analyze("this is not audio at all"u8.ToArray());
        Assert.False(analysis.IsSilent);
    }

    [Fact]
    public void FloatWav_IsNotSilent_NonPcmLeftToTheSidecar()
    {
        // IEEE-float WAV (audioFormat 3): outside the canonical 16-bit PCM path — the
        // sidecar's ffmpeg fallback handles it; we decline to judge silence.
        const int data = 16000 * 4; // 1 s of 32-bit float
        var wav = new byte[44 + data];
        void Ascii(int off, string s) =>
            System.Text.Encoding.ASCII.GetBytes(s).CopyTo(wav.AsSpan(off, s.Length));
        void LE16(int off, ushort v) =>
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(off, 2), v);
        void LE32(int off, uint v) =>
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(off, 4), v);

        Ascii(0, "RIFF");
        LE32(4, (uint)(36 + data));
        Ascii(8, "WAVE");
        Ascii(12, "fmt ");
        LE32(16, 16);
        LE16(20, 3);                   // audioFormat = IEEE float
        LE16(22, 1);                   // channels
        LE32(24, 16000);               // sample rate
        LE32(28, (uint)(16000 * 4));   // byte rate
        LE16(32, 4);                   // block align
        LE16(34, 32);                  // bits per sample
        Ascii(36, "data");
        LE32(40, (uint)data);          // payload: zeros (already zeroed)

        var analysis = WavSilence.Analyze(wav);

        Assert.False(analysis.IsSilent);
        Assert.True(double.IsNaN(analysis.RmsDbfs));
    }

    /// <summary>
    /// M1 (MAJOR, review 2026-12-25): the reviewer-executed crash buffer — a 64-byte
    /// "RIFF…WAVE" with a "data" chunk at offset 12 whose size is 0x7FFFFFFF. The
    /// pre-fix INT guard (`i + 8 + chunkSize > wav.Length`) wrapped negative, passed,
    /// and the negative chunk-walk index threw ArgumentOutOfRangeException (raw 500 —
    /// no global exception handler). The fixed LONG arithmetic must decline it cleanly:
    /// not silent, NaN measurements, never throws.
    /// </summary>
    [Fact]
    public void HostileChunkSize_ReviewerCrashBuffer_DeclinesNeverThrows()
    {
        var wav = RiffStub();
        Ascii(wav, 12, "data");
        LE32(wav, 16, unchecked((int)0x7FFFFFFF)); // the exact hostile size

        var analysis = WavSilence.Analyze(wav);

        Assert.False(analysis.IsSilent);
        Assert.True(double.IsNaN(analysis.RmsDbfs));
    }

    [Fact]
    public void HostileChunkSize_IntOverflowBoundary_AllDeclined()
    {
        // The reviewer's boundary pair: 2147483627 was already handled pre-fix,
        // 2147483628+ threw. Both must be declined now (plus the "fmt " id variant —
        // the same walk crashes before the id is even inspected).
        foreach (var size in new[] { 2147483627, 2147483628, 0x7FFFFFFE })
        {
            var wav = RiffStub();
            Ascii(wav, 12, "data");
            LE32(wav, 16, size);
            var analysis = WavSilence.Analyze(wav);
            Assert.False(analysis.IsSilent);
        }

        var fmt = RiffStub();
        Ascii(fmt, 12, "fmt ");
        LE32(fmt, 16, unchecked((int)0x7FFFFFFF));
        Assert.False(WavSilence.Analyze(fmt).IsSilent);
    }

    [Fact]
    public void MalformedChunkSizes_NegativeBeyondEofOversized_AllDeclined()
    {
        // The test gap that hid M1: malformed size fields other than the overflow one.
        var negative = RiffStub();
        Ascii(negative, 12, "data");
        LE32(negative, 16, unchecked((int)0xFFFFFFFF)); // −1
        Assert.False(WavSilence.Analyze(negative).IsSilent);

        var beyondEof = RiffStub();
        Ascii(beyondEof, 12, "data");
        LE32(beyondEof, 16, 1000); // claims far more than the 64-byte buffer holds
        Assert.False(WavSilence.Analyze(beyondEof).IsSilent);

        var oversized = RiffStub();
        Ascii(oversized, 12, "data");
        LE32(oversized, 16, int.MaxValue);
        Assert.False(WavSilence.Analyze(oversized).IsSilent);
    }

    [Fact]
    public void DegenerateChannelCount_IsNotSilent_NeverABogusVerdict()
    {
        // NIT-1 (review 2026-12-25): channels=300 over a 4-byte payload once computed
        // sampleCount = 4/600 = 0 → "silent". A degenerate/meaningless channel count
        // (or a ragged, non-frame-aligned tail) must be declined instead.
        var bogus = WavWriter.BuildWav(new byte[4], 16000, 300);
        Assert.False(WavSilence.Analyze(bogus).IsSilent);

        var ragged = WavWriter.BuildWav(new byte[5], 16000, 1); // odd tail — not frame-aligned
        Assert.False(WavSilence.Analyze(ragged).IsSilent);
    }

    [Fact]
    public void NullWav_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => WavSilence.Analyze(null!));
    }

    // -- helpers ---------------------------------------------------------------------------

    /// <summary>A 64-byte "RIFF…WAVE" stub with a zeroed tail — the M1 crash shape
    /// (the first chunk after the header sits at offset 12).</summary>
    private static byte[] RiffStub()
    {
        var wav = new byte[64];
        Ascii(wav, 0, "RIFF");
        LE32(wav, 4, 36);
        Ascii(wav, 8, "WAVE");
        return wav;
    }

    private static void Ascii(byte[] wav, int offset, string s) =>
        System.Text.Encoding.ASCII.GetBytes(s).CopyTo(wav.AsSpan(offset, s.Length));

    private static void LE32(byte[] wav, int offset, int value) =>
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(offset, 4), value);

    /// <summary>Canonical 16-bit mono WAV filled with one constant sample value.</summary>
    private static byte[] ConstantWav(double seconds, int value, int sampleRateHz = 16000)
    {
        var pcm = new byte[(int)(sampleRateHz * seconds) * 2];
        for (var i = 0; i < pcm.Length; i += 2)
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i), (short)value);
        return WavWriter.BuildWav(pcm, sampleRateHz, 1);
    }
}
