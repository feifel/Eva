using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Eva.Backend.Services.Voice;

/// <summary>
/// One event of the sidecar's live STT WebSocket (§6.5, 2026-12-31).
/// <c>partial</c>: <see cref="Draft"/> REPLACES the previous draft; <c>commit</c>:
/// <see cref="Committed"/> is the whole final text so far and the draft is cleared;
/// <c>final</c>: <see cref="Text"/> is the complete result after <c>finish</c>;
/// <c>error</c>: <see cref="Code"/>/<see cref="Message"/>.
/// </summary>
public sealed record LiveSttEvent(
    string Type,
    string Committed = "",
    string Draft = "",
    string Text = "",
    string? Language = null,
    double DurationSeconds = 0,
    string? Code = null,
    string? Message = null);

/// <summary>
/// Transport seam of the live STT socket — the production implementation is a
/// <see cref="ClientWebSocket"/>; tests inject an in-memory fake (no network).
/// </summary>
public interface ILiveSttSocket : IAsyncDisposable
{
    Task SendTextAsync(string json, CancellationToken ct);

    Task SendBinaryAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct);

    /// <summary>Next text message, or <c>null</c> when the peer closed the socket.</summary>
    Task<string?> ReceiveTextAsync(CancellationToken ct);
}

/// <summary><see cref="ILiveSttSocket"/> over <see cref="ClientWebSocket"/> (loopback ws://).</summary>
internal sealed class WebSocketLiveSttSocket : ILiveSttSocket
{
    private readonly ClientWebSocket _socket = new();

    public static async Task<WebSocketLiveSttSocket> ConnectAsync(Uri httpBase, CancellationToken ct)
    {
        var builder = new UriBuilder(new Uri(httpBase, "/v1/audio/transcriptions/stream"))
        {
            Scheme = httpBase.Scheme == Uri.UriSchemeHttps ? "wss" : "ws",
        };
        var socket = new WebSocketLiveSttSocket();
        try
        {
            await socket._socket.ConnectAsync(builder.Uri, ct).ConfigureAwait(false);
        }
        catch (WebSocketException ex)
        {
            await socket.DisposeAsync().ConfigureAwait(false);
            throw new VoiceSidecarException(502, $"sidecar live STT unreachable: {ex.Message}");
        }
        return socket;
    }

    public Task SendTextAsync(string json, CancellationToken ct) =>
        _socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct);

    public Task SendBinaryAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct) =>
        _socket.SendAsync(pcm, WebSocketMessageType.Binary, true, ct).AsTask();

    public async Task<string?> ReceiveTextAsync(CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var message = new MemoryStream();
        while (true)
        {
            ValueWebSocketReceiveResult result;
            try
            {
                result = await _socket.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            }
            catch (WebSocketException)
            {
                return null; // abrupt close = end of stream
            }
            if (result.MessageType == WebSocketMessageType.Close)
                return null;
            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
        }
    }

    public ValueTask DisposeAsync()
    {
        _socket.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// A live STT session (one WebSocket): push PCM blocks with <see cref="SendAudioAsync"/>,
/// end the audio with <see cref="FinishAsync"/>, read events with <see cref="ReceiveAsync"/>.
/// Audio stays in RAM — nothing here touches disk (§6.1).
/// </summary>
public sealed class LiveSttSession : IAsyncDisposable
{
    private readonly ILiveSttSocket _socket;

    internal LiveSttSession(ILiveSttSocket socket) => _socket = socket;

    public Task SendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct = default) =>
        _socket.SendBinaryAsync(pcm, ct);

    public Task FinishAsync(CancellationToken ct = default) =>
        _socket.SendTextAsync("{\"type\":\"finish\"}", ct);

    /// <summary>Next event; <c>null</c> once the sidecar closed the socket.</summary>
    public async Task<LiveSttEvent?> ReceiveAsync(CancellationToken ct = default)
    {
        var json = await _socket.ReceiveTextAsync(ct).ConfigureAwait(false);
        return json is null ? null : Parse(json);
    }

    internal static LiveSttEvent Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string Str(string name) =>
            root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";
        return new LiveSttEvent(
            Str("type"),
            Committed: Str("committed"),
            Draft: Str("draft"),
            Text: Str("text"),
            Language: root.TryGetProperty("language", out _) ? Str("language") : null,
            DurationSeconds: root.TryGetProperty("duration_s", out var d) && d.ValueKind == JsonValueKind.Number
                ? d.GetDouble() : 0,
            Code: root.TryGetProperty("code", out _) ? Str("code") : null,
            Message: root.TryGetProperty("message", out _) ? Str("message") : null);
    }

    public ValueTask DisposeAsync() => _socket.DisposeAsync();
}
