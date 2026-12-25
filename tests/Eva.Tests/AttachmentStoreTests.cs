using System.Text;
using Eva.Backend.Api;
using System.Text.Json;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Attachments;
using Eva.Backend.Services.Audio;
using Eva.Backend.Services.Capture;
using Eva.Backend.Services.State;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Tests;

/// <summary>
/// Wave 2a unit level (§5.2/§5.4): the RAM-only attachment store (caps + FIFO eviction +
/// SSE vocabulary), the bullseye rings (aging/cap/pick), the mic-owner arbiter, the E2E
/// fixture seam and the options binding/validation.
/// </summary>
public sealed class AttachmentStoreTests
{
    private static AttachmentOptions Options(int maxItems = 20, int maxTotalMb = 100, int maxTextKb = 256) =>
        new() { MaxItems = maxItems, MaxTotalMb = maxTotalMb, MaxTextKb = maxTextKb };

    // -- store: metadata + caps ----------------------------------------------------------

    [Fact]
    public void Add_ListsMetadataOnly_OldestFirst()
    {
        var tick = 0;
        var store = new AttachmentStore(Options(), clock: () => DateTimeOffset.UtcNow.AddTicks(tick++));

        var a = store.Add(AttachmentKind.Text, Encoding.UTF8.GetBytes("first"), AttachmentSource.Clipboard);
        var b = store.Add(AttachmentKind.Image, new byte[] { 1, 2, 3 }, AttachmentSource.Screenshot);

        Assert.Equal([a.Id, b.Id], store.List().Select(i => i.Id));
        Assert.Equal(3, b.SizeBytes);
        Assert.NotEqual(a.Id, b.Id);

        // the API DTO mapping is string-based (§5.2 contract stability)
        Assert.Equal("audio", AttachmentWire.Kind(AttachmentKind.Audio));
        Assert.Equal("image", AttachmentWire.Kind(AttachmentKind.Image));
        Assert.Equal("text", AttachmentWire.Kind(AttachmentKind.Text));
        Assert.Equal("record", AttachmentWire.Source(AttachmentSource.Record));
        Assert.Equal("screenshot", AttachmentWire.Source(AttachmentSource.Screenshot));
        Assert.Equal("clipboard", AttachmentWire.Source(AttachmentSource.Clipboard));
        Assert.Equal("cache-pick", AttachmentWire.Source(AttachmentSource.CachePick));
    }

    [Fact]
    public void Add_EvictsOldestFirst_WhenTheItemCapIsExceeded()
    {
        var store = new AttachmentStore(Options(maxItems: 3));
        var ids = Enumerable.Range(0, 5)
            .Select(i => store.Add(AttachmentKind.Text, [(byte)i], AttachmentSource.Clipboard))
            .Select(i => i.Id)
            .ToList();

        Assert.Equal(3, store.Count);
        Assert.Equal(ids[^3..], store.List().Select(i => i.Id)); // the three newest survive
        Assert.False(store.Contains(ids[0]));
        Assert.False(store.Contains(ids[1]));
    }

    [Fact]
    public void Add_EvictsOldestFirst_WhenTheTotalBytesCapIsExceeded()
    {
        var store = new AttachmentStore(Options(maxItems: 100, maxTotalMb: 1)); // 1 MB cap
        var big = new byte[600 * 1024];
        Array.Fill(big, (byte)7);

        var first = store.Add(AttachmentKind.Audio, big, AttachmentSource.Record);
        Assert.Equal(600 * 1024, store.TotalBytes);

        var second = store.Add(AttachmentKind.Audio, big, AttachmentSource.Record);
        // 1.2 MB > 1 MB cap → the oldest (first) is evicted until the cap holds
        Assert.False(store.Contains(first.Id));
        Assert.True(store.Contains(second.Id));
        Assert.Equal(600 * 1024, store.TotalBytes);
    }

    [Fact]
    public void Add_KeepsASingleOversizedItem_ProducersBoundTheirSizes()
    {
        // A new item that ALONE exceeds the total cap is kept (the producers bound their
        // sizes: record ≤ cap × 32 KB/s, image ≤ 1024 px, text ≤ maxTextKb) — rejecting a
        // just-captured item would be worse UX than holding it.
        var store = new AttachmentStore(Options(maxTotalMb: 1));
        var huge = new byte[2 * 1024 * 1024];
        var item = store.Add(AttachmentKind.Image, huge, AttachmentSource.Screenshot);

        Assert.True(store.Contains(item.Id));
        Assert.Equal(2 * 1024 * 1024, store.TotalBytes);
    }

