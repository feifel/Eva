using System.Runtime.CompilerServices;

namespace Eva.Web.Services;

/// <summary>
/// Minimal SSE reader for the backend's wire format (one <c>data:</c> field per frame,
/// blank line terminates the frame). All other SSE fields (event:, id:, retry:, comments)
/// are ignored — the backend only emits <c>data:</c> frames. Shared by the chat stream
/// (POST /api/chat/stream) and the event stream (GET /api/events).
/// </summary>
public static class SseReader
{
    public static async IAsyncEnumerable<string> ReadFramesAsync(
        HttpContent content,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        var dataLines = new List<string>();
        while (!ct.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(ct);
            }
            catch (OperationCanceledException)
            {
                yield break; // client gone — the stream ends here
            }

            if (line is null)
                break; // server closed the stream

            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var payload = line[5..];
                if (payload.StartsWith(' '))
                    payload = payload[1..];
                dataLines.Add(payload);
            }
            else if (line.Length == 0 && dataLines.Count > 0)
            {
                // Blank line — frame boundary. Multiple data: lines join with "\n" (SSE spec).
                yield return string.Join('\n', dataLines);
                dataLines.Clear();
            }
        }
    }
}
