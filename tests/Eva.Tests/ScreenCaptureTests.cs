using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Capture;
using Eva.Backend.Services.Capture.Windows;
using Eva.Backend.Services.Vision;
using Eva.Backend.Services.Worklog;
using Eva.Shell.ViewModels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace Eva.Tests;

/// <summary>Phase 8a: capture pixel work, RAM attachments, idle gate and the stage-1 worklog path.</summary>
public sealed class ScreenCaptureTests
{
    private static RawFrame Solid(int width, int height, byte value, int x = 0, int y = 0)
    {
        var pixels = new byte[width * height * 4];
        Array.Fill(pixels, value);
        return new RawFrame(pixels, width, height, x, y);
    }

    private static byte Blue(RawFrame frame, int x, int y) => frame.Bgra[(y * frame.Width + x) * 4];

    [Fact]
    public void Compose_PlacesMonitorsByPosition_IncludingNegativeOrigins()
    {
        var composed = CaptureImage.Compose([Solid(4, 2, 10), Solid(2, 3, 20, x: -2, y: -1)]);

        Assert.Equal((6, 3, -2, -1), (composed.Width, composed.Height, composed.X, composed.Y));
        Assert.Equal(20, Blue(composed, 0, 0));
        Assert.Equal(10, Blue(composed, 2, 1));
        Assert.Equal(0, Blue(composed, 5, 0)); // gap stays black
    }

    [Fact]
    public void Crop_ClampsToTheFrame_AndRejectsOutsideRegions()
    {
        var frame = CaptureImage.Compose([Solid(4, 4, 10), Solid(4, 4, 20, x: 4)]);

        var crop = CaptureImage.Crop(frame, new EvaRectangle(3, 1, 100, 2));

        Assert.Equal((5, 2, 3, 1), (crop.Width, crop.Height, crop.X, crop.Y));
        Assert.Equal(10, Blue(crop, 0, 0));
        Assert.Equal(20, Blue(crop, 1, 0));
        Assert.Throws<RegionOutsideScreenException>(() => CaptureImage.Crop(frame, new EvaRectangle(50, 50, 5, 5)));
    }

    [Fact]
    public void Region_NormalizesDrags_FlagsTiny_AndMapsToMixedDpiScreens()
    {
        var region = PixelRegion.FromCorners(100, 50, -200, -30);

        Assert.Equal(new PixelRegion(-200, -30, 300, 80), region);
        Assert.False(region.IsTooSmall);
        Assert.True(PixelRegion.FromCorners(5, 5, 12, 300).IsTooSmall);
        // a 150 % monitor left of the primary one, and the 100 % primary
        Assert.Equal((1520 / 1.5, -30 / 1.5, 200.0, 80 / 1.5), region.ToLocal(-1720, 0, 1.5));
        Assert.Equal((-200.0, -30.0, 300.0, 80.0), region.ToLocal(0, 0, 1));
    }

    [Fact]
    public void Region_CropAcrossMonitors_WithNegativeOrigin()
    {
        var region = new EvaRectangle(-3, 0, 6, 2);
        Assert.True(CaptureImage.Intersects(region, -10, 0, 10, 10));
        Assert.True(CaptureImage.Intersects(region, 0, 0, 10, 10));
        Assert.False(CaptureImage.Intersects(region, 3, 0, 10, 10)); // touching only

        var crop = CaptureImage.Crop(CaptureImage.Compose([Solid(10, 10, 1), Solid(10, 10, 2, x: -10)]), region);

        Assert.Equal((6, 2, -3, 0), (crop.Width, crop.Height, crop.X, crop.Y));
        Assert.Equal((2, 1), (Blue(crop, 2, 0), Blue(crop, 3, 0)));
    }

    [Theory]
    [InlineData(2000, 1000, 1024, 1024, 512)]
    [InlineData(300, 200, 1024, 300, 200)]
    public void Encode_DownscalesTheLongEdge_NeverUpscales(int w, int h, int max, int expectedW, int expectedH)
    {
        var result = CaptureImage.Encode(Solid(w, h, 128), max, "screen");

        Assert.Equal((expectedW, expectedH), (result.Width, result.Height));
        using var bitmap = SKBitmap.Decode(result.PngBytes);
        Assert.Equal((expectedW, expectedH), (bitmap.Width, bitmap.Height));
    }

