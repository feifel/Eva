using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Capture;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Eva.Tests;

/// <summary>
/// POST /api/capture/screenshot-region — the widget's "Partial Screenshot" seam: a
/// REGION of the screen filed as an IMAGE attachment in the NEW attachment store (the
/// same home as POST /api/capture/screenshot; the legacy /api/capture/region chat flow
/// is untouched). Runs through the real hermetic host (EvaApiFactory, synthetic screen
/// provider — never the real desktop, §6.1). The host/store is shared with the whole
/// eva-api collection — assertions are scoped to the ids this file created.
/// </summary>
[Collection("eva-api")]
public sealed class ScreenshotRegionApiTests(EvaApiFactory factory)
{
    // -- happy path ---------------------------------------------------------------------------------

    [Fact]
    public async Task ValidRegion_FilesAnImageAttachment_ListedAndRamOnly()
    {
        using var client = factory.CreateClient();

        // The synthetic frame is 1600x900 — the region crops inside it at NATIVE
        // resolution (the endpoint passes NativeLongEdge, §16).
        using var response = await client.PostAsJsonAsync(
            "/api/capture/screenshot-region", new { x = 100, y = 50, width = 320, height = 240 });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("iVBOR", body); // metadata only — the pixels stay in the backend
        var filed = JsonDocument.Parse(body).RootElement;
        var id = filed.GetProperty("id").GetString()!;
        Assert.Equal("image", filed.GetProperty("kind").GetString());
        Assert.Equal("screenshot", filed.GetProperty("source").GetString());
        Assert.Equal(320, filed.GetProperty("width").GetInt32());
        Assert.Equal(240, filed.GetProperty("height").GetInt32());

        // the attachment shows up in the list (metadata only — never bytes)
        var list = await client.GetFromJsonAsync<JsonElement>("/api/attachments");
        var hit = list.EnumerateArray()
            .FirstOrDefault(a => a.GetProperty("id").GetString() == id);
        Assert.True(hit.ValueKind != JsonValueKind.Undefined, "the region attachment is listed");
        foreach (var property in hit.EnumerateObject())
            Assert.DoesNotContain(property.Name.ToLowerInvariant(),
                new[] { "data", "bytes", "base64", "png" });

        // §6.1: the crop bytes lived in RAM only — no PNG base64 anywhere under the
        // test root (the request-pipeline attachments folder is the designated home of
        // explicitly persisted attachments; same carve-out as AttachmentApiTests).
        await AssertNoPngBytesUnderAsync(factory.Root);

        // never leave litter on the shared store
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.DeleteAsync($"/api/attachments/{id}")).StatusCode);
    }

    // -- validation (mirrors the legacy /api/capture/region rules) -----------------------------------

    [Theory]
    [InlineData("""{"x":0,"y":0,"width":4,"height":100}""")]    // width < 8
    [InlineData("""{"x":0,"y":0,"width":100,"height":7}""")]    // height < 8
    [InlineData("""{"x":0,"y":0,"width":100001,"height":100}""")] // side over the limit
    [InlineData("""{"x":1e999,"y":0,"width":100,"height":100}""")] // non-finite x (∞)
    [InlineData("""{"x":0,"y":1e999,"width":100,"height":100}""")] // non-finite y (∞)
    [InlineData("""{"x":-100001,"y":0,"width":100,"height":100}""")] // |x| over the limit
    [InlineData("{}")]                                          // missing geometry → zeros
    public async Task InvalidRegion_IsABadRequest(string json)
    {
        using var client = factory.CreateClient();
        using var content = new StringContent(json, Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("/api/capture/screenshot-region", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid region",
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }

    // -- provider failures (derived host — the fault is injected into IScreenCaptureProvider) --------

    [Fact]
    public async Task ProviderWithoutCapture_Is501_NotFake()
    {
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(
            services => services.AddSingleton<IScreenCaptureProvider>(
                new FaultyRegionScreenProvider(new NotSupportedException("no capture here")))));
        using var client = host.CreateClient();

        using var response = await client.PostAsJsonAsync(
            "/api/capture/screenshot-region", new { x = 0, y = 0, width = 100, height = 100 });

        Assert.Equal(HttpStatusCode.NotImplemented, response.StatusCode);
        Assert.Contains("no capture here", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task RegionOutsideScreen_Is400_WithTheProviderMessage()
    {
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(
            services => services.AddSingleton<IScreenCaptureProvider>(
                new FaultyRegionScreenProvider(new RegionOutsideScreenException()))));
        using var client = host.CreateClient();

        using var response = await client.PostAsJsonAsync(
            "/api/capture/screenshot-region", new { x = 0, y = 0, width = 100, height = 100 });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("region lies outside the captured screen",
            await response.Content.ReadAsStringAsync());
    }

    // -- §9 origin guard ----------------------------------------------------------------------------

    [Fact]
    public async Task ScreenshotRegion_ForeignOrigin_IsForbidden()
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/capture/screenshot-region")
        {
            Content = JsonContent.Create(new { x = 0, y = 0, width = 100, height = 100 }),
        };
        request.Headers.Add("Origin", "http://evil.example");

        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // -- helpers ------------------------------------------------------------------------------------

    /// <summary>Region capture always fails with the injected exception — everything else
    /// behaves like the honest "not available" provider (the tests only touch the region).</summary>
    private sealed class FaultyRegionScreenProvider(Exception regionFailure) : IScreenCaptureProvider
    {
        public bool IsAvailable => false;

        public Task<CaptureResult> CaptureForegroundAsync(int maxLongEdge = 1024, CancellationToken ct = default) =>
            throw new NotSupportedException("screen capture is not available");

        public Task<CaptureResult> CaptureWindowAsync(nint window, int maxLongEdge = 1024, CancellationToken ct = default) =>
            throw new NotSupportedException("screen capture is not available");

        public Task<CaptureResult> CaptureScreenAsync(bool allMonitors = false, int maxLongEdge = 1024, CancellationToken ct = default) =>
            throw new NotSupportedException("screen capture is not available");

        public Task<CaptureResult> CaptureRegionAsync(EvaRectangle screenRegion, CancellationToken ct = default, int maxLongEdge = 1024) =>
            throw regionFailure;

        public ForegroundInfo GetForegroundInfo(CancellationToken ct = default) =>
            new(null, null, null, false, TimeSpan.Zero);
    }

    /// <summary>§6.1 assertion (AttachmentApiTests discipline): no PNG base64 magic under
    /// the test root — the request-attachments vault folder is carved out.</summary>
    private static async Task AssertNoPngBytesUnderAsync(string root)
    {
        var raw = Encoding.ASCII.GetBytes("iVBORw0KGgo");
        var scanned = 0;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            if (CaptureByteScanScope.IsRequestAttachmentFile(root, file))
                continue;

            // SQLite's WAL-index (-shm) is memory-mapped + byte-range locked on Windows while the
            // backend is live (IOException) and holds only index hashes, never record payload.
            // Transient git lock files (index.lock) can vanish between enumeration and open.
            if (file.EndsWith("-shm", StringComparison.OrdinalIgnoreCase)
                || file.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                continue;

            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            Assert.True(copy.ToArray().AsSpan().IndexOf(raw) < 0, $"capture bytes in {file}");
            scanned++;
        }

        Assert.True(scanned > 0);
    }
}
