using NAudio.Wave;
using Xunit;
using Eva.Backend.Services.Audio;

namespace Eva.Tests;

/// <summary>
/// Unit tests for the Wave 2 continuous-playback PCM provider (Windows WASAPI
/// path). The provider is the part of <c>WasapiAudioPlayback.OpenStream</c> that
/// is testable on any OS (NAudio.Wave is cross-platform; only the WASAPI device
/// itself is Windows-only). It must ALWAYS return a full read (silence-padded)
/// so the output device never sees a short read / end-of-stream, and it must
/// drain enqueued PCM in FIFO order.
/// </summary>
public sealed class ContinuousPcmProviderTests
{
    private static ContinuousPcmProvider NewProvider() =>
        new(new WaveFormat(24000, 16, 1));

    private static byte[] Bytes(int count, byte seed = 0xAB)
    {
        var b = new byte[count];
        for (var i = 0; i < count; i++) b[i] = seed;
        return b;
    }

    [Fact]
    public void Read_WhenEmpty_ReturnsFullBufferOfSilence()
    {
        var provider = NewProvider();
        var buffer = new byte[1024];
        var read = provider.Read(buffer, 0, buffer.Length);

        Assert.Equal(1024, read);                       // never short — device stays alive
        Assert.All(buffer, b => Assert.Equal(0, b));    // silence-padded
        Assert.Equal(0, provider.BytesBuffered);
    }

    [Fact]
    public void Read_AfterEnqueue_ReturnsExactBytesInOrder()
    {
        var provider = NewProvider();
        var a = Bytes(100, 1);
        var b = Bytes(100, 2);
        provider.Enqueue(a);
        provider.Enqueue(b);
        Assert.Equal(200, provider.BytesBuffered);

        var buffer = new byte[200];
        var read = provider.Read(buffer, 0, buffer.Length);

        Assert.Equal(200, read);
        Assert.Equal(a, buffer.AsSpan(0, 100).ToArray());
        Assert.Equal(b, buffer.AsSpan(100, 100).ToArray());
        Assert.Equal(0, provider.BytesBuffered);        // fully drained
    }

    [Fact]
    public void Read_PartialConsumption_KeepsRemainderForNextRead()
    {
        var provider = NewProvider();
        var data = Bytes(300, 7);
        provider.Enqueue(data);
        Assert.Equal(300, provider.BytesBuffered);

        var first = new byte[100];
        provider.Read(first, 0, first.Length);
        Assert.Equal(200, provider.BytesBuffered);      // 100 consumed, 200 left

        var second = new byte[100];
        provider.Read(second, 0, second.Length);
        Assert.Equal(100, provider.BytesBuffered);      // 200 consumed, 100 left

        // the remainder comes out on the next read, in order
        var third = new byte[100];
        provider.Read(third, 0, third.Length);
        Assert.Equal(0, provider.BytesBuffered);

        Assert.Equal(data, first.Concat(second).Concat(third).ToArray());
    }

    [Fact]
    public void Read_LargerRequestThanBuffered_ReturnsDataThenSilence()
    {
        var provider = NewProvider();
        provider.Enqueue(Bytes(50, 9));

        var buffer = new byte[120];
        var read = provider.Read(buffer, 0, buffer.Length);

        Assert.Equal(120, read);                        // full read promised
        Assert.All(buffer.AsSpan(0, 50).ToArray(), b => Assert.Equal(9, b));
        Assert.All(buffer.AsSpan(50, 70).ToArray(), b => Assert.Equal(0, b)); // silence tail
    }

    [Fact]
    public void BytesBuffered_TracksEnqueuedMinusConsumed()
    {
        var provider = NewProvider();
        Assert.Equal(0, provider.BytesBuffered);
        provider.Enqueue(Bytes(64));
        Assert.Equal(64, provider.BytesBuffered);
        provider.Enqueue(Bytes(64));
        Assert.Equal(128, provider.BytesBuffered);
        provider.Read(new byte[64], 0, 64);
        Assert.Equal(64, provider.BytesBuffered);
    }

    [Fact]
    public void WaveFormat_IsPassthrough()
    {
        var format = new WaveFormat(24000, 16, 1);
        var provider = new ContinuousPcmProvider(format);
        Assert.Same(format, provider.WaveFormat);
        Assert.Equal(24000, provider.WaveFormat.SampleRate);
        Assert.Equal(16, provider.WaveFormat.BitsPerSample);
        Assert.Equal(1, provider.WaveFormat.Channels);
    }
}
