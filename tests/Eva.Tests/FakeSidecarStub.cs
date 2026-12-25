using System.Net;
using System.Text;
using System.Text.Json;
using Eva.Backend.Api;
using Eva.Backend.Services.Audio;
using Eva.Backend.Services.Voice;

namespace Eva.Tests;

/// <summary>
/// In-memory fake of the Python voice sidecar (§6.5 contract) for hermetic tests —
/// StubHttpHandler pattern, but route-aware: it answers /v1/audio/transcriptions,
/// /v1/audio/speech, /health and /v1/models with contract-shaped payloads and
/// records every request (including the full body) for assertions. Tests override
/// <see cref="Responder"/> for error/edge cases; the default answers are stable.
/// </summary>
public sealed class FakeSidecarStub : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];

    /// <summary>Full request bodies (multipart/JSON) — read inside SendAsync.</summary>
    public List<byte[]> RequestBodies { get; } = [];

    /// <summary>Number of requests seen so far (StubHttpHandler parity).</summary>
    public int RequestCount { get { lock (Requests) return Requests.Count; } }

    /// <summary>Custom responder; null → <see cref="DefaultResponse"/> per route.</summary>
    public Func<HttpRequestMessage, byte[], HttpResponseMessage>? Responder { get; set; }

    /// <summary>Async custom responder (takes precedence over <see cref="Responder"/>).</summary>
    public Func<HttpRequestMessage, byte[], CancellationToken, Task<HttpResponseMessage>>? AsyncResponder { get; set; }

    /// <summary>A valid 24 kHz mono WAV the stub "synthesizes" (0.1 s tone).</summary>
    public static readonly byte[] FakeWav = BuildToneWav(24000, 0.1);

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        byte[] body = request.Content is null
            ? []
            : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        lock (Requests)
        {
            Requests.Add(request);
            RequestBodies.Add(body);
        }
        if (AsyncResponder is not null)
            return await AsyncResponder(request, body, cancellationToken);
        return Responder?.Invoke(request, body) ?? DefaultResponse(request, body);
    }

    private static HttpResponseMessage DefaultResponse(HttpRequestMessage request, byte[] body)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Post && path == "/v1/audio/transcriptions")
        {
            // Echo the requested language like the real sidecar does (default "en").
            var language = "en";
            var match = System.Text.RegularExpressions.Regex.Match(
                Encoding.UTF8.GetString(body), "name=\"?language\"?\r?\n\r?\n([A-Za-z-]+)");
            if (match.Success)
                language = match.Groups[1].Value;
            return Json(HttpStatusCode.OK, new
            {
                text = "fake sidecar transcript",
                language,
                duration_s = 1.23,
            });
        }

        if (request.Method == HttpMethod.Post && path == "/v1/audio/speech")
        {
            // Echo the requested voice/language from the JSON body into response headers.
            string voice = "nina", language = "en";
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("voice", out var v)) voice = v.GetString() ?? voice;
                if (doc.RootElement.TryGetProperty("language", out var l)) language = l.GetString() ?? language;
            }
            catch (JsonException) { /* defaults */ }

            // §6.5 streaming TTS (CR 2026-12-25): X-Eva-Stream: 1 → two complete
            // WAV chunks, released immediately by default (tests that need gated
            // arrival build their own GatedChunkStreamContent via AsyncResponder).
            var streaming = request.Headers.TryGetValues("X-Eva-Stream", out var streamValues) &&
                            streamValues.Any(v => v.Trim() == "1");
            HttpContent content = streaming
                ? new GatedChunkStreamContent(FakeWav, FakeWav)
                : new ByteArrayContent(FakeWav);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            response.Content.Headers.ContentType =
                new System.Net.Http.Headers.MediaTypeHeaderValue("audio/wav");
            response.Headers.TryAddWithoutValidation("X-Sample-Rate", "24000");
            response.Headers.TryAddWithoutValidation("X-Voice", voice);
            response.Headers.TryAddWithoutValidation("X-Language", language);
            if (streaming)
            {
                response.Headers.TryAddWithoutValidation("X-Eva-Stream", "1");
                ((GatedChunkStreamContent)content).ReleaseAll();
            }
            return response;
        }

        if (request.Method == HttpMethod.Get && path == "/health")
            return Json(HttpStatusCode.OK, new { status = "ok", version = "test", models = new { } });

        if (request.Method == HttpMethod.Get && path == "/v1/models")
            return Json(HttpStatusCode.OK, new { @object = "list", data = Array.Empty<object>() });

        return Json(HttpStatusCode.NotFound, new { error = new { message = $"unrouted {path}" } });
    }

    public static HttpResponseMessage Json(HttpStatusCode status, object payload)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
        return response;
    }

    public static HttpResponseMessage Error(HttpStatusCode status, string message, string type = "invalid_request_error") =>
        Json(status, new { error = new { message, type } });

    /// <summary>Minimal PCM WAV (header + sine tone) for tests.</summary>
    public static byte[] BuildToneWav(int sampleRateHz, double seconds, double amplitude = 0.3)
    {
        var sampleCount = (int)(sampleRateHz * seconds);
        var pcm = new byte[sampleCount * 2];
        for (var i = 0; i < sampleCount; i++)
        {
            var sample = (short)(Math.Sin(2 * Math.PI * 440 * i / sampleRateHz) * amplitude * short.MaxValue);
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 2, 2), sample);
        }
        return WavWriter.BuildWav(pcm, sampleRateHz, 1);
    }
}

