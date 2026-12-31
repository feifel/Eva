using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Eva.Backend.Api;
using Eva.Backend.Services.Voice;
using Microsoft.Extensions.DependencyInjection;

namespace Eva.Tests;

/// <summary>
/// /api/voice endpoints through the real host (shared <see cref="EvaApiFactory"/> —
/// sidecar HTTP is stubbed in-memory, microphone capture is the fake provider,
/// playback reports "no player": §13 MockProvider discipline, no processes).
/// Covers the Talk flow endpoints (§5.2), the upload path, state for UI indicators
/// and the Read-aloud endpoint (`/api/voice/speak`; the §5.3 template that
/// drove it is retired) incl. play=false WAV passthrough.
/// </summary>
[Collection("eva-api")]
public sealed class VoiceApiTests
{
    private readonly EvaApiFactory _factory;
    private readonly HttpClient _client;

    public VoiceApiTests(EvaApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private static MultipartFormDataContent WavForm(byte[]? wav = null, string? language = null)
    {
        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(wav ?? FakeSidecarStub.BuildToneWav(16000, 0.5)),
            "file", "audio.wav");
        if (language is not null)
            form.Add(new StringContent(language), "language");
        return form;
    }

    /// <summary>
    /// Regression guard for the factory wiring: the voice test doubles MUST be the
    /// ones in the host's DI. (WithWebHostBuilder() returns a new derived factory —
    /// ignoring its return value silently drops the configuration, and every test
    /// then hits the real sidecar.)
    /// </summary>
    [Fact]
    public void Stubs_AreWiredIntoHostServices()
    {
        var playback = _factory.Services.GetRequiredService<IAudioPlayback>();
        var client = _factory.Services.GetRequiredService<VoiceSidecarClient>();
        var host = _factory.Services.GetRequiredService<IVoiceSidecarHost>();
        Assert.IsType<NoAudioPlayback>(playback);
        Assert.Same(_factory.SidecarHost, host);
        Assert.NotNull(client);
    }

