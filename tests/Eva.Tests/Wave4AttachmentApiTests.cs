using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Eva.Backend.Api;
using Eva.Backend.Services.Llm;
using Eva.Backend.Services.Requests;
using Microsoft.Extensions.DependencyInjection;

namespace Eva.Tests;

/// <summary>
/// Wave 4-prep (CR 2026-12-25) API surface through the real hermetic host
/// (shared <see cref="EvaApiFactory"/>, MockProvider default — no models, §13):
/// <list type="bullet">
///   <item>chat turns that consume RAM attachment-list ids (§5.2/§6.1);</item>
///   <item>POST /api/llm/refine — bounds, 400 shapes, ids-not-consumed;</item>
///   <item>quick-add with attachment ids — text into the body, images persisted
///     with the TodoFollowUp request (the explicit user-attached exception to
///     §6.1), audio/unknown rejected;</item>
///   <item>GET /api/requests/counts — the §5.6 backlog-per-task-type shape.</item>
/// </list>
/// The host is shared with other collection members — every assertion is scoped to
/// the ids this file created, never global list state (AttachmentApiTests rule).
/// </summary>
[Collection("eva-api")]
public sealed class Wave4AttachmentApiTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private readonly EvaApiFactory _factory;
    private readonly HttpClient _client;

    public Wave4AttachmentApiTests(EvaApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    // -- helpers ---------------------------------------------------------------------------------

    /// <summary>Adds a text attachment to the RAM list; returns its id.</summary>
    private async Task<string> AddTextAttachmentAsync(string text)
    {
        using var response = await _client.PostAsJsonAsync("/api/attachments/text", new { text });
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("id").GetString()!;
    }

    /// <summary>📷 screenshot into the attachment list (synthetic provider — hermetic).</summary>
    private async Task<string> CaptureScreenshotAsync()
    {
        using var response = await _client.PostAsync("/api/capture/screenshot", null);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("id").GetString()!;
    }

    /// <summary>● record → stop → an audio attachment id (fake mic provider).</summary>
    private async Task<string> RecordAudioAttachmentAsync()
    {
        using var start = await _client.PostAsync("/api/recordings/start", null);
        start.EnsureSuccessStatusCode();
        using var stop = await _client.PostAsync("/api/recordings/stop", null);
        stop.EnsureSuccessStatusCode();
        var body = await stop.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("id").GetString()!;
    }

    /// <summary>True when the id is currently in the RAM attachment list.</summary>
    private async Task<bool> AttachmentListedAsync(string id)
    {
        var list = await _client.GetFromJsonAsync<JsonElement>("/api/attachments");
        foreach (var item in list.EnumerateArray())
            if (item.GetProperty("id").GetString() == id)
                return true;
        return false;
    }

    private async Task<List<ChatFrame>> PostChatStreamAsync(ChatRequestDto dto)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat/stream")
        {
            Content = JsonContent.Create(dto),
        };
        using var response = await _client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return await ReadFramesAsync(response);
    }

    private static async Task<List<ChatFrame>> ReadFramesAsync(HttpResponseMessage response)
    {
        var frames = new List<ChatFrame>();
        await using var stream = await response.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream);

        string? line;
        while ((line = await reader.ReadLineAsync()) is not null)
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal))
                continue;

            var frame = JsonSerializer.Deserialize<ChatFrame>(line["data: ".Length..], WebJson);
            if (frame is null)
                continue;
            frames.Add(frame);

            if (frame.Type is "chat-done" or "chat-error")
                break;
        }

        return frames;
    }

    private sealed record ChatFrame(string Type, FramePayload? Payload);

    private sealed record FramePayload(string? ConversationId, string? MessageId, string? Text, string? Error, string? Source);

    // -- 1. chat consumes attachment ids (§5.2 post-send drop) -------------------------------------

    [Fact]
    public async Task Chat_AttachmentIds_TextRidesTheTurn_AndIsConsumed()
    {
        var unique = $"wave4text{Guid.NewGuid():N}"[..18];
        var id = await AddTextAttachmentAsync(unique + " attached context");

        var frames = await PostChatStreamAsync(new ChatRequestDto(
            "Explain this", AttachmentIds: [id]));

        Assert.Equal("chat-conversation", frames[0].Type);
        Assert.DoesNotContain(frames, f => f.Type == "chat-error");
        Assert.Contains(frames, f => f.Type == "chat-done");

        // §5.2 post-send drop — drop-on-attempt: the id is gone from the RAM list…
        Assert.False(await AttachmentListedAsync(id));

        // …and the text attachment rode the turn as message attachment metadata.
        var conversationId = frames[0].Payload!.ConversationId!;
        var detail = await _client.GetFromJsonAsync<ConversationDetailDto>($"/api/conversations/{conversationId}");
        Assert.NotNull(detail);
        var userMessage = detail!.Messages.Single(m => m.Role == "user");
        Assert.Contains("text", userMessage.AttachmentJson ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(unique, userMessage.AttachmentJson ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Chat_AttachmentIds_ImageRidesTheTurn_AndIsConsumed()
    {
        var id = await CaptureScreenshotAsync();

        var frames = await PostChatStreamAsync(new ChatRequestDto(
            "What is on the screen?", AttachmentIds: [id]));

        Assert.DoesNotContain(frames, f => f.Type == "chat-error");
        Assert.Contains(frames, f => f.Type == "chat-done");
        Assert.False(await AttachmentListedAsync(id));
    }

    [Fact]
    public async Task Chat_AttachmentIds_UnknownId_IsABadRequestNamingTheId_AndConsumesNothing()
    {
        var known = await AddTextAttachmentAsync("still here");
        const string unknown = "no-such-attachment-id";

        var response = await _client.PostAsJsonAsync("/api/chat/stream", new ChatRequestDto(
            "hello", AttachmentIds: [known, unknown]));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(unknown, body.GetProperty("error").GetString(), StringComparison.Ordinal);

        // The 400 fires BEFORE any consumption — the valid id is untouched.
        Assert.True(await AttachmentListedAsync(known));
        await _client.DeleteAsync($"/api/attachments/{known}"); // leave no litter
    }

    [Fact]
    public async Task Chat_AttachmentIds_BlankId_IsABadRequest()
    {
        var response = await _client.PostAsJsonAsync("/api/chat/stream", new ChatRequestDto(
            "hello", AttachmentIds: [" "]));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Chat_AttachmentIds_AudioIsRejected_NeedsTranscriptionFirst()
    {
        var id = await RecordAudioAttachmentAsync();

        var response = await _client.PostAsJsonAsync("/api/chat/stream", new ChatRequestDto(
            "transcribe this", AttachmentIds: [id]));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("transcription", body.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);

        // Rejected, not consumed — the clip stays until a transcription flow exists.
        Assert.True(await AttachmentListedAsync(id));
        await _client.DeleteAsync($"/api/attachments/{id}");
    }

    // -- 2. POST /api/llm/refine ---------------------------------------------------------------------

    [Fact]
    public async Task Refine_HappyPath_ReturnsTheRefinedText()
    {
        using var response = await _client.PostAsJsonAsync("/api/llm/refine", new
        {
            text = "  a   messy   prompt  ",
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("refined").GetBoolean());
        Assert.Equal("a   messy   prompt", body.GetProperty("text").GetString()); // mock: trim only
        Assert.Equal(JsonValueKind.Null, body.GetProperty("note").ValueKind);
    }

    [Fact]
    public async Task Refine_EmptyText_IsABadRequest()
    {
        using var response = await _client.PostAsJsonAsync("/api/llm/refine", new { text = "   " });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Refine_OversizedText_IsABadRequest()
    {
        using var response = await _client.PostAsJsonAsync("/api/llm/refine",
            new { text = new string('x', PromptRefineService.MaxTextLength + 1) });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Refine_UnknownAttachmentId_IsABadRequestNamingTheId()
    {
        const string unknown = "no-such-attachment-id";
        using var response = await _client.PostAsJsonAsync("/api/llm/refine", new
        {
            text = "refine me",
            attachmentIds = new[] { unknown },
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(unknown, body.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Refine_DoesNotConsumeTheAttachmentIds()
    {
        // Documented decision: refine keeps the ids — the prompt stays in the widget's
        // input area and the SAME ids must still resolve for the actual send.
        var id = await AddTextAttachmentAsync("refine context");

        using var response = await _client.PostAsJsonAsync("/api/llm/refine", new
        {
            text = "refine me",
            attachmentIds = new[] { id },
        });
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.GetProperty("refined").GetBoolean());

        Assert.True(await AttachmentListedAsync(id));
        await _client.DeleteAsync($"/api/attachments/{id}");
    }

    [Fact]
    public async Task Refine_RejectsForeignOrigins()
    {
        // §9 — the new route rides the global origin guard like every other endpoint.
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/llm/refine")
        {
            Content = new StringContent("""{"text":"hi"}""", System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Origin", "http://evil.example");

        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // -- 3. add-to-todo with attachment ids -----------------------------------------------------------

    [Fact]
    public async Task Todo_AttachmentIds_TextRidesIntoTheBody_AndIsConsumed()
    {
        var unique = $"wave4body{Guid.NewGuid():N}"[..18];
        var id = await AddTextAttachmentAsync(unique + " body material");

        using var response = await _client.PostAsJsonAsync("/api/todos", new
        {
            title = "Wave 4 text attachment todo",
            attachmentIds = new[] { id },
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var dto = await response.Content.ReadFromJsonAsync<TodoDto>();
        Assert.NotNull(dto);
        Assert.Contains("Attached text:", dto!.Body ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains(unique, dto.Body, StringComparison.Ordinal);

        Assert.False(await AttachmentListedAsync(id));
    }

    [Fact]
    public async Task Todo_AttachmentIds_ImagePersistsWithTheTodo_AndIsConsumed()
    {
        var id = await CaptureScreenshotAsync();

        using var response = await _client.PostAsJsonAsync("/api/todos", new
        {
            title = "Wave 4 screenshot todo",
            attachmentIds = new[] { id },
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var dto = await response.Content.ReadFromJsonAsync<TodoDto>();
        Assert.NotNull(dto);

        // The todo record carries the attachment METADATA (Phase-2 discipline)…
        Assert.NotNull(dto!.Attachment);
        Assert.Equal("image", dto.Attachment!.Kind);
        Assert.Equal("image/png", dto.Attachment.MimeType);

        // …the BYTES persist with the TodoFollowUp request's data folder (§6.10) —
        // the explicit user-attached exception to §6.1's RAM-only rule.
        var requests = await _client.GetFromJsonAsync<List<RequestDto>>(
            $"/api/requests?taskType=TodoFollowUp&sourceRef={dto.Id}");
        Assert.NotNull(requests);
        var request = Assert.Single(requests!);
        Assert.Equal("proposed", request.Status);

        var dataRoot = Path.Combine(
            _factory.Services.GetRequiredService<RequestVaultStore>().RootPath,
            "requests", "TodoFollowUp", "Data");
        var png = Directory.EnumerateFiles(dataRoot, "screenshot.png", SearchOption.AllDirectories).SingleOrDefault();
        Assert.NotNull(png);

        // Real PNG bytes on disk (the synthetic capture is a PNG) — never skipped.
        var bytes = await File.ReadAllBytesAsync(png!);
        Assert.True(bytes.Length > 8);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, bytes.Take(4).ToArray());

        // The data folder stays self-contained: request.md references the file.
        var requestMd = Path.Combine(Path.GetDirectoryName(png!)!, "..", "request.md");
        Assert.Contains("## Attachments", await File.ReadAllTextAsync(Path.GetFullPath(requestMd)));

        // §5.2 post-action drop: consumed.
        Assert.False(await AttachmentListedAsync(id));
    }

    [Fact]
    public async Task Todo_AttachmentIds_AudioIsRejected_NeedsTranscriptionFirst()
    {
        var id = await RecordAudioAttachmentAsync();

        using var response = await _client.PostAsJsonAsync("/api/todos", new
        {
            title = "audio todo",
            attachmentIds = new[] { id },
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("transcription", body.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.True(await AttachmentListedAsync(id));
        await _client.DeleteAsync($"/api/attachments/{id}");
    }

    [Fact]
    public async Task Todo_AttachmentIds_UnknownId_IsABadRequestNamingTheId()
    {
        const string unknown = "no-such-attachment-id";
        using var response = await _client.PostAsJsonAsync("/api/todos", new
        {
            title = "unknown attachment todo",
            attachmentIds = new[] { unknown },
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(unknown, body.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    // -- 4. GET /api/requests/counts -------------------------------------------------------------------

    [Fact]
    public async Task RequestsCounts_ReturnsTheBacklogPerTaskType()
    {
        var before = await _client.GetFromJsonAsync<JsonElement>("/api/requests/counts");
        Assert.Equal(JsonValueKind.Object, before.ValueKind);

        // The widget gets stable keys on any vault — the collector seed defaults.
        Assert.Equal(JsonValueKind.Number, before.GetProperty("Mails").ValueKind);
        Assert.Equal(JsonValueKind.Number, before.GetProperty("Teams").ValueKind);
        Assert.True(before.GetProperty("Mails").GetInt32() >= 0);
        Assert.True(before.GetProperty("Teams").GetInt32() >= 0);

        // Two fresh requests of a unique type land in 01-Requests → the count follows.
        var taskType = "Wave4Counts" + Guid.NewGuid().ToString("N")[..8];
        for (var i = 0; i < 2; i++)
        {
            using var response = await _client.PostAsJsonAsync("/api/requests", new
            {
                taskType,
                subject = $"counts fixture {i}",
            });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        var after = await _client.GetFromJsonAsync<JsonElement>("/api/requests/counts");
        Assert.Equal(2, after.GetProperty(taskType).GetInt32());
    }
}