/// <summary>Test double for <see cref="IVoiceSidecarHost"/> — no process, fixed URL.</summary>
public sealed class StubVoiceSidecarHost : IVoiceSidecarHost
{
    public static readonly Uri FixedUrl = new("http://127.0.0.1:59999");

    public bool IsRunning { get; set; } = true;

    public int EnsureCount { get; private set; }

    public Task<Uri> EnsureRunningAsync(CancellationToken ct = default)
    {
        EnsureCount++;
        IsRunning = true;
        return Task.FromResult(FixedUrl);
    }

    public Task StopAsync(CancellationToken ct = default)
    {
        IsRunning = false;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Playback stub reporting "no player available" (drives the 503 path).</summary>
public sealed class NoAudioPlayback : IAudioPlayback
{
    public Task<bool> PlayAsync(byte[] wav, CancellationToken ct = default) =>
        Task.FromResult(false);

    public Task WaitUntilIdleAsync(CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>No continuous player either → the streaming path falls back to the
    /// per-sentence <see cref="PlayAsync"/>, which reports "no player" (503).</summary>
    public IAudioStreamPlayer? OpenStream(int sampleRateHz) => null;

    public ValueTask StopAllAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// §6.5 streaming TTS stub content (CR 2026-12-25): emits each WAV chunk only
/// when the test releases its gate — deterministic control over WHEN sentence
/// chunks arrive, so pipelining ("play N while synthesizing N+1") and
/// cancellation can be asserted. <see cref="ReleaseAll"/> makes every chunk
/// available immediately (the stub's default streaming answer).
///
/// NOTE: the default <see cref="HttpContent.ReadAsStreamAsync"/> BUFFERS the
/// whole content before returning a stream — fine for real connections
/// (SocketsHttpHandler wraps responses in its own streaming content), fatal for
/// an in-memory test handler (mid-stream gates could never be observed). This
/// content therefore overrides <c>CreateContentReadStreamAsync</c> — the
/// designated streaming hook — and hands out a gate-driven stream instead.
/// </summary>
public sealed class GatedChunkStreamContent : HttpContent
{
    private readonly byte[][] _chunks;
    private readonly TaskCompletionSource[] _gates;

    public GatedChunkStreamContent(params byte[][] chunks)
    {
        _chunks = chunks;
        _gates = chunks
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
    }

    /// <summary>Releases one chunk (0-based) so its bytes become readable.</summary>
    public void Release(int index) => _gates[index].TrySetResult();

    /// <summary>Releases every chunk at once.</summary>
    public void ReleaseAll()
    {
        foreach (var gate in _gates)
            gate.TrySetResult();
    }

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false; // unknown length → chunked transfer-encoding
    }

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        for (var i = 0; i < _chunks.Length; i++)
        {
            await _gates[i].Task.ConfigureAwait(false);
            await stream.WriteAsync(_chunks[i], CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>True streaming: bytes surface as soon as their gate opens.</summary>
    protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
        Task.FromResult<Stream>(new GatedStream(_chunks, _gates));

    /// <summary>Gate-driven read-only stream over the chunk array (EOF at the end).</summary>
    private sealed class GatedStream(byte[][] chunks, TaskCompletionSource[] gates) : Stream
    {
        private int _index;
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException("use ReadAsync");

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override void Flush() { }

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length == 0)
                return 0;
            while (true)
            {
                if (_index >= chunks.Length)
                    return 0; // EOF — the client frames "ended mid-sentence" only on leftovers
                var chunk = chunks[_index];
                if (_offset >= chunk.Length)
                {
                    _index++;
                    _offset = 0;
                    continue;
                }
                await gates[_index].Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                var take = Math.Min(buffer.Length, chunk.Length - _offset);
                chunk.AsMemory(_offset, take).CopyTo(buffer);
                _offset += take;
                return take;
            }
        }
    }
}