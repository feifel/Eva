namespace Eva.Shell.Services;

// Contract mirrors of the backend REST API (§7/§3) — the shell consumes exactly the same
// surface as the Blazor UI (GET /api/state), so widget and maximized view cannot drift.
// Kept as local records on purpose: Eva.Shell must not reference Eva.Backend (thin client).

/// <summary>One counter tile (widget strip, §5.1/§5.6).</summary>
public sealed record CounterDto(string Id, string Label, int? Value, bool Stale, DateTimeOffset FetchedAt);

/// <summary>Recording toggles (§5.4) — Phase 1: both off.</summary>
public sealed record RecordingStatusDto(bool ScreenRecording, bool AudioRecording);

/// <summary>POST /api/state/recording/screen — the §5.4 screen-recording toggle request.</summary>
public sealed record RecordingToggleDto(bool On);

/// <summary>Template row for the widget dropdown (§5.3).</summary>
public sealed record TemplateDto(
    string Id,
    string Name,
    string Body,
    string? ContextRequirements,
    string? Target,
    int SortOrder,
    bool Enabled);

/// <summary>GET /api/state snapshot.</summary>
public sealed record StateSnapshotDto(
    string Version,
    DateTimeOffset UtcNow,
    IReadOnlyList<CounterDto> Counters,
    IReadOnlyList<TemplateDto> Templates,
    RecordingStatusDto Recording);
