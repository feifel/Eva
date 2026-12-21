using System.Net;
using System.Text;
using System.Text.Json;
using Eva.Backend.Services.Voice;

namespace Eva.Tests;

/// <summary>
/// <see cref="VoiceSidecarClient"/> contract tests against an in-memory fake
/// sidecar (§13 MockProvider discipline — zero network, zero processes): request
/// shapes (multipart file+language, JSON speak body), response parsing
/// ({text, language, duration_s}; WAV + X-* headers), and error mapping.
/// </summary>
public sealed class VoiceSidecarClientTests
{
    private static readonly Uri Base = new("http://127.0.0.1:59999");

    private static (VoiceSidecarClient Client, FakeSidecarStub Stub) MakeClient(
        Func<HttpRequestMessage, byte[], HttpResponseMessage>? responder = null,
        TimeSpan? timeout = null)
    {
        var stub = new FakeSidecarStub { Responder = responder };
        return (new VoiceSidecarClient(Base, stub, timeout), stub);
    }

    // -- transcriptions ---------------------------------------------------------

    [Fact]
    public async Task Transcribe_SendsMultipartWithFileAndLanguage_ParsesContractShape()
    {
        var (client, stub) = MakeClient();
        var wav = FakeSidecarStub.BuildToneWav(16000, 0.5);

        var result = await client.TranscribeAsync(wav, "de");

        var request = Assert.Single(stub.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/v1/audio/transcriptions", request.RequestUri!.AbsolutePath);
        Assert.Contains("multipart/form-data", request.Content!.Headers.ContentType!.MediaType,
            StringComparison.OrdinalIgnoreCase);

        // The uploaded WAV bytes and the language field travel in the body.
        var body = Assert.Single(stub.RequestBodies);
        Assert.Contains(wav, body);
        var text = Encoding.UTF8.GetString(body);
        // .NET's MultipartFormDataContent writes Content-Disposition names unquoted
        // (name=file); python-multipart accepts both forms — accept either.
        Assert.Matches(new System.Text.RegularExpressions.Regex("name=\"?file\"?"), text);
        Assert.Matches(
            new System.Text.RegularExpressions.Regex("name=\"?language\"?\r?\n\r?\nde\r?\n--"),
            text);

        // Contract shape: {text, language, duration_s} → TranscriptionResult.
        Assert.Equal("fake sidecar transcript", result.Text);
        Assert.Equal("de", result.Language);
        Assert.Equal(1.23, result.DurationSeconds);
    }

    [Fact]
    public async Task Transcribe_NonSuccessResponse_IsDisposed_BeforeThrowing()
    {
        // m8 (review round): the non-success HttpResponseMessage owns a connection +
        // buffer — it must be disposed before VoiceSidecarException is thrown, or a
        // persistently failing sidecar exhausts sockets/memory.
        var content = new TrackingHttpContent();
        var (client, _) = MakeClient((_, _) =>
            new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = content });

        var ex = await Assert.ThrowsAsync<VoiceSidecarException>(
            () => client.TranscribeAsync(FakeSidecarStub.FakeWav, "en"));
        Assert.Equal(400, ex.StatusCode);

        Assert.True(content.Disposed, "the non-success response content must be disposed before throwing");
    }

    [Fact]
    public async Task Transcribe_Sidecar4xx_MapsToVoiceSidecarExceptionWithMessage()
    {
        var (client, _) = MakeClient((_, _) =>
            FakeSidecarStub.Error(HttpStatusCode.BadRequest, "unsupported language 'fr'"));

        var ex = await Assert.ThrowsAsync<VoiceSidecarException>(
            () => client.TranscribeAsync(FakeSidecarStub.FakeWav, "fr"));
        Assert.Equal(400, ex.StatusCode);
        Assert.Contains("unsupported language 'fr'", ex.Message);
    }