    [Fact]
    public void Remove_And_Clear_Report_ThroughTheEvents()
    {
        var hub = new EvaEventHub();
        var channel = hub.Subscribe();
        var store = new AttachmentStore(Options(), hub);

        var a = store.Add(AttachmentKind.Text, Encoding.UTF8.GetBytes("x"), AttachmentSource.Clipboard);
        var b = store.Add(AttachmentKind.Text, Encoding.UTF8.GetBytes("y"), AttachmentSource.Clipboard);
        Assert.True(store.Remove(a.Id));
        Assert.False(store.Remove(a.Id)); // second remove is a no-op
        Assert.Equal(1, store.Clear()); // only b is left after the remove — cleared reports exactly what it dropped
        Assert.Equal(0, store.Count);

        hub.Shutdown(); // completes the channel so the reader drains
        var frames = new List<JsonElement>();
        while (channel.Reader.TryRead(out var frame))
            frames.Add(JsonDocument.Parse(frame).RootElement);

        var actions = frames.Select(f => f.GetProperty("payload").GetProperty("action").GetString()).ToList();
        Assert.Equal(["added", "added", "removed", "cleared"], actions);

        var added = frames[0].GetProperty("payload").GetProperty("item");
        Assert.Equal(a.Id, added.GetProperty("id").GetString());
        Assert.Equal("text", added.GetProperty("kind").GetString());
        Assert.Equal("clipboard", added.GetProperty("source").GetString());
        Assert.Equal(1, added.GetProperty("sizeBytes").GetInt32());
        Assert.Equal(1, frames[^1].GetProperty("payload").GetProperty("count").GetInt32());
    }

    [Fact]
    public void TryGetData_ServesTheInProcessConsumptionSeam()
    {
        var store = new AttachmentStore(Options());
        var payload = Encoding.UTF8.GetBytes("hello wave 3");
        var item = store.Add(AttachmentKind.Text, payload, AttachmentSource.Clipboard);

        Assert.True(store.TryGetData(item.Id, out var data));
        Assert.Same(payload, data); // shared, never copied — the store IS the RAM home
        Assert.False(store.TryGetData("missing", out _));
    }

    // -- bullseye audio ring ----------------------------------------------------------------

    [Fact]
    public void PcmRing_DropsTheOldestSamples_WhenTheCapacityIsFull()
    {
        var ring = new PcmRing(TimeSpan.FromSeconds(2), sampleRateHz: 16_000, channels: 1);
        var t0 = DateTimeOffset.UtcNow;

        // 5 s of audio into a 2 s ring — only the newest ~2 s survive.
        for (var second = 0; second < 5; second++)
            ring.Add(new byte[32_000], t0.AddSeconds(second));

        var snapshot = ring.Snapshot();
        Assert.True(snapshot.HasData);
        Assert.InRange(snapshot.DurationSeconds, 1.9, 2.1);
        Assert.True(snapshot.Data.Length <= 64_000);
        // the oldest RETAINED sample is no older than ~2 s before "now" (aging is exact)
        Assert.InRange((t0.AddSeconds(5) - snapshot.OldestAt).TotalSeconds, 2.0, 3.2);
    }

    [Fact]
    public void PcmRing_EmptyRing_SnapshotsEmpty()
    {
        var ring = new PcmRing(TimeSpan.FromMinutes(10), 16_000, 1);
        Assert.False(ring.HasData);
        Assert.Equal(0, ring.Bytes);
        Assert.False(ring.Snapshot().HasData);

        ring.Add(ReadOnlyMemory<byte>.Empty, DateTimeOffset.UtcNow); // empty chunks are ignored
        Assert.False(ring.HasData);
    }

    [Fact]
    public void PcmRing_SnapshotIsOneContiguousBuffer_InArrivalOrder()
    {
        var ring = new PcmRing(TimeSpan.FromMinutes(1), 16_000, 1);
        var t0 = DateTimeOffset.UtcNow;
        ring.Add(new byte[] { 1, 2, 3 }, t0);
        ring.Add(new byte[] { 4, 5 }, t0.AddMilliseconds(10));
        ring.Add(new byte[] { 6 }, t0.AddMilliseconds(20));

        var snapshot = ring.Snapshot();
        Assert.Equal([1, 2, 3, 4, 5, 6], snapshot.Data);
    }

