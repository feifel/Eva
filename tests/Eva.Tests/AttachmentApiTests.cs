using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Eva.Backend.Services.Attachments;
using Microsoft.Extensions.DependencyInjection;

namespace Eva.Tests;

/// <summary>
/// Wave 2a API surface through the real host (§5.2/§5.4, CR 2026-12-25): the attachment
/// list, ● record → audio attachment, 📷 screenshot → image attachment, ◎ bullseye rings
/// + pick, the mic-owner 409s and the §9 origin guard. The host runs the fake audio /
/// synthetic screen providers (EvaApiFactory), so nothing touches hardware (§13).
///
/// NOTE: the attachment store is a per-host singleton shared by the whole eva-api
/// collection — these tests therefore never assert on GLOBAL list state (counts), only
/// on their own items.
/// </summary>
[Collection("eva-api")]
public sealed class AttachmentApiTests(EvaApiFactory factory)
{
    private HttpClient Client => factory.CreateClient();

    // -- attachment list (§5.2) ---------------------------------------------------------------

    [Fact]
    public async Task Text_Attach_List_Delete_RoundTrip()
    {
        using var client = factory.CreateClient();

        using var add = await client.PostAsJsonAsync("/api/attachments/text", new { text = "wave 2a text attachment" });
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);
        var created = await add.Content.ReadFromJsonAsync<JsonElement>();
        var id = created.GetProperty("id").GetString()!;
        Assert.Equal("text", created.GetProperty("kind").GetString());
        Assert.Equal("clipboard", created.GetProperty("source").GetString());
        Assert.Equal(Encoding.UTF8.GetByteCount("wave 2a text attachment"), created.GetProperty("sizeBytes").GetInt32());

        var list = await client.GetFromJsonAsync<JsonElement>("/api/attachments");
        Assert.Equal(JsonValueKind.Array, list.ValueKind);
        var hit = list.EnumerateArray().FirstOrDefault(a => a.GetProperty("id").GetString() == id);
        Assert.True(hit.ValueKind != JsonValueKind.Undefined, "the new attachment is listed");
        // metadata only — no byte-bearing field ever rides the list
        foreach (var property in hit.EnumerateObject())
            Assert.DoesNotContain(property.Name.ToLowerInvariant(), new[] { "data", "bytes", "base64", "wav", "png" });