    [Fact]
    public async Task Transcribe_Sidecar5xx_MapsToVoiceSidecarException()
    {
        var (client, _) = MakeClient((_, _) =>
            FakeSidecarStub.Error(HttpStatusCode.ServiceUnavailable, "stt engine failed to load"));

        var ex = await Assert.ThrowsAsync<VoiceSidecarException>(
            () => client.TranscribeAsync(FakeSidecarStub.FakeWav, "en"));
        Assert.Equal(503, ex.StatusCode);
    }

    [Fact]
    public async Task Transcribe_UnreachableSidecar_Is502()
    {
        var (client, _) = MakeClient((_, _) => throw new HttpRequestException("connection refused"));

        var ex = await Assert.ThrowsAsync<VoiceSidecarException>(
            () => client.TranscribeAsync(FakeSidecarStub.FakeWav, "en"));
        Assert.Equal(502, ex.StatusCode);
    }

    [Fact]
    public async Task Transcribe_EmptyAudio_IsArgumentException()
    {
        var (client, _) = MakeClient();
        await Assert.ThrowsAsync<ArgumentException>(() => client.TranscribeAsync([], "en"));
    }

    [Fact]
    public async Task Transcribe_Timeout_Is504()
    {
        var stub = new FakeSidecarStub
        {
            AsyncResponder = async (_, _, ct) =>
            {
                await Task.Delay(5_000, ct);
                return FakeSidecarStub.Json(HttpStatusCode.OK, new { });
            },
        };
        var client = new VoiceSidecarClient(Base, stub, TimeSpan.FromMilliseconds(150));

        var ex = await Assert.ThrowsAsync<VoiceSidecarException>(
            () => client.TranscribeAsync(FakeSidecarStub.FakeWav, "en"));
        Assert.Equal(504, ex.StatusCode);
    }

    // -- speech -------------------------------------------------------------------

    [Fact]
    public async Task Speak_SendsJsonBody_ReturnsWavWithHeaders()
    {
        var (client, stub) = MakeClient();

        var result = await client.SpeakAsync("Hello Eva.", "omar", "de", 1.0);

        var request = Assert.Single(stub.Requests);
        Assert.Equal("/v1/audio/speech", request.RequestUri!.AbsolutePath);
        var body = Encoding.UTF8.GetString(Assert.Single(stub.RequestBodies));
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("Hello Eva.", doc.RootElement.GetProperty("input").GetString());
        Assert.Equal("omar", doc.RootElement.GetProperty("voice").GetString());
        Assert.Equal("de", doc.RootElement.GetProperty("language").GetString());
        Assert.Equal(1.0, doc.RootElement.GetProperty("speed").GetDouble());

        // WAV bytes + echoed X-* headers (stub echoes voice/language).
        Assert.Equal(FakeSidecarStub.FakeWav, result.Wav);
        Assert.Equal(24000, result.SampleRateHz);
        Assert.Equal("omar", result.Voice);
        Assert.Equal("de", result.Language);
    }

    // -- health / models ------------------------------------------------------------

    [Fact]
    public async Task Health_And_Models_Parse()
    {
        var (client, stub) = MakeClient();

        var health = await client.GetHealthAsync();
        Assert.Equal("ok", health.GetProperty("status").GetString());

        var models = await client.GetModelsAsync();
        Assert.Equal("list", models.GetProperty("object").GetString());

        Assert.Equal(2, stub.RequestCount);
    }

    // -- base URL resolution (lazy lifecycle hook) -------------------------------------

    [Fact]
    public async Task BaseUrlResolver_IsConsultedPerCall_LazyStartHook()
    {
        var stub = new FakeSidecarStub();
        var client = new VoiceSidecarClient(async _ =>
        {
            await Task.Yield();
            return Base;
        }, stub);

        await client.GetHealthAsync();
        await client.GetHealthAsync();
        Assert.Equal(2, stub.RequestCount); // resolver runs per call (host may move ports)
    }

    /// <summary>HttpContent that records whether it was disposed (m8 regression).</summary>
    private sealed class TrackingHttpContent : HttpContent
    {
        public bool Disposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.CompletedTask;

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}