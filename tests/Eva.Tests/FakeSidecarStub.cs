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

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(FakeWav),
            };
            response.Content.Headers.ContentType =
                new System.Net.Http.Headers.MediaTypeHeaderValue("audio/wav");
            response.Headers.TryAddWithoutValidation("X-Sample-Rate", "24000");
            response.Headers.TryAddWithoutValidation("X-Voice", voice);
            response.Headers.TryAddWithoutValidation("X-Language", language);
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
    public Task<System.Diagnostics.Process?> PlayTrackedAsync(string wavPath, CancellationToken ct = default) =>
        Task.FromResult<System.Diagnostics.Process?>(null);

    public ValueTask StopAllAsync() => ValueTask.CompletedTask;
}