        using var removed = await client.DeleteAsync($"/api/attachments/{id}");
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        using var again = await client.DeleteAsync($"/api/attachments/{id}");
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
    }

    [Theory]
    [InlineData("""{"text":""}""")]
    [InlineData("""{"text":"   "}""")]
    [InlineData("{}")]
    [InlineData("not json")]
    public async Task Text_MalformedOrEmpty_IsBadRequest(string body)
    {
        using var client = factory.CreateClient();
        using var content = new StringContent(body, Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("/api/attachments/text", content);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Text_OverTheCap_IsAnHonestBadRequest()
    {
        using var client = factory.CreateClient();
        var over = new string('x', 256 * 1024 + 1); // attachments:maxTextKb default 256

        using var response = await client.PostAsJsonAsync("/api/attachments/text", new { text = over });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("limit", await response.Content.ReadAsStringAsync());
    }

    // -- ● record (§5.4) ------------------------------------------------------------------------

    [Fact]
    public async Task Record_StartStop_FilesAnAudioAttachment_NeverPersistsIt()
    {
        using var client = factory.CreateClient();

        using var start = await client.PostAsync("/api/recordings/start", null);
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        var started = await start.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(started.GetProperty("recording").GetBoolean());
        Assert.Equal(900, started.GetProperty("maxSeconds").GetInt32());

        // the red ● state endpoints agree
        var state = await client.GetFromJsonAsync<JsonElement>("/api/recordings/state");
        Assert.True(state.GetProperty("recording").GetBoolean());

        using var stop = await client.PostAsync("/api/recordings/stop", null);
        Assert.Equal(HttpStatusCode.Created, stop.StatusCode);
        var filed = await stop.Content.ReadFromJsonAsync<JsonElement>();
        var id = filed.GetProperty("id").GetString()!;
        Assert.Equal("audio", filed.GetProperty("kind").GetString());
        Assert.Equal("record", filed.GetProperty("source").GetString());
        // the fake provider synthesizes 2 s of 16 kHz mono → 44-byte header + 64 000 PCM bytes
        Assert.Equal(WavSize, filed.GetProperty("sizeBytes").GetInt32());

        var list = await client.GetFromJsonAsync<JsonElement>("/api/attachments");
        Assert.Contains(list.EnumerateArray(), a => a.GetProperty("id").GetString() == id);

        var stateAfter = await client.GetFromJsonAsync<JsonElement>("/api/recordings/state");
        Assert.False(stateAfter.GetProperty("recording").GetBoolean());

        // a second stop is a strict 409 — exactly one path files the attachment
        using var stopAgain = await client.PostAsync("/api/recordings/stop", null);
        Assert.Equal(HttpStatusCode.Conflict, stopAgain.StatusCode);

        // §6.1: the clip lived in RAM only — no RIFF/WAV bytes anywhere under the test root
        await AssertNoBytesUnderAsync(factory.Root, "RIFF");
        await AssertNoBytesUnderAsync(factory.Root, "iVBORw0KGgo");
    }

    [Fact]
    public async Task Record_SecondStart_IsAConflict()
    {
        using var client = factory.CreateClient();
        using var start = await client.PostAsync("/api/recordings/start", null);
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);

        using var again = await client.PostAsync("/api/recordings/start", null);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);

        using var stop = await client.PostAsync("/api/recordings/stop", null);
        Assert.Equal(HttpStatusCode.Created, stop.StatusCode);
    }

    [Fact]
    public async Task RecordAndBullseye_OneMicOwner_EachWaysConflict()
    {
        using var client = factory.CreateClient();

        // record active → bullseye start 409
        using var start = await client.PostAsync("/api/recordings/start", null);
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        using var bullseye = await client.PostAsync("/api/bullseye/start", null);
        Assert.Equal(HttpStatusCode.Conflict, bullseye.StatusCode);
        using var stop = await client.PostAsync("/api/recordings/stop", null);
        Assert.Equal(HttpStatusCode.Created, stop.StatusCode);

        // bullseye active → record start 409
        using var bullseyeOn = await client.PostAsync("/api/bullseye/start", null);
        Assert.Equal(HttpStatusCode.OK, bullseyeOn.StatusCode);
        using var record = await client.PostAsync("/api/recordings/start", null);
        Assert.Equal(HttpStatusCode.Conflict, record.StatusCode);
        var state = await client.GetFromJsonAsync<JsonElement>("/api/recordings/state");
        Assert.True(state.GetProperty("bullseyeActive").GetBoolean());
        using var bullseyeOff = await client.PostAsync("/api/bullseye/stop", null);
        Assert.Equal(HttpStatusCode.OK, bullseyeOff.StatusCode);
    }

    // -- 📷 screenshot (§5.2) ---------------------------------------------------------------------

    [Fact]
    public async Task Screenshot_FilesAnImageAttachment_MetadataOnly()
    {
        using var client = factory.CreateClient();

        using var response = await client.PostAsync("/api/capture/screenshot", null);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("iVBOR", body); // metadata only — the pixels stay in the backend
        var filed = JsonDocument.Parse(body).RootElement;
        var id = filed.GetProperty("id").GetString()!;
        Assert.Equal("image", filed.GetProperty("kind").GetString());
        Assert.Equal("screenshot", filed.GetProperty("source").GetString());
        // User-facing endpoint passes NativeLongEdge (§16, 2026-12-26): the synthetic
        // 1600x900 frame is filed at NATIVE resolution, not downscaled to 1024.
        Assert.Equal(1600, filed.GetProperty("width").GetInt32());
        Assert.Equal(900, filed.GetProperty("height").GetInt32());

        var list = await client.GetFromJsonAsync<JsonElement>("/api/attachments");
        Assert.Contains(list.EnumerateArray(), a => a.GetProperty("id").GetString() == id);

        await AssertNoBytesUnderAsync(factory.Root, "iVBORw0KGgo");
        await AssertNoBytesUnderAsync(factory.Root, "RIFF");
    }

    // -- ◎ bullseye (§5.4 rings + cache + pick) ----------------------------------------------------

    [Fact]
    public async Task Bullseye_Start_CacheGrows_PickFilesAttachments_StopKeepsCache()
    {
        using var client = factory.CreateClient();

        using var start = await client.PostAsync("/api/bullseye/start", null);
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        Assert.True((await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("active").GetBoolean());

        // the loops fill fast: the fake mic streams a 2 s session immediately and the
        // synthetic screen provider captures on the first tick (t=0).
        JsonElement audioId = default;
        JsonElement imageId = default;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline && (audioId.ValueKind == JsonValueKind.Undefined || imageId.ValueKind == JsonValueKind.Undefined))
        {
            var cache = await client.GetFromJsonAsync<JsonElement>("/api/bullseye/cache");
            foreach (var item in cache.EnumerateArray())
            {
                var kind = item.GetProperty("kind").GetString();
                if (kind == "audio" && audioId.ValueKind == JsonValueKind.Undefined)
                    audioId = item.GetProperty("id");
                if (kind == "image" && imageId.ValueKind == JsonValueKind.Undefined)
                    imageId = item.GetProperty("id");
            }

            if (audioId.ValueKind == JsonValueKind.Undefined || imageId.ValueKind == JsonValueKind.Undefined)
                await Task.Delay(250);
        }

        Assert.True(audioId.ValueKind != JsonValueKind.Undefined, "the audio ring shows up in the cache");
        Assert.True(imageId.ValueKind != JsonValueKind.Undefined, "the screenshot ring shows up in the cache");

        // cache rows carry id/kind/createdAt/ageSeconds/sizeBytes (+ duration for audio)
        var cacheRows = await client.GetFromJsonAsync<JsonElement>("/api/bullseye/cache");
        foreach (var item in cacheRows.EnumerateArray())
        {
            Assert.True(item.TryGetProperty("id", out _));
            Assert.True(item.TryGetProperty("kind", out _));
            Assert.True(item.TryGetProperty("createdAt", out _));
            Assert.True(item.TryGetProperty("ageSeconds", out _));
            Assert.True(item.TryGetProperty("sizeBytes", out _));
        }

        // pick audio → attachment (source cache-pick); pick image → attachment
        using var pickAudio = await client.PostAsJsonAsync("/api/bullseye/pick", new { id = audioId.GetString() });
        Assert.Equal(HttpStatusCode.Created, pickAudio.StatusCode);
        var pickedAudio = await pickAudio.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("audio", pickedAudio.GetProperty("kind").GetString());
        Assert.Equal("cache-pick", pickedAudio.GetProperty("source").GetString());

        using var pickImage = await client.PostAsJsonAsync("/api/bullseye/pick", new { id = imageId.GetString() });
        Assert.Equal(HttpStatusCode.Created, pickImage.StatusCode);
        var pickedImage = await pickImage.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("image", pickedImage.GetProperty("kind").GetString());
        Assert.Equal("cache-pick", pickedImage.GetProperty("source").GetString());

        var list = await client.GetFromJsonAsync<JsonElement>("/api/attachments");
        Assert.Contains(list.EnumerateArray(),
            a => a.GetProperty("id").GetString() == pickedAudio.GetProperty("id").GetString());
        Assert.Contains(list.EnumerateArray(),
            a => a.GetProperty("id").GetString() == pickedImage.GetProperty("id").GetString());

        // unknown id → 404; missing id → 400; empty pick is impossible (the ring item
        // only exists once audio is cached — the 409 branch is covered at unit level).
        using var unknown = await client.PostAsJsonAsync("/api/bullseye/pick", new { id = "nope" });
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using var missing = await client.PostAsJsonAsync("/api/bullseye/pick", new { });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);

        // stop → the rings KEEP their contents for pick-from-cache (RAM-only either way)
        using var stop = await client.PostAsync("/api/bullseye/stop", null);
        Assert.Equal(HttpStatusCode.OK, stop.StatusCode);
        Assert.False((await stop.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("active").GetBoolean());
        var cacheAfter = await client.GetFromJsonAsync<JsonElement>("/api/bullseye/cache");
        Assert.Equal(JsonValueKind.Array, cacheAfter.ValueKind);

        // §6.1: rings + picks lived in RAM only
        await AssertNoBytesUnderAsync(factory.Root, "RIFF");
        await AssertNoBytesUnderAsync(factory.Root, "iVBORw0KGgo");
    }

    [Fact]
    public async Task Bullseye_StartIsIdempotent_StopWithoutStartIsANoOp()
    {
        using var client = factory.CreateClient();
        using var first = await client.PostAsync("/api/bullseye/start", null);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var second = await client.PostAsync("/api/bullseye/start", null);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        using var stop = await client.PostAsync("/api/bullseye/stop", null);
        Assert.Equal(HttpStatusCode.OK, stop.StatusCode);
        using var stopAgain = await client.PostAsync("/api/bullseye/stop", null);
        Assert.Equal(HttpStatusCode.OK, stopAgain.StatusCode);
    }

    /// <summary>
    /// Live-test regression (2026-12-25, symptom 2): the ◎ ring retains RAW PCM, but Pick
    /// filed it HEADERLESS — ▾ "Speech to text" on a cached item answered 400 "could not
    /// decode audio (not a supported WAV/PCM file)" from the sidecar. The pick must
    /// re-header the snapshot (PcmRing's contract), so a cached item transcribes exactly
    /// like a ● recording. The fake mic streams an audible tone → not silent either.
    /// </summary>
    [Fact]
    public async Task Bullseye_PickAudio_IsAWav_TranscribesLikeARecording()
    {
        using var client = factory.CreateClient();

        using var start = await client.PostAsync("/api/bullseye/start", null);
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);

        // the fake mic streams a 2 s tone session immediately — wait for the audio row
        string? audioId = null;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline && audioId is null)
        {
            var cache = await client.GetFromJsonAsync<JsonElement>("/api/bullseye/cache");
            foreach (var item in cache.EnumerateArray())
                if (item.GetProperty("kind").GetString() == "audio")
                    audioId = item.GetProperty("id").GetString();
            if (audioId is null)
                await Task.Delay(250);
        }
        Assert.True(audioId is not null, "the audio ring shows up in the cache");

        using var pick = await client.PostAsJsonAsync("/api/bullseye/pick", new { id = audioId });
        Assert.Equal(HttpStatusCode.Created, pick.StatusCode);
        var picked = await pick.Content.ReadFromJsonAsync<JsonElement>();
        var attachmentId = picked.GetProperty("id").GetString()!;
        Assert.Equal("audio", picked.GetProperty("kind").GetString());
        Assert.Equal("cache-pick", picked.GetProperty("source").GetString());

        // THE FIX'S PROOF: the picked attachment transcribes (pre-fix: 400 undecodable)
        using var transcribe = await client.PostAsync($"/api/attachments/{attachmentId}/transcribe", null);
        Assert.Equal(HttpStatusCode.OK, transcribe.StatusCode);
        var body = await transcribe.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("fake sidecar transcript", body.GetProperty("text").GetString());
        Assert.False(body.GetProperty("silent").GetBoolean()); // the fixture tone is audible

        // clean up the mic owner + the attachment (never assert on global list state)
        using var stop = await client.PostAsync("/api/bullseye/stop", null);
        Assert.Equal(HttpStatusCode.OK, stop.StatusCode);
        using var delete = await client.DeleteAsync($"/api/attachments/{attachmentId}");
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
    }

    // -- ▾ "Speech to text" seam (Wave 10, §5.2): on-demand STT of an audio attachment ----------

    [Fact]
    public async Task Transcribe_AudioAttachment_ReturnsTheSidecarTranscript_RamOnly()
    {
        using var client = factory.CreateClient();

        // file an audio attachment through the normal ● record flow (fake provider +
        // fake sidecar — EvaApiFactory), then transcribe it through the new seam
        using var start = await client.PostAsync("/api/recordings/start", null);
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        using var stop = await client.PostAsync("/api/recordings/stop", null);
        Assert.Equal(HttpStatusCode.Created, stop.StatusCode);
        var id = (await stop.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        using var response = await client.PostAsync($"/api/attachments/{id}/transcribe", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("fake sidecar transcript", body.GetProperty("text").GetString()); // FakeSidecarStub default
        Assert.Equal("en", body.GetProperty("language").GetString()); // shared voice language (2026-12-31)
        Assert.Equal(1.23, body.GetProperty("duration_s").GetDouble());
        // Additive honesty field (2026-12-25): the ● recording of an AUDIBLE fake capture
        // is never flagged silent — the flag exists so a SILENT capture can say so.
        Assert.False(body.GetProperty("silent").GetBoolean());

        // the attachment list is untouched — transcription is non-destructive (§5.2)
        var list = await client.GetFromJsonAsync<JsonElement>("/api/attachments");
        Assert.Contains(list.EnumerateArray(), a => a.GetProperty("id").GetString() == id);

        // §6.1: the transcript path never persists the audio bytes either
        await AssertNoBytesUnderAsync(factory.Root, "RIFF");
    }

    [Fact]
    public async Task Transcribe_NonAudioAttachment_IsAnHonestBadRequest()
    {
        using var client = factory.CreateClient();

        using var add = await client.PostAsJsonAsync("/api/attachments/text", new { text = "not audio" });
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);
        var id = (await add.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        using var response = await client.PostAsync($"/api/attachments/{id}/transcribe", null);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("not audio", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Transcribe_UnknownAttachment_IsNotFound()
    {
        using var client = factory.CreateClient();

        using var response = await client.PostAsync("/api/attachments/no-such-id/transcribe", null);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Transcribe_ZeroByteAudio_IsAnHonestBadRequest_NeverA500()
    {
        // Review NIT-3: feeding 0 bytes to the sidecar threw ArgumentException inside
        // VoiceSidecarClient → unhandled 500. The honest shape is the 400 the
        // /voice/transcribe path answers for empty audio.
        using var client = factory.CreateClient();

        var store = factory.Services.GetRequiredService<AttachmentStore>();
        var item = store.Add(AttachmentKind.Audio, Array.Empty<byte>(), AttachmentSource.Record);

        using var response = await client.PostAsync($"/api/attachments/{item.Id}/transcribe", null);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("empty", await response.Content.ReadAsStringAsync());
    }

    // -- ⬇ download (user request 2026-12-25) ------------------------------------------------------

    [Fact]
    public async Task Download_TextAttachment_ServesTheBytesWithAttachmentHeaders()
    {
        using var client = factory.CreateClient();
        const string text = "download-leg payload ✓";

        using var add = await client.PostAsJsonAsync("/api/attachments/text", new { text });
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);
        var created = await add.Content.ReadFromJsonAsync<JsonElement>();
        var id = created.GetProperty("id").GetString()!;

        using var response = await client.GetAsync($"/api/attachments/{id}/download");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/plain", response.Content.Headers.ContentType!.MediaType);
        var disposition = response.Content.Headers.ContentDisposition!;
        Assert.Equal("attachment", disposition.DispositionType);
        Assert.Equal($"eva-text-{id}.txt", disposition.FileName);

        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(text, body);

        // §6.1: the download serves RAM bytes — it persists nothing backend-side.
        await AssertNoBytesUnderAsync(factory.Root, "download-leg");
    }

    [Fact]
    public async Task Download_AudioAttachment_ServesTheWavBytes()
    {
        using var client = factory.CreateClient();

        using var start = await client.PostAsync("/api/recordings/start", null);
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        using var stop = await client.PostAsync("/api/recordings/stop", null);
        Assert.Equal(HttpStatusCode.Created, stop.StatusCode);
        var filed = await stop.Content.ReadFromJsonAsync<JsonElement>();
        var id = filed.GetProperty("id").GetString()!;

        using var response = await client.GetAsync($"/api/attachments/{id}/download");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("audio/wav", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal($"eva-audio-{id}.wav",
            response.Content.Headers.ContentDisposition!.FileName);

        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(WavSize, bytes.Length);
        // the RIFF/WAVE magic survives the round trip (the download IS the stored bytes)
        Assert.Equal("RIFF", Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(bytes, 8, 4));
    }

    [Fact]
    public async Task Download_ImageAttachment_ServesThePngBytes()
    {
        using var client = factory.CreateClient();

        using var shot = await client.PostAsync("/api/capture/screenshot", null);
        Assert.Equal(HttpStatusCode.Created, shot.StatusCode);
        var filed = await shot.Content.ReadFromJsonAsync<JsonElement>();
        var id = filed.GetProperty("id").GetString()!;

        using var response = await client.GetAsync($"/api/attachments/{id}/download");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/png", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal($"eva-image-{id}.png",
            response.Content.Headers.ContentDisposition!.FileName);

        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.True(bytes.Length > 100); // a real 1024×576 PNG — not an empty stub
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, bytes.Take(4)); // PNG magic
    }

    [Fact]
    public async Task Download_UnknownId_Is404()
    {
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/api/attachments/no-such-id/download");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // -- §9 origin guard + state fold-in ----------------------------------------------------------

    [Theory]
    [InlineData("GET", "/api/attachments")]
    [InlineData("GET", "/api/attachments/abc/download")]
    [InlineData("DELETE", "/api/attachments/abc")]
    [InlineData("POST", "/api/attachments/text")]
    [InlineData("POST", "/api/attachments/abc/transcribe")]
    [InlineData("POST", "/api/recordings/start")]
    [InlineData("POST", "/api/recordings/stop")]
    [InlineData("GET", "/api/recordings/state")]
    [InlineData("POST", "/api/capture/screenshot")]
    [InlineData("POST", "/api/bullseye/start")]
    [InlineData("POST", "/api/bullseye/stop")]
    [InlineData("GET", "/api/bullseye/cache")]
    [InlineData("POST", "/api/bullseye/pick")]
    public async Task Wave2aRoutes_RejectForeignOrigins(string method, string path)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        request.Headers.Add("Origin", "http://evil.example");
        if (method == "POST")
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");

        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task State_CarriesTheRecordingsBlockAdditively()
    {
        using var client = factory.CreateClient();
        var state = await client.GetFromJsonAsync<JsonElement>("/api/state");

        // the legacy Phase-4/5 flags are untouched (additive wave)
        Assert.True(state.GetProperty("recording").TryGetProperty("screenRecording", out _));
        Assert.True(state.GetProperty("recording").TryGetProperty("audioRecording", out _));

        var recordings = state.GetProperty("recordings");
        Assert.False(recordings.GetProperty("recording").GetBoolean());
        Assert.Equal(900, recordings.GetProperty("maxSeconds").GetInt32());
        Assert.False(recordings.GetProperty("bullseyeActive").GetBoolean());
    }

    // -- helpers ----------------------------------------------------------------------------------

    private const int WavSize = 44 + 2 * 16_000 * 2; // fake: 2 s × 16 kHz mono × 16-bit + header

    /// <summary>§6.1 assertion: the magic bytes (raw or base64) appear in NO file under root.
    /// §6.1 carve-out: the request pipeline's attachments folder is the designated home of
    /// explicitly persisted attachments (Wave 4-prep / §6.10) — excluded, same as
    /// CaptureApiTests; the recording/capture flows themselves still write nothing to disk.</summary>
    private static async Task AssertNoBytesUnderAsync(string root, string needle)
    {
        var raw = Encoding.Latin1.GetBytes(needle);
        Assert.NotEmpty(raw);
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
            var bytes = copy.ToArray().AsSpan();
            Assert.True(bytes.IndexOf(raw) < 0, $"capture bytes in {file}");
            scanned++;
        }

        Assert.True(scanned > 0);
    }
}
