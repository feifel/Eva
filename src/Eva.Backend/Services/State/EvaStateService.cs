using System.Threading.Channels;
using Eva.Backend.Api;

namespace Eva.Backend.Services.State;

/// <summary>One server-push event on the SSE stream.</summary>
public sealed record ServerEvent(string Type, object Payload, DateTimeOffset At)
{
    public static ServerEvent StateChanged(object payload) => new("state-changed", payload, DateTimeOffset.UtcNow);
    public static ServerEvent Heartbeat() => new("heartbeat", new { }, DateTimeOffset.UtcNow);
}

/// <summary>
/// In-process event hub for the SSE endpoint: subscribers get state-changed events;
/// a heartbeat keeps connections alive. Phase 1 scope: heartbeats + state-changed.
/// </summary>
public sealed class EvaEventHub
{
    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions =
        new(System.Text.Json.JsonSerializerDefaults.Web); // camelCase frames — matches REST

    private readonly List<Channel<string>> _subscribers = new();
    private readonly Lock _gate = new();

    public Channel<string> Subscribe()
    {
        var channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
        lock (_gate)
            _subscribers.Add(channel);
        return channel;
    }

    public void Unsubscribe(Channel<string> channel)
    {
        lock (_gate)
            _subscribers.Remove(channel);
    }

    public void Publish(ServerEvent evt)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(evt, JsonOptions);
        lock (_gate)
        {
            foreach (var channel in _subscribers.ToArray())
                channel.Writer.TryWrite(json);
        }
    }
}

/// <summary>
/// Rendering state the backend owns ("server renders, shell displays", §3): recording
/// toggles and the version string. Counters/templates are pulled from their providers.
/// </summary>
public sealed class EvaStateService
{
    private volatile bool _screenRecording;
    private volatile bool _audioRecording;

    public bool ScreenRecording => _screenRecording;
    public bool AudioRecording => _audioRecording;

    public void SetScreenRecording(bool on) => _screenRecording = on;
    public void SetAudioRecording(bool on) => _audioRecording = on;
}