    [Fact]
    public void AttachmentStore_TakeIsOnce_Expires_AndIsBounded()
    {
        var now = DateTimeOffset.UtcNow;
        using var store = new RamAttachmentStore(() => now);
        CaptureResult Shot(int i = 0) => new([1], 1, 1, now.AddSeconds(i), "screen");

        var id = store.Add(Shot());
        Assert.True(store.TryTake(id, out _));
        Assert.False(store.TryTake(id, out _));

        var first = store.Add(Shot());
        for (var i = 1; i <= RamAttachmentStore.Capacity; i++)
            store.Add(Shot(i));
        Assert.Equal(RamAttachmentStore.Capacity, store.Count);
        Assert.False(store.Remove(first)); // oldest evicted

        now += RamAttachmentStore.Lifetime + TimeSpan.FromMinutes(1);
        store.Purge();
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void IdleDetector_LockedOrPastThreshold_IsIdle_UnavailableProbeIsNot()
    {
        TimeSpan? idle = TimeSpan.FromSeconds(10);
        var locked = false;
        var detector = new WindowsIdleDetector(TimeSpan.FromSeconds(300), () => idle, () => locked);

        Assert.False(detector.IsIdle);
        idle = TimeSpan.FromSeconds(300);
        Assert.True(detector.IsIdle);
        idle = null;
        Assert.False(detector.IsIdle);
        locked = true;
        Assert.True(detector.IsIdle);
    }

    [WindowsTheory]
    [InlineData(0, 0, true)]   // active + locked
    [InlineData(0, 1, false)]  // active + unlocked
    [InlineData(4, 1, true)]   // disconnected
    [InlineData(0, -1, false)] // unknown lock state
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void SessionLockState(int state, int flags, bool locked) =>
        Assert.Equal(locked, Win32Desktop.IsLockedState(state, flags));

    [WindowsTheory]
    [InlineData(false, null, "vision")]
    [InlineData(true, "false", "stage1Capture")]
    [InlineData(true, null, null)]
    public void WindowsPlatform_Stage1Availability_IsHonest(bool vision, string? stage1, string? reasonPart)
    {
        var values = new Dictionary<string, string?> { ["vision:useLocalVisionOnly"] = vision ? "true" : "false" };
        if (stage1 is not null)
            values["worklog:stage1Capture"] = stage1;

        var platform = WorklogPlatformFactory.Create(
            new ConfigurationBuilder().AddInMemoryCollection(values).Build(),
            screen: new SyntheticScreenCaptureProvider());

        Assert.Equal(reasonPart is null, platform.Environment.CaptureAvailable);
        if (reasonPart is null)
            Assert.Null(platform.Environment.Reason);
        else
            Assert.Contains(reasonPart, platform.Environment.Reason);
    }

    private static WindowsWorklogCaptureProbe Probe(IScreenCaptureProvider screen, string? reason = null) =>
        new(screen, reason, 1024, NullLogger.Instance);

    [Fact]
    public async Task Probe_CapturesOnlyTheGivenWindow()
    {
        var window = new ForegroundWindow(42, "t", "p");
        var probe = Probe(new SyntheticScreenCaptureProvider());

        Assert.Equal("image/png", (await probe.TryCaptureSnapshotAsync(window))!.MimeType);
        Assert.Null(await probe.TryCaptureSnapshotAsync(window: null));
        Assert.Null(await probe.TryCaptureSnapshotAsync());
        Assert.Null(await Probe(new SyntheticScreenCaptureProvider(), "off").TryCaptureSnapshotAsync(window));
        Assert.Null(await Probe(new UnavailableScreenCaptureProvider()).TryCaptureSnapshotAsync(window));
    }

    [Theory]
    [InlineData("same", 1)]
    [InlineData("handle", 0)]
    [InlineData("title", 0)]
    [InlineData("gone", 0)]
    [InlineData("idle", 0)]
    public async Task Tick_Stage1_DiscardsTheShot_WhenTheContextChangedDuringCapture(string change, int expected)
    {
        using var rig = new WorklogTestRig();
        var foreground = new SwitchingForeground { Current = new ForegroundWindow(1, "Doc", "editor") };
        var vision = new ToggleVision(null);
        var capture = new FakeWorklogCaptureProbe
        {
            CaptureAvailable = true,
            SnapshotFactory = _ =>
            {
                if (change == "handle") foreground.Current = new ForegroundWindow(2, "Doc", "editor");
                if (change == "title") foreground.Current = new ForegroundWindow(1, "Bank", "editor");
                if (change == "gone") foreground.Current = null;
                if (change == "idle") rig.Idle.IsIdle = true;
                return Task.FromResult<ImageInput?>(new ImageInput(
                    CaptureImage.Encode(Solid(8, 8, 1), 1024, "window").PngBytes, "image/png"));
            },
        };
        var pipeline = new WorklogPipelineService(
            rig.Idle, foreground, capture, vision,
            new VisionOptions(), rig.Session, rig.VaultService, new WorklogOptions(), clock: () => rig.Now);

        await pipeline.TickOnceAsync();

        Assert.Equal(expected, rig.Entries().Count);
        Assert.Equal(expected, vision.Calls);
    }

    [Fact]
    public async Task Tick_SkipsEvasOwnWindows_EvenWhenARuleMatches()
    {
        using var rig = new WorklogTestRig();
        var foreground = new SwitchingForeground { Current = new ForegroundWindow(1, "Eva", "Eva.Shell", IsOwn: true) };
        var vision = new ToggleVision(null);
        var pipeline = new WorklogPipelineService(
            rig.Idle, foreground, Probe(new SyntheticScreenCaptureProvider()), vision,
            new VisionOptions(), rig.Session, rig.VaultService,
            new WorklogOptions { Rules = [WorklogTestRig.Rule("Eva", "Eva")] }, clock: () => rig.Now);

        await pipeline.TickOnceAsync();

        Assert.Empty(rig.Entries());
        Assert.Equal(0, vision.Calls);
    }

    private sealed class SwitchingForeground : IForegroundWindowProvider
    {
        public ForegroundWindow? Current { get; set; }

        public ForegroundWindow? Read() => Current;

        public bool TryGetForeground(out string? windowTitle, out string? processName)
        {
            windowTitle = Current?.Title;
            processName = Current?.ProcessName;
            return Current is not null;
        }
    }

    [Fact]
    public async Task Tick_Stage1_UsesSnapshot_AndWritesTheEntry()
    {
        // Wave 2b: the recording toggle is retired — there is no mid-tick gate to
        // respect anymore (the old "toggle off during classify" theory row is gone
        // with it). The snapshot is taken once and its classification is written.
        using var rig = new WorklogTestRig();
        var vision = new ToggleVision(null);
        var foreground = new SwitchingForeground { Current = new ForegroundWindow(7, "Doc", "editor") };
        var pipeline = new WorklogPipelineService(
            rig.Idle, foreground, Probe(new SyntheticScreenCaptureProvider()), vision,
            new VisionOptions(), rig.Session, rig.VaultService, new WorklogOptions(), clock: () => rig.Now);

        await pipeline.TickOnceAsync();

        Assert.Single(rig.Entries());
        Assert.Equal(1, vision.Calls);
    }

    private sealed class ToggleVision(Action? onClassify) : IVisionProvider
    {
        public int Calls { get; private set; }
        public bool IsAvailable => true;

        public Task<VisionClassification> ClassifyAsync(ImageInput image, CancellationToken ct = default)
        {
            Calls++;
            onClassify?.Invoke();
            return new MockVisionProvider().ClassifyAsync(image, ct);
        }

        public Task<string> ExtractTextAsync(ImageInput image, CancellationToken ct = default) =>
            Task.FromResult("");
    }
}

/// <summary>The §5.2 Screen attachment flow through the real API (synthetic capture provider).</summary>
[Collection("eva-api")]
public sealed class CaptureApiTests(EvaApiFactory factory)
{
    [Fact]
    public async Task Screen_CapturesIntoRam_AttachesToOneTurn_AndNeverPersistsPixels()
    {
        using var client = factory.CreateClient();

        using var response = await client.PostAsync("/api/capture/screen", null);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("iVBOR", body); // metadata only
        var id = JsonDocument.Parse(body).RootElement.GetProperty("attachmentId").GetString()!;

        object turn = new { text = "describe the screen", attachments = new[] { new { kind = "image", attachmentId = id } } };
        using var chat = await client.PostAsJsonAsync("/api/chat/stream", turn);
        Assert.Contains("chat-done", await chat.Content.ReadAsStringAsync());

        using var again = await client.PostAsJsonAsync("/api/chat/stream", turn);
        Assert.Equal(HttpStatusCode.Gone, again.StatusCode); // consumed
        Assert.Contains("expired", await again.Content.ReadAsStringAsync());

        AssertNoImageBytesUnder(factory.Root);
    }

