namespace Eva.Shell.Services;

// Contract mirrors of the backend REST API (§7/§3) — the shell consumes exactly the same
// surface as the Blazor UI (GET /api/state), so widget and maximized view cannot drift.
// Kept as local records on purpose: Eva.Shell must not reference Eva.Backend (thin client).
// Wave 2b (CR 2026-12-25): the template system and the ⏺ Rec / 🎙 Audio→TODO toggles are
// retired — their DTOs/toggles are gone with them. The backend still sends `templates`
// (always []), `recording` and `audioTodo` blocks; the deserializer ignores what the
// widget does not render. Wave 4 mirrors the new `recordings` indicator block when the
// replacement capture controls land.

/// <summary>One counter tile (widget strip, §5.1/§5.6).</summary>
public sealed record CounterDto(string Id, string Label, int? Value, bool Stale, DateTimeOffset FetchedAt);

/// <summary>GET /api/state snapshot.</summary>
public sealed record StateSnapshotDto(
    string Version,
    DateTimeOffset UtcNow,
    IReadOnlyList<CounterDto> Counters,
    M365TokenDto? M365Token = null,
    // Wave 4 (§5.4): the NEW ● record / ◎ bullseye indicator block — the widget mirrors
    // it (the 5 s state poll) and polls GET /api/recordings/state faster while recording.
    RecordingsStateDto? Recordings = null);