    [Fact]
    public void ScreenshotRing_CapsAtMax_OldestDropped_AndPicksShareBytes()
    {
        var ring = new ScreenshotRing(max: 3);
        var t0 = DateTimeOffset.UtcNow;
        var ids = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            var id = Guid.NewGuid().ToString("N");
            ids.Add(id);
            ring.Push(id, [(byte)i], t0.AddSeconds(i));
        }

        Assert.Equal(3, ring.Count);
        var snapshot = ring.Snapshot();
        Assert.Equal(ids[^3..], snapshot.Select(s => s.Id)); // the three newest survive
        Assert.False(ring.TryFind(ids[0], out _));
        Assert.True(ring.TryFind(ids[^1], out var newest));
        Assert.Single(newest.Png);
        Assert.Equal(t0.AddSeconds(5), newest.CreatedAt);
    }

    // -- mic-owner arbitration --------------------------------------------------------------

    [Fact]
    public void MicOwnerArbiter_RecordAndBullseye_AreMutuallyExclusive()
    {
        var arbiter = new MicOwnerArbiter();
        Assert.True(arbiter.TryBeginRecording());
        Assert.False(arbiter.TryBeginBullseye()); // record holds the mic
        Assert.False(arbiter.TryBeginRecording());
        arbiter.EndRecording();

        Assert.True(arbiter.TryBeginBullseye());
        Assert.False(arbiter.TryBeginRecording()); // bullseye holds the mic
        Assert.False(arbiter.TryBeginBullseye());
        arbiter.EndBullseye();

        Assert.True(arbiter.TryBeginRecording());
        Assert.True(arbiter.RecordingActive);
        Assert.False(arbiter.BullseyeActive);
    }

    // -- E2E fixture seam (§13, attachments:e2e) ----------------------------------------------

    [Fact]
    public async Task E2eAudio_RecordStartStop_ProducesAWav_RideTheProductionSurfaces()
    {
        var provider = new E2eAudioCaptureProvider(fixtureWavPath: null, NullLogger.Instance);

        await provider.StartAsync(new MicrophoneCaptureOptions { SampleRateHz = 16_000, Channels = 1 });
        Assert.True(provider.IsRecording);
        // N5 (Wave 2b): the provider-boundary conflict is the SPECIFIC exception type
        // (MicrophoneConflictException : InvalidOperationException) — the arbiter and the
        // UI map on it; assert the exact contract, not just the base type.
        await Assert.ThrowsAsync<MicrophoneConflictException>(() => provider.StartAsync());

        var result = await provider.StopAsync();
        Assert.False(provider.IsRecording);
        Assert.Equal(16_000, result.SampleRateHz);
        Assert.Equal(1, result.Channels);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(result.Wav, 0, 4));
        Assert.True(result.Wav.Length > WavWriter.HeaderSize); // synthetic 2 s tone + header
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.StopAsync());
    }

    [Fact]
    public async Task E2eAudio_StreamsFixtureChunks_RepeatingUntilCancelled()
    {
        var path = Path.Combine(Path.GetTempPath(), $"eva-e2e-fixture-{Guid.NewGuid():N}.wav");
        try
        {
            // 0.5 s of 16 kHz mono → 16 000 samples × 2 bytes = 32 000 PCM bytes + 44 header
            var pcm = new byte[32_000];
            File.WriteAllBytes(path, WavWriter.BuildWav(pcm, 16_000, 1));

            var provider = new E2eAudioCaptureProvider(path, NullLogger.Instance);
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
            var chunks = 0;
            long bytes = 0;
            await foreach (var chunk in provider.CaptureMicrophoneAsync(cts.Token))
            {
                chunks++;
                bytes += chunk.Data.Length;
                Assert.Contains("rate=16000", chunk.Format);
            }

            Assert.True(chunks >= 2, $"expected repeated 1 s slices, got {chunks}");
            Assert.True(bytes >= 32_000);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task E2eAudio_UnreadableFixture_FallsBackToASyntheticTone()
    {
        var provider = new E2eAudioCaptureProvider("/nonexistent/fixture.wav", NullLogger.Instance);
        await provider.StartAsync();
        var result = await provider.StopAsync();

        Assert.Equal("RIFF", Encoding.ASCII.GetString(result.Wav, 0, 4));
        Assert.True(result.Wav.Length > WavWriter.HeaderSize);
    }

    [Fact]
    public void MediaSeam_E2EOff_WrapsTheDiProviders_E2EOn_SwapsInFixtures()
    {
        var diMic = new FakeAudioCaptureProvider();
        var diScreen = new SyntheticScreenCaptureProvider();
        var config = new ConfigurationBuilder().Build();

        var production = AttachmentMediaSeam.Create(
            AttachmentOptions.Bind(config), diMic, diMic, diScreen, NullLogger.Instance);
        Assert.False(production.E2E);
        Assert.Same(diMic, production.Mic);
        Assert.Same(diMic, production.Recorder);
        Assert.Same(diScreen, production.Screen);

        var e2eConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["attachments:e2e:enabled"] = "true",
            })
            .Build();
        var e2e = AttachmentMediaSeam.Create(
            AttachmentOptions.Bind(e2eConfig), diMic, diMic, diScreen, NullLogger.Instance);
        Assert.True(e2e.E2E);
        Assert.IsType<E2eAudioCaptureProvider>(e2e.Mic);
        Assert.IsType<E2eAudioCaptureProvider>(e2e.Recorder);
        Assert.IsType<SyntheticScreenCaptureProvider>(e2e.Screen);
    }

    // -- options binding + validation -----------------------------------------------------------

    [Theory]
    [InlineData(null, 20)]
    [InlineData("5", 5)]
    [InlineData("0", 1)]      // clamped up
    [InlineData("99999", 1000)] // clamped down
    [InlineData("not-a-number", 20)] // invalid → default
    public void Bind_MaxItems_Clamps(string? value, int expected)
    {
        var config = BuildConfig("attachments:maxItems", value);
        Assert.Equal(expected, AttachmentOptions.Bind(config).MaxItems);
    }

    [Theory]
    [InlineData(null, 900)]
    [InlineData("30", 30)]
    [InlineData("1", 5)]   // clamped up
    public void Bind_RecordMaxSeconds_Clamps(string? value, int expected)
    {
        var config = BuildConfig("recordings:maxSeconds", value);
        Assert.Equal(expected, AttachmentOptions.Bind(config).RecordMaxSeconds);
    }

    [Theory]
    [InlineData(null, 10)]
    [InlineData("0", 1)]
    [InlineData("500", 120)]
    public void Bind_BullseyeRing_Clamps(string? value, int expected)
    {
        var config = BuildConfig("bullseye:audioRingMinutes", value);
        Assert.Equal(expected, AttachmentOptions.Bind(config).BullseyeAudioRingMinutes);
    }

    [Fact]
    public void Bind_Defaults_MatchTheDocumentedSpec()
    {
        var options = AttachmentOptions.Bind(new ConfigurationBuilder().Build());
        Assert.Equal(20, options.MaxItems);
        Assert.Equal(100, options.MaxTotalMb);
        Assert.Equal(256, options.MaxTextKb);
        Assert.Equal(900, options.RecordMaxSeconds);
        Assert.Equal(10, options.BullseyeAudioRingMinutes);
        Assert.Equal(10, options.BullseyeScreenshotSeconds);
        Assert.Equal(80, options.BullseyeMaxScreenshots);
        Assert.False(options.E2E.Enabled); // §13: default OFF
        Assert.Equal(100L * 1024 * 1024, options.MaxTotalBytes);
        Assert.Equal(256 * 1024, options.MaxTextBytes);
    }

    [Fact]
    public void Bind_E2EGate_OnlyArmsWhenEnabled()
    {
        var off = AttachmentOptions.Bind(new ConfigurationBuilder().Build());
        Assert.False(off.E2E.Enabled);

        var on = AttachmentOptions.Bind(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["attachments:e2e:enabled"] = "true",
                ["attachments:e2e:fixtureWavPath"] = "/tmp/x.wav",
            })
            .Build());
        Assert.True(on.E2E.Enabled);
        Assert.Equal("/tmp/x.wav", on.E2E.FixtureWavPath);
    }

    private static IConfiguration BuildConfig(string key, string? value) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(value is null ? [] : new Dictionary<string, string?> { [key] = value })
            .Build();
}