    /// <summary>Every file (vault, cache DB, logs, config): neither a raw PNG nor its base64.</summary>
    private static void AssertNoImageBytesUnder(string root)
    {
        byte[] magic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        var base64 = "iVBORw0KGgo"u8.ToArray();
        var scanned = 0;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            // §6.1 carve-out: the request pipeline's attachments folder is the
            // designated home of explicitly persisted attachments (Wave 4-prep /
            // §6.10) — the capture flow still writes nothing to disk.
            if (CaptureByteScanScope.IsRequestAttachmentFile(root, file))
                continue;

            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            var bytes = copy.ToArray().AsSpan();
            Assert.True(bytes.IndexOf(magic) < 0, $"PNG bytes in {file}");
            Assert.True(bytes.IndexOf(base64) < 0, $"base64 image in {file}");
            scanned++;
        }

        Assert.True(scanned > 0);
    }

    [Fact]
    public async Task Screen_InvalidTurn_DoesNotConsumeTheScreenshot()
    {
        using var client = factory.CreateClient();
        var shot = await client.PostAsync("/api/capture/screen", null);
        var id = (await shot.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attachmentId").GetString();

        using var invalid = await client.PostAsJsonAsync("/api/chat/stream", new
        {
            text = "x",
            attachments = new object[] { new { kind = "image", attachmentId = id }, new { kind = "image", imageBase64 = "!!" } },
        });

        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/capture/{id}")).StatusCode);
    }

    [Theory]
    [InlineData("POST", "/api/capture/screen")]
    [InlineData("POST", "/api/capture/region")]
    [InlineData("DELETE", "/api/capture/abc")] // AllowedHosts filtering answers 400 before any route
    public async Task CaptureRoutes_RejectARebindingHost(string method, string path)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), "http://evil.example" + path);
        request.Headers.Add("Origin", "http://evil.example"); // "same origin" after a rebind

        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Region_CropsIntoRam_AttachesOnce_AndNeverPersistsPixels()
    {
        using var client = factory.CreateClient();
        var status = await client.GetFromJsonAsync<JsonElement>("/api/capture");
        Assert.True(status.GetProperty("available").GetBoolean());

        using var response = await client.PostAsJsonAsync("/api/capture/region", new { x = 10, y = 20, width = 300, height = 200 });
        var shot = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((300, 200), (shot.GetProperty("width").GetInt32(), shot.GetProperty("height").GetInt32()));
        var id = shot.GetProperty("attachmentId").GetString();

        object turn = new { text = "describe the region", attachments = new[] { new { kind = "image", attachmentId = id } } };
        using var chat = await client.PostAsJsonAsync("/api/chat/stream", turn);
        Assert.Contains("chat-done", await chat.Content.ReadAsStringAsync());
        using var again = await client.PostAsJsonAsync("/api/chat/stream", turn);
        Assert.Equal(HttpStatusCode.Gone, again.StatusCode);
        AssertNoImageBytesUnder(factory.Root);
    }

    [Theory]
    [InlineData(0, 0, 4, 100)]          // tiny
    [InlineData(0, 0, -50, 50)]         // negative size
    [InlineData(50000, 50000, 100, 100)] // outside every screen
    public async Task Region_Invalid_IsBadRequest(int x, int y, int width, int height)
    {
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/capture/region", new { x, y, width, height });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"x":0,"y":0,"width":100}""")]
    [InlineData("""{"x":0,"y":0,"width":100,"height":4}""")]
    [InlineData("""{"x":0,"y":0,"width":100001,"height":100}""")]
    [InlineData("""{"x":-100001,"y":0,"width":100,"height":100}""")]
    [InlineData("""{"x":0,"y":0,"width":1e999,"height":100}""")]
    [InlineData("""{"x":"NaN","y":0,"width":100,"height":100}""")]
    public async Task Region_MalformedInput_IsBadRequest(string json)
    {
        using var client = factory.CreateClient();
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("/api/capture/region", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Screen_Discard_RemovesTheAttachment()
    {
        using var client = factory.CreateClient();
        var shot = await client.PostAsync("/api/capture/screen", null);
        var id = (await shot.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("attachmentId").GetString();

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/capture/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/capture/{id}")).StatusCode);
    }

    [Fact]
    public async Task Screen_ForeignOrigin_IsRejected()
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/capture/screen");
        request.Headers.Add("Origin", "http://evil.example");

        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(request)).StatusCode);
    }
}
