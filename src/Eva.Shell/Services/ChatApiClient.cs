using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Eva.Shell.Services;

/// <summary>
/// Thin-client chat access: POST /api/chat/stream as SSE frames. The shell owns NO
/// business state — the stream is the conversation's single source of truth.
/// </summary>
public interface IChatApiClient
{
    /// <summary>
    /// Streams one turn: chat-conversation (always first) → chat-token* →
    /// chat-done | chat-error. Cancelling <paramref name="ct"/> ends the connection;
    /// the backend then persists nothing for the incomplete turn.
    /// </summary>
    IAsyncEnumerable<ChatFrame> StreamChatAsync(ChatStreamRequestDto request, CancellationToken ct = default);
}

/// <inheritdoc />
public sealed class ChatApiClient : IChatApiClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;

    public ChatApiClient(HttpClient http) => _http = http;

    public async IAsyncEnumerable<ChatFrame> StreamChatAsync(
        ChatStreamRequestDto request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/chat/stream")
        {
            Content = JsonContent.Create(request, options: Json),
        };
        using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureStreamSuccessAsync(response, ct);

        await foreach (var json in SseReader.ReadFramesAsync(response.Content, ct))
        {
            ChatFrame? frame;
            try
            {
                frame = JsonSerializer.Deserialize<ChatFrame>(json, Json);
            }
            catch (JsonException)
            {
                continue; // unparseable frame — skip, never tear down the stream
            }

            if (frame is not null && !string.IsNullOrEmpty(frame.Type))
                yield return frame;
        }
    }

    /// <summary>
    /// Pre-stream error gate: the backend answers malformed requests with clean REST
    /// errors BEFORE the SSE stream starts (400 bad base64/empty text, 404 unknown
    /// conversation, 413 image > 10 MB — Phase 2 contract), each carrying the
    /// reason as <c>{"error": "…"}</c>. Surface that text so the flyout error path shows
    /// something actionable instead of a bare status line.
    /// </summary>
    private static async Task EnsureStreamSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;

        string? detail = null;
        try
        {
            var json = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.String)
            {
                detail = error.GetString();
            }
        }
        catch (Exception)
        {
            // no body / not JSON / already cancelled-adjacent — fall back to the status line
        }

        throw new HttpRequestException(
            string.IsNullOrWhiteSpace(detail)
                ? $"HTTP {(int)response.StatusCode}: {response.ReasonPhrase}"
                : detail,
            null,
            response.StatusCode);
    }
}
