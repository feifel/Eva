using System.Net;
using System.Net.Http.Headers;

namespace Eva.Backend.Services.Models;

/// <summary>
/// Product-path model download (§6.6/§9): HTTP GET with Range-resume of an aborted
/// <c>.part</c> file, SHA256 verification after completion and progress reporting.
/// The HTTP layer is injectable (<see cref="HttpMessageHandler"/>, OpenAiCompatProvider
/// pattern) so the resume/hash logic is fully unit-testable offline.
/// </summary>
public sealed class ModelDownloader
{
    private const int BufferSize = 81_920; // 80 KiB

    private readonly HttpClient _http;

    public ModelDownloader(HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? new SocketsHttpHandler(), disposeHandler: true);
        // Model files are multi-GB (Gemma 4 E4B Q4_K_M ≈ 4.98 GB): the HttpClient
        // default 100 s timeout would abort the download mid-stream. Long transfers are
        // bounded by the caller's CancellationToken, not a wall-clock timeout.
        _http.Timeout = Timeout.InfiniteTimeSpan;
    }

    /// <summary>
    /// Downloads <paramref name="file"/> to <paramref name="destinationPath"/>.
    /// A pre-existing <c>&lt;destination&gt;.part</c> is resumed via a Range request; a
    /// server that ignores the Range (200 instead of 206) restarts the download.
    /// The completed file is hash-verified against the manifest before the atomic
    /// rename; on mismatch the partial file is deleted and
    /// <see cref="ModelIntegrityException"/> is thrown. <paramref name="progress"/>
    /// reports the total byte count on disk after each buffer.
    /// </summary>
    public async Task DownloadAsync(
        ModelFileEntry file,
        string destinationPath,
        IProgress<long>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        var directory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var partPath = destinationPath + ".part";

        // A completed .part from a previous run (crash after download, before rename):
        // verify and promote it instead of re-downloading.
        var existing = File.Exists(partPath) ? new FileInfo(partPath).Length : 0L;
        if (existing > 0 && file.SizeBytes > 0 && existing == file.SizeBytes)
        {
            try
            {
                await ModelManifest.VerifySha256Async(partPath, file.Sha256, ct).ConfigureAwait(false);
                File.Move(partPath, destinationPath, overwrite: true);
                progress?.Report(existing);
                return;
            }
            catch (ModelIntegrityException)
            {
                File.Delete(partPath);
                existing = 0;
            }
        }

        using var response = existing > 0
            ? await SendAsync(file, existing, ct).ConfigureAwait(false)
            : await SendAsync(file, null, ct).ConfigureAwait(false);

        if (existing > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // .part is longer than the remote object (stale/corrupt) — start over.
            response.Dispose();
            File.Delete(partPath);
            existing = 0;
            var retry = await SendAsync(file, null, ct).ConfigureAwait(false);
            await WriteToPartAsync(retry, file, partPath, destinationPath, 0, progress, ct).ConfigureAwait(false);
            return;
        }

        if (!response.IsSuccessStatusCode)
        {
            response.Dispose();
            throw new ModelDownloadException(file.FileName, file.Url, (int)response.StatusCode);
        }

        var append = existing > 0 && response.StatusCode == HttpStatusCode.PartialContent;
        await WriteToPartAsync(response, file, partPath, destinationPath, append ? existing : 0, progress, ct)
            .ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(ModelFileEntry file, long? rangeFrom, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, file.Url);
        if (rangeFrom is > 0)
            request.Headers.Range = new RangeHeaderValue(rangeFrom.Value, null);
        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    private static async Task WriteToPartAsync(
        HttpResponseMessage response,
        ModelFileEntry file,
        string partPath,
        string destinationPath,
        long alreadyOnDisk,
        IProgress<long>? progress,
        CancellationToken ct)
    {
        long total;
        using (response)
        {
            var mode = alreadyOnDisk > 0 ? FileMode.Append : FileMode.Create;
            using (var stream = new FileStream(partPath, mode, FileAccess.Write, FileShare.None, BufferSize))
            {
                var buffer = new byte[BufferSize];
                total = alreadyOnDisk;

                await using var responseStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                int read;
                while ((read = await responseStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await stream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    total += read;
                    progress?.Report(total);
                }
                await stream.FlushAsync(ct).ConfigureAwait(false);
            } // stream closed — the whole .part file is on disk

            // Size + SHA256 verification (§9: model downloads verified with SHA256).
            if (file.SizeBytes > 0 && total != file.SizeBytes)
            {
                File.Delete(partPath);
                throw new ModelIntegrityException(file.FileName,
                    $"size mismatch — expected {file.SizeBytes} bytes, got {total}");
            }

            // Hash the WHOLE .part file — not an incremental hash of this run's received
            // bytes: on a Range resume (206) the bytes already on disk are not re-sent,
            // so an incremental hash would cover only the tail and could never match the
            // whole-file manifest hash (resume would always fail and delete the .part).
            var actualHash = await ModelManifest.ComputeSha256Async(partPath, ct).ConfigureAwait(false);
            if (!string.Equals(actualHash, file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(partPath);
                throw new ModelIntegrityException(file.FileName,
                    $"SHA256 mismatch — expected {file.Sha256.ToLowerInvariant()}, got {actualHash}");
            }
        }

        // Atomic promote: .part → final name (hash/size already verified above).
        File.Move(partPath, destinationPath, overwrite: true);
    }
}

/// <summary>Raised when the download endpoint answers with a non-success status.</summary>
public sealed class ModelDownloadException(string fileName, string url, int statusCode)
    : Exception($"Download of '{fileName}' failed: HTTP {statusCode} ({url})")
{
    public string FileName { get; } = fileName;
    public int StatusCode { get; } = statusCode;
}
