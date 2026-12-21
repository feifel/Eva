using Eva.Backend.Abstractions;
using Eva.Backend.Services.Audio;

namespace Eva.Tests;

/// <summary>
/// Audio contracts without hardware (§6.2/§6.5/§7): the RAM-only WAV writer and the
/// <see cref="FakeAudioCaptureProvider"/> test double (§13 MockProvider discipline —
/// tests/E2E must run without a physical microphone).
/// </summary>
public sealed class WavWriterAndFakeProviderTests
{
    // -- WavWriter --------------------------------------------------------------------------

    [Fact]
    public void BuildHeader_ProducesCanonical44ByteRiffFor16kMono()
    {
        var header = WavWriter.BuildHeader(16_000, 1, 64_000);

        Assert.Equal(WavWriter.HeaderSize, header.Length);
        Assert.Equal("RIFF", Encoding16(header, 0, 4));
        Assert.Equal(36 + 64_000, ReadInt32(header, 4));  // chunk size = 36 + data
        Assert.Equal("WAVE", Encoding16(header, 8, 4));
        Assert.Equal("fmt ", Encoding16(header, 12, 4));
        Assert.Equal(16, ReadInt32(header, 16));          // fmt chunk size
        Assert.Equal(1, ReadInt16(header, 20));           // audioFormat = PCM (16-bit field —
                                                          // ReadInt32 here would span channels too)
        Assert.Equal(1, ReadInt16(header, 22));           // channels
        Assert.Equal(16_000, ReadInt32(header, 24));      // sample rate
        Assert.Equal(32_000, ReadInt32(header, 28));      // byte rate = rate*align
        Assert.Equal(2, ReadInt16(header, 32));           // block align = ch*2
        Assert.Equal(16, ReadInt16(header, 34));          // bits per sample
        Assert.Equal("data", Encoding16(header, 36, 4));
        Assert.Equal(64_000, ReadInt32(header, 40));      // data length
    }

    [Fact]
    public void BuildHeader_CustomRateAndChannels()
    {
        var header = WavWriter.BuildHeader(44_100, 2, 1_000);

        Assert.Equal(2, ReadInt16(header, 22));
        Assert.Equal(44_100, ReadInt32(header, 24));
        Assert.Equal(176_400, ReadInt32(header, 28)); // 44100 * 2ch * 2B
        Assert.Equal(4, ReadInt16(header, 32));
        Assert.Equal(16, ReadInt16(header, 34));
    }

    [Fact]
    public void BuildHeader_RejectsInvalidArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => WavWriter.BuildHeader(0, 1, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => WavWriter.BuildHeader(16_000, 0, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => WavWriter.BuildHeader(16_000, 1, -1));
    }

    [Fact]
    public void BuildWav_PrependsHeader_KeepsPcmIntact()
    {
        var pcm = new byte[1_000];
        for (var i = 0; i < pcm.Length; i++) pcm[i] = (byte)(i % 251);

        var wav = WavWriter.BuildWav(pcm, 16_000, 1);

        Assert.Equal(WavWriter.HeaderSize + pcm.Length, wav.Length);
        Assert.Equal("RIFF", Encoding16(wav, 0, 4));
        Assert.Equal(pcm.Length, ReadInt32(wav, 40));
        Assert.Equal(pcm, wav[WavWriter.HeaderSize..]);
    }

    // -- FakeAudioCaptureProvider (IMicrophoneCapture surface) --------------------------------