    /// <summary>Leave no recording armed on the shared fake provider.</summary>
    private async Task EnsureNotRecordingAsync()
    {
        var response = await _client.PostAsync("/api/voice/record/stop", content: null);
        // 200 (stopped) or 409 (wasn't recording) — both fine as cleanup.
        Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict);
    }

    /// <summary>
    /// QA-MINOR-1 (review round): the §6.5/sidecar error contract is an OBJECT —
    /// {"error": {"message", "type"}} — asserts the shape AND returns the message.
    /// </summary>
    private static async Task<string> ReadErrorAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal(JsonValueKind.Object, error.ValueKind); // object, not a bare string
        var message = error.GetProperty("message").GetString() ?? string.Empty;
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("type").GetString()));
        return message;
    }

    // -- state ---------------------------------------------------------------------

    [Fact]
    public async Task State_ReportsDefaultsAndSidecarStatus()
    {
        var state = await _client.GetFromJsonAsync<VoiceStateDto>("/api/voice/state");
        Assert.NotNull(state);
        Assert.False(state!.Recording);
        Assert.True(state.SidecarRunning); // stub host
        Assert.Equal("nina", state.DefaultVoice); // default voice (2026-12-31: nina)
        Assert.Equal("en", state.DefaultLanguage); // 2026-12-31 default: en
    }

    // -- shared voice language (2026-12-31) ----------------------------------------------

    [Fact]
    public async Task Settings_VoiceLanguageAndName_ChangeSttAndTtsLive_AndRejectJunk()
    {
        Task<HttpResponseMessage> Put(string key, string value) =>
            _client.PutAsJsonAsync("/api/settings", new Dictionary<string, string> { [key] = value });
        try
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await Put("voiceLanguage", "klingon")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Put("voiceName", "darth")).StatusCode);

            Assert.Equal(HttpStatusCode.OK, (await Put("voiceLanguage", " DE ")).StatusCode);
            var state = await _client.GetFromJsonAsync<VoiceStateDto>("/api/voice/state");
            Assert.Equal("de", state!.DefaultLanguage);
            Assert.Equal("nina", state.DefaultVoice); // choosing Deutsch does NOT change the voice

            Assert.Equal(HttpStatusCode.OK, (await Put("voiceName", " Omar ")).StatusCode);
            state = await _client.GetFromJsonAsync<VoiceStateDto>("/api/voice/state");
            Assert.Equal("omar", state!.DefaultVoice);

            // STT upload without an explicit language follows the shared language ...
            using var upload = await _client.PostAsync("/api/voice/transcribe", WavForm());
            using var doc = JsonDocument.Parse(await upload.Content.ReadAsStringAsync());
            Assert.Equal("de", doc.RootElement.GetProperty("language").GetString());

            // ... TTS follows language + chosen voice; explicit per-request values still win.
            var speak = await _client.PostAsJsonAsync("/api/voice/speak", new { input = "Hallo", play = false });
            Assert.Equal("de", speak.Headers.GetValues("X-Language").Single());
            Assert.Equal("omar", speak.Headers.GetValues("X-Voice").Single());
            var explicitEn = await _client.PostAsJsonAsync("/api/voice/speak",
                new { input = "Hello", language = "en", voice = "jon", play = false });
            Assert.Equal(("en", "jon"), (explicitEn.Headers.GetValues("X-Language").Single(),
                explicitEn.Headers.GetValues("X-Voice").Single()));

            // blank voiceName = back to the default
            Assert.Equal(HttpStatusCode.OK, (await Put("voiceName", "")).StatusCode);
            state = await _client.GetFromJsonAsync<VoiceStateDto>("/api/voice/state");
            Assert.Equal("nina", state!.DefaultVoice);
        }
        finally
        {
            await Put("voiceLanguage", "en");
            await Put("voiceName", "");
        }
    }

    // -- Talk flow (§5.2) -------------------------------------------------------------

    [Fact]
    public async Task RecordStartStop_FullTalkFlow_ReturnsTranscript()
    {
        _factory.SidecarStub.Responder = null; // default contract answers

        var start = await _client.PostAsJsonAsync("/api/voice/record/start", new { });
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        var startDto = await start.Content.ReadFromJsonAsync<VoiceRecordStartDto>();
        Assert.True(startDto!.Recording);
        Assert.Equal(120, startDto.MaxDurationSeconds);

        var state = await _client.GetFromJsonAsync<VoiceStateDto>("/api/voice/state");
        Assert.True(state!.Recording); // indicator for the widget dot

        var stop = await _client.PostAsync("/api/voice/record/stop", content: null);
        Assert.Equal(HttpStatusCode.OK, stop.StatusCode);
        var transcript = await stop.Content.ReadFromJsonAsync<TranscriptionResult>();
        Assert.Equal("fake sidecar transcript", transcript!.Text);
        Assert.Equal("en", transcript.Language); // shared voice language (2026-12-31)
        Assert.Equal(1.23, transcript.DurationSeconds);

        var after = await _client.GetFromJsonAsync<VoiceStateDto>("/api/voice/state");
        Assert.False(after!.Recording);

        await EnsureNotRecordingAsync();
    }

    [Fact]
    public async Task RecordStart_DoubleStart_Is409()
    {
        await _client.PostAsync("/api/voice/record/start", content: null);
        try
        {
            var second = await _client.PostAsync("/api/voice/record/start", content: null);
            Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
            var message = await ReadErrorAsync(second);
            Assert.Contains("already", message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await EnsureNotRecordingAsync();
        }
    }

    [Fact]
    public async Task RecordStop_WithoutStart_Is409()
    {
        await EnsureNotRecordingAsync(); // idempotent cleanup from any previous test
        var stop = await _client.PostAsync("/api/voice/record/stop", content: null);
        Assert.Equal(HttpStatusCode.Conflict, stop.StatusCode);
    }

    /// <summary>
    /// m10 (§6.5 "configurable"): record/start accepts an optional `language` body;
    /// it selects the STT language for the stop transcription (the stub echoes it).
    /// </summary>
    [Fact]
    public async Task RecordStart_WithLanguage_SelectsSttLanguageForStop()
    {
        _factory.SidecarStub.Responder = null;
        var start = await _client.PostAsJsonAsync("/api/voice/record/start", new { language = "de" });
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        try
        {
            var stop = await _client.PostAsync("/api/voice/record/stop", content: null);
            Assert.Equal(HttpStatusCode.OK, stop.StatusCode);
            var transcript = await stop.Content.ReadFromJsonAsync<TranscriptionResult>();
            Assert.Equal("de", transcript!.Language);
        }
        finally
        {
            await EnsureNotRecordingAsync();
        }
    }

    [Fact]
    public async Task RecordStart_UnsupportedLanguage_Is400_ObjectShape()
    {
        var response = await _client.PostAsJsonAsync("/api/voice/record/start", new { language = "fr" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var message = await ReadErrorAsync(response); // also asserts the object shape
        Assert.Contains("fr", message);
    }

    // -- upload path ------------------------------------------------------------------

    [Fact]
    public async Task Transcribe_Upload_ReturnsContractShape()
    {
        using var form = WavForm();
        var response = await _client.PostAsync("/api/voice/transcribe", form);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // Raw JSON: the sidecar contract shape (duration_s, not durationSeconds).
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.Equal("fake sidecar transcript", root.GetProperty("text").GetString());
        Assert.Equal("en", root.GetProperty("language").GetString()); // shared voice language (2026-12-31)
        Assert.Equal(1.23, root.GetProperty("duration_s").GetDouble());
    }

    [Fact]
    public async Task Transcribe_WithGermanLanguage_IsForwarded()
    {
        _factory.SidecarStub.Responder = (_, _) => FakeSidecarStub.Json(HttpStatusCode.OK, new
        {
            text = "Deterministischer Testtext.",
            language = "de",
            duration_s = 0.5,
        });
        try
        {
            using var form = WavForm(language: "de");
            var response = await _client.PostAsync("/api/voice/transcribe", form);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var result = await response.Content.ReadFromJsonAsync<TranscriptionResult>();
            Assert.Equal("de", result!.Language);
        }
        finally
        {
            _factory.SidecarStub.Responder = null;
        }
    }

    [Fact]
    public async Task Transcribe_MissingFile_Is400()
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent("en"), "language"); // no 'file' part
        var response = await _client.PostAsync("/api/voice/transcribe", form);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Transcribe_UnsupportedLanguage_Is400()
    {
        using var form = WavForm(language: "fr");
        var response = await _client.PostAsync("/api/voice/transcribe", form);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var message = await ReadErrorAsync(response);
        Assert.Contains("fr", message);
    }

    // -- Read-aloud (/api/voice/speak) ----------------------------------------------------

    [Fact]
    public async Task Speak_PlayFalse_ReturnsWavPassthrough()
    {
        var response = await _client.PostAsJsonAsync("/api/voice/speak", new
        {
            input = "Hello from the Eva read-aloud test.",
            play = false,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("audio/wav", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("24000", response.Headers.GetValues("X-Sample-Rate").Single());

        var wav = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(FakeSidecarStub.FakeWav, wav); // stub's synthesized WAV passed through
    }

    [Fact]
    public async Task Speak_GermanVoice_IsSelectable()
    {
        var response = await _client.PostAsJsonAsync("/api/voice/speak", new
        {
            input = "Guten Tag, ich bin Eva.",
            voice = "omar",
            language = "de",
            play = false,
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("omar", response.Headers.GetValues("X-Voice").Single());
        Assert.Equal("de", response.Headers.GetValues("X-Language").Single());
    }

    [Fact]
    public async Task Speak_PlayTrue_NoPlayer_Is503()
    {
        // NoAudioPlayback stub → "no audio playback tool" → clean 503, not a 500.
        var response = await _client.PostAsJsonAsync("/api/voice/speak", new
        {
            input = "This would be spoken.",
            play = true,
        });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Speak_EmptyInput_Is400(string input)
    {
        var response = await _client.PostAsJsonAsync("/api/voice/speak", new { input, play = false });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Speak_UnknownVoice_Is400()
    {
        var response = await _client.PostAsJsonAsync("/api/voice/speak",
            new { input = "hi", voice = "nope", play = false });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Speak_SpeedOutOfRange_Is400()
    {
        var response = await _client.PostAsJsonAsync("/api/voice/speak",
            new { input = "hi", speed = 5.0, play = false });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Speak_Sidecar4xx_IsMappedTo400()
    {
        _factory.SidecarStub.Responder = (_, _) =>
            FakeSidecarStub.Error(HttpStatusCode.BadRequest, "unsupported voice 'nope'");
        try
        {
            var response = await _client.PostAsJsonAsync("/api/voice/speak",
                new { input = "hi", play = false });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var message = await ReadErrorAsync(response);
            Assert.Contains("unsupported voice", message);
        }
        finally
        {
            _factory.SidecarStub.Responder = null;
        }
    }

    /// <summary>
    /// QA-MINOR-1 (review round): backend-emitted voice errors use the §6.5 OBJECT
    /// shape {"error": {"message", "type"}} — previously a bare string. The 503
    /// path (no playback tool) is asserted here too since it is backend-emitted.
    /// </summary>
    [Fact]
    public async Task Errors_UseContractObjectShape_MessageAndType()
    {
        // 409 — backend-emitted conflict.
        await _client.PostAsync("/api/voice/record/start", content: null);
        try
        {
            var conflict = await _client.PostAsync("/api/voice/record/start", content: null);
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            var message = await ReadErrorAsync(conflict);
            Assert.Contains("already", message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await EnsureNotRecordingAsync();
        }

        // 503 — backend-emitted service-unavailable (NoAudioPlayback stub).
        var unavailable = await _client.PostAsJsonAsync("/api/voice/speak",
            new { input = "hi", play = true });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        using (var doc = JsonDocument.Parse(await unavailable.Content.ReadAsStringAsync()))
        {
            var error = doc.RootElement.GetProperty("error");
            Assert.Equal(JsonValueKind.Object, error.ValueKind);
            Assert.Equal("service_unavailable_error", error.GetProperty("type").GetString());
            Assert.Contains("voice sidecar unavailable", error.GetProperty("message").GetString()!);
        }
    }
}