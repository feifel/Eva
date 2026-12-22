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
///
/// QA-MAJOR-2 (review round): an open /api/events stream used to hold Kestrel's
/// graceful drain for the full HostOptions.ShutdownTimeout after SIGTERM — the
/// sidecar/player disposal (singleton DisposeAsync) never ran before an external
/// kill orphaned the sidecar. <see cref="Shutdown"/> completes every subscriber
/// channel and cancels <see cref="ShutdownToken"/>, which the SSE handler links
/// into its loop — the drain ends immediately on ApplicationStopping.
/// </summary>
public sealed class EvaEventHub
{
    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions =
        new(System.Text.Json.JsonSerializerDefaults.Web); // camelCase frames — matches REST

    private readonly List<Channel<string>> _subscribers = new();
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _shutdownCts = new();

    /// <summary>Cancelled by <see cref="Shutdown"/> — SSE handlers link it into their loop.</summary>
    public CancellationToken ShutdownToken => _shutdownCts.Token;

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

    /// <summary>
    /// Serializes the periodic heartbeat frame with the SAME options as
    /// <see cref="Publish"/>. The /api/events handler injects it into its own
    /// subscriber channel so one reader loop can stream events + heartbeats in
    /// arrival order (events stay prompt instead of waiting for the next tick).
    /// </summary>
    public static string HeartbeatFrame() =>
        System.Text.Json.JsonSerializer.Serialize(ServerEvent.Heartbeat(), JsonOptions);

    /// <summary>
    /// App shutdown: cancel the shutdown token and complete every subscriber channel,
    /// so open SSE responses finish and Kestrel's graceful drain ends at once
    /// (QA-MAJOR-2). Idempotent.
    /// </summary>
    public void Shutdown()
    {
        _shutdownCts.Cancel();
        lock (_gate)
        {
            foreach (var channel in _subscribers.ToArray())
                channel.Writer.TryComplete();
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
