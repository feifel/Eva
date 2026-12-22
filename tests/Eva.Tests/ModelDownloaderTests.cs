using System.Net;
using System.Security.Cryptography;
using Eva.Backend.Services.Models;

namespace Eva.Tests;

/// <summary>
/// <see cref="ModelDownloader"/> against an in-memory HTTP layer — no network, no real
/// model files (§6.6 download path: Range resume, SHA256 verify, atomic promote, progress).
/// </summary>
public sealed class ModelDownloaderTests : IDisposable
{
    private readonly TempDirectory _dir = new("eva-downloader");

    public void Dispose() => _dir.Dispose();

    /// <summary>Deterministic non-trivial byte pattern.</summary>
    private static byte[] Content(int length)
    {
        var data = new byte[length];
        for (var i = 0; i < length; i++) data[i] = (byte)((i * 31 + 7) % 251);
        return data;
    }

    private static ModelFileEntry Entry(byte[] content, string fileName = "model.gguf", long? sizeOverride = null) => new()
    {
        FileName = fileName,
        Url = "https://example.invalid/model.gguf",
        Sha256 = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant(),
        SizeBytes = sizeOverride ?? content.Length,
    };

    private static HttpResponseMessage Bytes(HttpStatusCode status, byte[] body)
    {
        var response = new HttpResponseMessage(status);
        response.Content = new ByteArrayContent(body);
        return response;
    }

