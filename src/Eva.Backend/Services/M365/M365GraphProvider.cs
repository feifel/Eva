using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Llm;

namespace Eva.Backend.Services.M365;

/// <summary>
/// Microsoft 365 Copilot Chat API (Graph <c>/beta</c> — experimental, §6.4). One Graph
/// conversation per request: earlier turns and system context travel as
/// <c>additionalContext</c>. No tools, no images, temperature/max-tokens are ignored by
/// the service. Citations are appended to chat answers as a source list.
/// </summary>
public sealed partial class M365GraphProvider(M365Options options, GraphClient graph, TimeSpan? idleTimeout = null)
    : ILlmProvider
{
    public const string ProviderId = "m365-graph";

    private readonly TimeSpan _idle = idleTimeout ?? TimeSpan.FromSeconds(120);

    public LlmProviderInfo Info { get; } = new(
        ProviderId, "Microsoft 365 Copilot (experimental, beta API)", ["m365-copilot"],
        SupportsStreaming: true, SupportsVision: false, IsLocal: false);

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
    {
        var text = new StringBuilder();
        await foreach (var chunk in StreamAsync(request, ct).ConfigureAwait(false))
            text.Append(chunk.Text);
        return new LlmResponse(text.ToString(), ProviderId, "m365-copilot", "stop", DateTimeOffset.UtcNow);
    }

    public async IAsyncEnumerable<LlmChunk> StreamAsync(
        LlmRequest request, [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (request.Background && !options.BackgroundCalls)
            throw new BackgroundLlmDisabledException("Microsoft 365 Copilot", "m365:backgroundCalls");
        if (request.Attachments?.Any(a => a.ImageBytes is { Length: > 0 }) == true)
            throw new NotSupportedException("Microsoft 365 Copilot does not accept images. Remove the image.");

        if (!options.Chat)
            throw new M365AuthException("Microsoft 365 Copilot is off: set m365:features:chat=true.");

        var turns = request.Messages.ToList();
        var last = turns.FindLastIndex(m => m.Role == "user");
        if (last < 0)
            throw new ArgumentException("The request has no user message.", nameof(request));
        var prompt = turns[last].Content;
        var context = turns.Where((_, i) => i != last)
            .Select(m => new { text = m.Role == "system" ? m.Content : $"Earlier {m.Role} message:\n{m.Content}" })
            .ToList();

        var conversation = await graph.PostAsync("beta/copilot/conversations", new { }, M365Options.ChatScopes, ct)
            .ConfigureAwait(false);
        var id = conversation["id"]?.GetValue<string>()
            ?? throw new M365GraphException("Microsoft Graph returned no conversation id.");

        var zone = TimeZoneInfo.Local.Id;
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(zone, out var iana))
            zone = iana;

        using var response = await graph.SendAsync(HttpMethod.Post,
            $"beta/copilot/conversations/{Uri.EscapeDataString(id)}/chatOverStream",
            new
            {
                message = new { text = prompt },
                additionalContext = context,
                locationHint = new { timeZone = zone },
                contextualResources = new { webContext = new { isWebEnabled = options.WebGrounding } },
            },
            M365Options.ChatScopes, ct).ConfigureAwait(false);

        var emitted = "";
        var latest = "";
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false));
        await foreach (var conversationUpdate in ReadEventsAsync(reader, _idle, ct).ConfigureAwait(false))
        {
            // The last message is the answer; the echoed prompt comes before it.
            if (conversationUpdate["messages"] is not JsonArray { Count: > 0 } messages ||
                messages[^1] is not JsonObject message ||
                message["text"]?.GetValue<string>() is not { } raw || raw == prompt)
                continue;

            CollectSources(message, sources);
            // Updates carry the whole answer so far. Sent text cannot be retracted, so a
            // rewrite is remembered and reported at the end.
            latest = Clean(raw);
            var text = HoldBackOpenMarker(latest);
            if (text.Length > emitted.Length && text.StartsWith(emitted, StringComparison.Ordinal))
            {
                yield return new LlmChunk(text[emitted.Length..], IsFinal: false);
                emitted = text;
            }
        }

        if (latest.Length == 0)
            throw new M365GraphException("Microsoft 365 Copilot returned no answer.");
        if (latest != emitted)
        {
            if (latest.StartsWith(emitted, StringComparison.Ordinal))
                yield return new LlmChunk(latest[emitted.Length..], IsFinal: false);
            else if (request.Background) // a parsed answer cannot carry a correction
                throw new M365GraphException("Microsoft 365 Copilot rewrote its answer.");
            else
                yield return new LlmChunk(
                    $"\n\n{Eva.Web.Services.Strings.Get("m365.corrected")}\n\n{latest}", IsFinal: false);
        }

        // Background callers parse the answer (strict JSON), so no source list there.
        if (!request.Background && sources.Count > 0)
            yield return new LlmChunk(
                "\n\nSources:\n" + string.Join("\n", sources.Select(s => $"- {s.Value}: {s.Key}")), IsFinal: false);

        yield return new LlmChunk(null, IsFinal: true, FinishReason: "stop");
    }

    /// <summary>Removes Copilot's entity tags and footnote markers.</summary>
    internal static string Clean(string text) => Markup().Replace(text, "");

    [GeneratedRegex(@"</?(?:Person|Event|File|Meeting|Email|Chat|Message|TeamsMessage|Site)>|\[\^[^\]\n]{0,20}\^\]")]
    private static partial Regex Markup();

    /// <summary>A marker may still be arriving: hold back an unclosed tail.</summary>
    private static string HoldBackOpenMarker(string text)
    {
        var tag = text.LastIndexOf('<');
        if (tag >= 0 && text.Length - tag <= 16 && text.IndexOf('>', tag) < 0)
            text = text[..tag];
        var note = text.LastIndexOf('[');
        if (note >= 0 && text.Length - note <= 24 && text.IndexOf(']', note) < 0)
            text = text[..note];
        return text;
    }

    private static void CollectSources(JsonObject message, Dictionary<string, string> sources)
    {
        if (message["attributions"] is not JsonArray attributions)
            return;
        foreach (var a in attributions.OfType<JsonObject>())
        {
            if (a["attributionType"]?.GetValue<string>() == "citation" &&
                a["seeMoreWebUrl"]?.GetValue<string>() is { } url &&
                Uri.TryCreate(url, UriKind.Absolute, out var parsed) && parsed.Scheme is "http" or "https")
            {
                var name = a["providerDisplayName"]?.GetValue<string>();
                sources[parsed.AbsoluteUri] = string.IsNullOrWhiteSpace(name) ? parsed.Host : name;
            }
        }
    }

    /// <summary>SSE: a <c>data:</c> payload may span lines; blank or <c>id:</c> ends it.</summary>
    internal static async IAsyncEnumerable<JsonNode> ReadEventsAsync(
        TextReader reader, TimeSpan idleTimeout, [EnumeratorCancellation] CancellationToken ct)
    {
        var data = new StringBuilder();
        while (true)
        {
            string? line;
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                idle.CancelAfter(idleTimeout);
                try
                {
                    line = await reader.ReadLineAsync(idle.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException("Microsoft 365 Copilot sent nothing for too long.");
                }
            }

            var ends = line is null || line.Length == 0 || line.StartsWith("id:", StringComparison.Ordinal);
            if (!ends)
            {
                if (line!.StartsWith("data:", StringComparison.Ordinal))
                    data.Append(line.AsSpan(5)).Append('\n');
                else if (data.Length > 0)
                    data.Append(line).Append('\n');
                continue;
            }

            if (data.Length > 0)
            {
                JsonNode? node;
                try
                {
                    node = JsonNode.Parse(data.ToString());
                }
                catch (JsonException)
                {
                    throw new M365GraphException("Microsoft 365 Copilot sent an unreadable answer.");
                }
                data.Clear();
                if (node is not null)
                    yield return node;
            }
            if (line is null)
                yield break;
        }
    }
}