    [Fact]
    public async Task Record_ProducesValid16kMono16BitWav_WithNonZeroSamples()
    {
        await using var capture = new FakeAudioCaptureProvider();

        await capture.StartAsync();
        Assert.True(capture.IsRecording);
        Assert.True(capture.Elapsed > TimeSpan.Zero);
        Assert.True(capture.PeakLevel > 0f); // level indicator while "recording"

        var result = await capture.StopAsync();

        Assert.False(capture.IsRecording);
        Assert.Equal(16_000, result.SampleRateHz); // §6.5: 16 kHz mono is the STT norm
        Assert.Equal(1, result.Channels);
        Assert.Equal(WavWriter.HeaderSize + 16_000 * 2 * 2, result.Wav.Length); // 2 s synthetic
        Assert.InRange(result.Duration.TotalSeconds, 1.5, 2.5);

        var header = WavWriter.BuildHeader(16_000, 1, result.Wav.Length - WavWriter.HeaderSize);
        Assert.Equal(header, result.Wav[..WavWriter.HeaderSize]); // canonical 44-byte RIFF

        // 440 Hz sine — must not be silent.
        var samples = new int[(result.Wav.Length - WavWriter.HeaderSize) / 2];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = BitConverter.ToInt16(result.Wav, WavWriter.HeaderSize + i * 2);
        Assert.Contains(samples, s => s != 0);
        Assert.True(samples.Count(s => s != 0) > samples.Length / 2);
    }

    [Fact]
    public async Task Record_DoubleStart_Throws_SecondStop_ReturnsCachedResult()
    {
        await using var capture = new FakeAudioCaptureProvider();

        // A fresh provider never recorded → Stop has nothing to hand back and throws.
        await Assert.ThrowsAsync<InvalidOperationException>(() => capture.StopAsync());

        await capture.StartAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => capture.StartAsync()); // double Start

        var first = await capture.StopAsync();
        Assert.False(capture.IsRecording);

        // Stop-after-stop is idempotent by design (§ IMicrophoneCapture: "idempotent") —
        // the fake caches the last result, so a second Stop (e.g. a double Talk click)
        // hands back the very same buffer instead of throwing.
        var second = await capture.StopAsync();
        Assert.Same(first, second);
    }

    [Fact]
    public async Task Record_CustomFormat_HonoursOptions()
    {
        await using var capture = new FakeAudioCaptureProvider();

        await capture.StartAsync(new MicrophoneCaptureOptions { SampleRateHz = 44_100, Channels = 2 });
        var result = await capture.StopAsync();

        Assert.Equal(44_100, result.SampleRateHz);
        Assert.Equal(2, result.Channels);
        Assert.Equal(2, ReadInt16(result.Wav, 22));
        Assert.Equal(44_100, ReadInt32(result.Wav, 24));
    }

    // -- FakeAudioCaptureProvider (§7 streaming surface) ----------------------------------------

    [Fact]
    public async Task StreamCaptureMicrophoneAsync_YieldsChunks_ThenFinalizes()
    {
        await using var capture = new FakeAudioCaptureProvider(syntheticDuration: TimeSpan.FromSeconds(1));
        var chunks = new List<AudioChunk>();

        await foreach (var chunk in capture.CaptureMicrophoneAsync())
            chunks.Add(chunk);

        Assert.NotEmpty(chunks); // streaming channel yields chunks
        var total = chunks.Sum(c => c.Data.Length);
        Assert.Equal(16_000 * 2, total); // 1 s of 16 kHz mono 16-bit
        Assert.All(chunks, c => Assert.Contains("rate=16000", c.Format));
        Assert.False(capture.IsRecording); // finalized after the stream ends
    }

    [Fact]
    public async Task CaptureSystemAudioAsync_NotImplementedOnLinux()
    {
        await using var capture = new FakeAudioCaptureProvider();
        Assert.Throws<NotSupportedException>(() =>
        {
            // The throw happens at enumeration start (synchronous method surface).
            var _ = capture.CaptureSystemAudioAsync();
        });
    }

    // -- helpers ---------------------------------------------------------------------------------

    private static string Encoding16(byte[] data, int offset, int length) =>
        System.Text.Encoding.ASCII.GetString(data, offset, length);

    private static int ReadInt32(byte[] data, int offset) => BitConverter.ToInt32(data, offset);
    private static short ReadInt16(byte[] data, int offset) => BitConverter.ToInt16(data, offset);
}