    /// <summary>Destination path under <c>models/</c> — created up front so tests can
    /// pre-write a <c>.part</c> file before calling the downloader.</summary>
    private string Dest(string name = "model.gguf")
    {
        var directory = _dir.Combine("models");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, name);
    }

    // -- happy path ------------------------------------------------------------------

    [Fact]
    public async Task DownloadAsync_FullDownload_WritesFile_NoPartRemains()
    {
        var content = Content(40_000);
        var downloader = new ModelDownloader(new StubHttpHandler(_ => Bytes(HttpStatusCode.OK, content)));

        await downloader.DownloadAsync(Entry(content), Dest());

        Assert.Equal(content, await File.ReadAllBytesAsync(Dest()));
        Assert.False(File.Exists(Dest() + ".part"));
    }

    [Fact]
    public async Task DownloadAsync_CreatesMissingDestinationDirectories()
    {
        var content = Content(1_000);
        var downloader = new ModelDownloader(new StubHttpHandler(_ => Bytes(HttpStatusCode.OK, content)));
        var destination = _dir.Combine("a", "b", "c", "model.gguf");

        await downloader.DownloadAsync(Entry(content), destination);

        Assert.True(File.Exists(destination));
    }

    [Fact]
    public async Task DownloadAsync_Progress_ReportsIncreasingTotals_EndingAtFullSize()
    {
        var content = Content(200_000); // > 2 buffers (80 KiB) → several progress reports
        var progress = new RecordingProgress();
        var downloader = new ModelDownloader(new StubHttpHandler(_ => Bytes(HttpStatusCode.OK, content)));

        await downloader.DownloadAsync(Entry(content), Dest(), progress);
        var reports = progress.Reports;

        Assert.NotEmpty(reports);
        Assert.Equal(content.Length, reports[^1]);
        for (var i = 1; i < reports.Count; i++)
            Assert.True(reports[i] > reports[i - 1], $"progress must be monotonic: {string.Join(",", reports)}");
        foreach (var report in reports)
            Assert.InRange(report, 1, content.Length);
    }

    // -- Range resume ------------------------------------------------------------------

    [Fact]
    public async Task DownloadAsync_ExistingPart_SendsRange_ContinuesWith206()
    {
        var content = Content(50_000);
        var partPath = Dest() + ".part";
        await File.WriteAllBytesAsync(partPath, content[..10_000]);

        long? observedRangeFrom = null;
        var handler = new StubHttpHandler(request =>
        {
            observedRangeFrom = request.Headers.Range?.Ranges?.Single().From;
            var tail = content[10_000..];
            return Bytes(HttpStatusCode.PartialContent, tail);
        });

        await downloader(handler).DownloadAsync(Entry(content), Dest());

        Assert.Equal(10_000, observedRangeFrom); // resumed from the .part length
        Assert.Equal(content, await File.ReadAllBytesAsync(Dest()));
        Assert.False(File.Exists(partPath));
    }

    [Fact]
    public async Task DownloadAsync_ServerIgnoresRange_RestartsFromScratch()
    {
        var content = Content(50_000);
        var partPath = Dest() + ".part";
        await File.WriteAllBytesAsync(partPath, content[..10_000]);

        // Server answers 200 (full object) instead of 206 → the downloader must restart,
        // not append, so the result is still the exact full content.
        var handler = new StubHttpHandler(_ => Bytes(HttpStatusCode.OK, content));

        await downloader(handler).DownloadAsync(Entry(content), Dest());

        Assert.Single(handler.Requests);
        Assert.NotNull(handler.Requests[0].Headers.Range); // we asked…
        Assert.Equal(content, await File.ReadAllBytesAsync(Dest())); // …got a restart instead
    }

    [Fact]
    public async Task DownloadAsync_RangeNotSatisfiable_DropsPart_AndRedownloadsFully()
    {
        var content = Content(50_000);
        var partPath = Dest() + ".part";
        await File.WriteAllBytesAsync(partPath, Content(10_000)); // stale .part, longer than remote

        var sawRangeOnFirst = new List<bool>();
        var handler = new StubHttpHandler(request =>
        {
            sawRangeOnFirst.Add(request.Headers.Range is not null);
            return sawRangeOnFirst.Count == 1
                ? Bytes(HttpStatusCode.RequestedRangeNotSatisfiable, Array.Empty<byte>())
                : Bytes(HttpStatusCode.OK, content);
        });

        await downloader(handler).DownloadAsync(Entry(content), Dest());

        Assert.Equal([true, false], sawRangeOnFirst); // 416 → retry without Range
        Assert.Equal(content, await File.ReadAllBytesAsync(Dest()));
    }

    // -- verification (§9) ---------------------------------------------------------------

    [Fact]
    public async Task DownloadAsync_HashMismatch_Throws_DeletesPart_NoDestination()
    {
        var served = Content(20_000);
        var tampered = (byte[])served.Clone();
        tampered[^1] ^= 0xFF; // one flipped byte → same size, different SHA256
        var manifestEntry = Entry(tampered);
        Assert.NotEqual(manifestEntry.Sha256, Convert.ToHexString(SHA256.HashData(served)).ToLowerInvariant());
        var downloader = new ModelDownloader(new StubHttpHandler(_ => Bytes(HttpStatusCode.OK, served)));

        var ex = await Assert.ThrowsAsync<ModelIntegrityException>(
            () => downloader.DownloadAsync(manifestEntry, Dest()));

        Assert.Contains("SHA256 mismatch", ex.Message);
        Assert.Equal("model.gguf", ex.FileName);
        Assert.False(File.Exists(Dest()));
        Assert.False(File.Exists(Dest() + ".part"));
    }

    [Fact]
    public async Task DownloadAsync_SizeMismatch_Throws_DeletesPart()
    {
        var served = Content(20_000);
        var entry = Entry(served, sizeOverride: served.Length + 1); // manifest lies about size
        var downloader = new ModelDownloader(new StubHttpHandler(_ => Bytes(HttpStatusCode.OK, served)));

        var ex = await Assert.ThrowsAsync<ModelIntegrityException>(
            () => downloader.DownloadAsync(entry, Dest()));

        Assert.Contains("size mismatch", ex.Message);
        Assert.False(File.Exists(Dest()));
        Assert.False(File.Exists(Dest() + ".part"));
    }

    [Fact]
    public async Task DownloadAsync_NonSuccessStatus_ThrowsModelDownloadException()
    {
        var downloader = new ModelDownloader(new StubHttpHandler(_ => Bytes(HttpStatusCode.NotFound, Array.Empty<byte>())));

        var ex = await Assert.ThrowsAsync<ModelDownloadException>(
            () => downloader.DownloadAsync(Entry(Content(100)), Dest()));

        Assert.Equal(404, ex.StatusCode);
        Assert.Equal("model.gguf", ex.FileName);
        Assert.False(File.Exists(Dest()));
    }

    // -- promote a completed .part (crash after download, before rename) -----------------

    [Fact]
    public async Task DownloadAsync_CompletedPart_IsVerifiedAndPromoted_WithoutHttp()
    {
        var content = Content(30_000);
        var partPath = Dest() + ".part";
        await File.WriteAllBytesAsync(partPath, content); // previous run finished, crashed before rename
        var handler = new StubHttpHandler(_ => throw new InvalidOperationException("must not download"));

        await downloader(handler).DownloadAsync(Entry(content), Dest());

        Assert.Equal(0, handler.RequestCount); // promotion, no network
        Assert.Equal(content, await File.ReadAllBytesAsync(Dest()));
        Assert.False(File.Exists(partPath));
    }

    [Fact]
    public async Task DownloadAsync_CompletedPartCorrupt_IsRedownloaded()
    {
        var content = Content(30_000);
        var corrupt = (byte[])content.Clone();
        corrupt[0] ^= 0xFF; // right size, wrong bytes (Content() is deterministic — a
                            // second Content(30_000) call would be the VALID file)
        var partPath = Dest() + ".part";
        await File.WriteAllBytesAsync(partPath, corrupt);

        var handler = new StubHttpHandler(_ => Bytes(HttpStatusCode.OK, content));

        await downloader(handler).DownloadAsync(Entry(content), Dest());

        Assert.Equal(1, handler.RequestCount);
        Assert.Null(handler.Requests[0].Headers.Range); // fresh download, no resume
        Assert.Equal(content, await File.ReadAllBytesAsync(Dest()));
    }

    private static ModelDownloader downloader(StubHttpHandler handler) => new(handler);

    /// <summary>
    /// Synchronous IProgress recorder. Progress&lt;T&gt; posts its callbacks through the
    /// thread pool with NO ordering guarantee — under full-suite load it delivered the
    /// cumulative reports out of order and flaked the monotonicity assertion (~2 in 5
    /// runs). The contract under test is the downloader's reporting (cumulative,
    /// monotonic, ending at full size), which this records in true call order.
    /// </summary>
    private sealed class RecordingProgress : IProgress<long>
    {
        public List<long> Reports { get; } = [];
        public void Report(long value) => Reports.Add(value);
    }
}
