namespace Eva.Backend.Services.Audio;

/// <summary>
/// Minimal 44-byte RIFF/WAVE header builder for PCM 16-bit audio. Audio is RAM-only by
/// contract (§6.1/§9) — headers are assembled in memory and never written to disk by
/// the capture path.
///
/// Canonical layout (offset: field):
///   0 "RIFF" · 4 chunk size (36+data) · 8 "WAVE" · 12 "fmt " · 16 fmt size (16) ·
///   20 audio format (1=PCM) · 22 channels · 24 sample rate · 28 byte rate ·
///   32 block align · 34 bits per sample · 36 "data" · 40 data length.
/// </summary>
public static class WavWriter
{
    /// <summary>Size of the canonical PCM WAV header this writer emits.</summary>
    public const int HeaderSize = 44;

    /// <summary>Bytes per sample — PCM 16-bit.</summary>
    public const int BytesPerSample = 2;

    /// <summary>Builds the 44-byte PCM WAV header for <paramref name="dataLength"/> bytes of audio.</summary>
    public static byte[] BuildHeader(int sampleRateHz, int channels, int dataLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRateHz);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        ArgumentOutOfRangeException.ThrowIfNegative(dataLength);

        var blockAlign = checked(channels * BytesPerSample);
        var byteRate = checked(sampleRateHz * blockAlign);
        var riffLength = checked(HeaderSize - 8 + dataLength);

        var header = new byte[HeaderSize];
        WriteAscii(header, 0, "RIFF");
        WriteLittleEndian(header, 4, riffLength);
        WriteAscii(header, 8, "WAVE");
        WriteAscii(header, 12, "fmt ");
        WriteLittleEndian(header, 16, 16);   // fmt chunk size
        WriteLittleEndian(header, 20, 1);    // audioFormat = PCM
        WriteLittleEndianShort(header, 22, (short)channels);
        WriteLittleEndian(header, 24, sampleRateHz);
        WriteLittleEndian(header, 28, byteRate);
        WriteLittleEndianShort(header, 32, (short)blockAlign);
        WriteLittleEndianShort(header, 34, (short)(BytesPerSample * 8)); // bits per sample
        WriteAscii(header, 36, "data");
        WriteLittleEndian(header, 40, dataLength);
        return header;
    }

    /// <summary>Builds a complete WAV (header + PCM data) in one RAM buffer.</summary>
    public static byte[] BuildWav(byte[] pcmData, int sampleRateHz, int channels)
    {
        ArgumentNullException.ThrowIfNull(pcmData);
        var wav = new byte[HeaderSize + pcmData.Length];
        BuildHeader(sampleRateHz, channels, pcmData.Length).CopyTo(wav, 0);
        pcmData.CopyTo(wav, HeaderSize);
        return wav;
    }

    private static void WriteAscii(byte[] buffer, int offset, string value) =>
        System.Text.Encoding.ASCII.GetBytes(value).CopyTo(buffer, offset);

    private static void WriteLittleEndian(byte[] buffer, int offset, int value) =>
        BitConverter.TryWriteBytes(buffer.AsSpan(offset, 4), value);

    private static void WriteLittleEndianShort(byte[] buffer, int offset, short value) =>
        BitConverter.TryWriteBytes(buffer.AsSpan(offset, 2), value);
}
