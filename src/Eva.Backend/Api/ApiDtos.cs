namespace Eva.Backend.Api;

/// <summary>GET /api/health.</summary>
public sealed record HealthDto(string Status, string Version, int Port);

/// <summary>One counter tile (widget strip, §5.1/§5.6).</summary>
public sealed record CounterDto(string Id, string Label, int? Value, bool Stale, DateTimeOffset FetchedAt);

/// <summary>Recording toggles (§5.4) — Phase 1: both off.</summary>
public sealed record RecordingStatusDto(bool ScreenRecording, bool AudioRecording);

/// <summary>Template row for widget dropdown / CRUD (§5.3).</summary>
public sealed record TemplateDto(
    string Id,
    string Name,
    string Body,
    string? ContextRequirements,
    string? Target,
    int SortOrder,
    bool Enabled);

/// <summary>GET /api/state — the thin-client snapshot both widget and Blazor UI render.</summary>
public sealed record StateSnapshotDto(
    string Version,
    DateTimeOffset UtcNow,
    IReadOnlyList<CounterDto> Counters,
    IReadOnlyList<TemplateDto> Templates,
    RecordingStatusDto Recording);

/// <summary>POST/PUT template payloads.</summary>
public sealed record TemplateUpsertDto(
    string Name,
    string Body,
    string? ContextRequirements = null,
    string? Target = null,
    int? SortOrder = null,
    bool? Enabled = null);

/// <summary>SSE envelope written on /api/events.</summary>
public sealed class SseEnvelope
{
    public required string Type { get; init; }
    public required object Payload { get; init; }
    public required DateTimeOffset At { get; init; }
}
