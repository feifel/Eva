namespace Eva.Web.Services;

// Contract mirrors of the Phase-6 wiki REST API (Units 1+2) — Eva.Web consumes exactly
// the same surface as any future widget/wiki surface, so the maximized view cannot
// drift from the backend contract. Kept as local records on purpose: Eva.Web must not
// reference Eva.Backend (same discipline as TodoModels/WorklogModels).

/// <summary>
/// One ACCEPTED wiki entry (GET /api/wiki, GET /api/wiki/{id}, the PATCH/approve
/// responses). <see cref="Hash"/> is the durable-file content hash — passed back as
/// <c>expectedHash</c> on PATCH for optimistic concurrency (409 on a stale token).
/// <see cref="Context"/> is the §5.5 chat-context (grounding) flag.
/// </summary>
public sealed record WikiEntryDto(
    string Id,
    string Title,
    string? Body,
    IReadOnlyList<string> Tags,
    string Source,
    bool Context,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? SourceContext,
    string? Hash);

/// <summary>
/// One PENDING inbox proposal (GET /api/wiki/inbox — list shape, NO body; the detail
/// endpoint carries it). <see cref="Source"/>: chat | todo | screenshot. Inbox
/// proposals are never searchable/context until approved (§5.5 tab 4).
/// </summary>
public sealed record WikiInboxItemDto(
    string Id,
    string Title,
    IReadOnlyList<string> Tags,
    string Source,
    string? SourceContext,
    double? Confidence,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>GET /api/wiki/inbox/{id} — the proposal WITH its Markdown body.</summary>
public sealed record WikiInboxDetailDto(
    string Id,
    string Title,
    string? Body,
    IReadOnlyList<string> Tags,
    string Source,
    string? SourceContext,
    double? Confidence,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>POST /api/wiki — manual create (§5.5 tab 4: manual entries save directly
/// accepted; AI-generated entries must pass through the inbox). Omitting <c>Source</c>
/// stores the entry as manual.</summary>
public sealed record WikiCreateDto(
    string Title,
    string? Body = null,
    IReadOnlyList<string>? Tags = null);

/// <summary>PATCH /api/wiki/{id} — user-owned fields; null = leave unchanged.
/// <see cref="ExpectedHash"/> is the optimistic-concurrency token from the last read;
/// a mismatch answers 409.</summary>
public sealed record WikiPatchDto(
    string? Title = null,
    string? Body = null,
    IReadOnlyList<string>? Tags = null,
    string? ExpectedHash = null);

/// <summary>POST /api/wiki/{id}/context — the §5.5 chat-context toggle. The client
/// always sends the explicit target state (never relies on the body-less toggle).</summary>
public sealed record WikiContextSetDto(bool Context);

/// <summary>POST /api/wiki/inbox/{id}/approve — optional overrides (edit & approve);
/// nulls keep the proposal's values.</summary>
public sealed record WikiApproveDto(
    string? Title = null,
    IReadOnlyList<string>? Tags = null,
    string? Body = null);

/// <summary>One wiki search hit (accepted entries only — pending never searchable).
/// NOTE: the score is MODE-dependent (fts: bm25 ≤0 smaller-better; hybrid: RRF ≥0
/// larger-better) — the UI never renders or compares raw scores, only the mode badge.</summary>
public sealed record WikiSearchHitDto(string Id, string Title, string Snippet, double Score);

/// <summary>GET /api/wiki/search response — hits + the honest search mode
/// ("fts" → keyword badge, "hybrid" → semantic badge).</summary>
public sealed record WikiSearchResponseDto(
    IReadOnlyList<WikiSearchHitDto> Hits,
    string SearchMode);
