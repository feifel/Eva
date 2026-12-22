namespace Eva.Backend.Api;

/// <summary>POST /api/wiki (manual create — directly accepted, §5.5 tab 4).</summary>
public sealed record WikiCreateDto(
    string Title,
    string? Body = null,
    IReadOnlyList<string>? Tags = null,
    string? Source = null);

/// <summary>PATCH /api/wiki/{id} — user-owned fields; null = leave unchanged.
/// <see cref="ExpectedHash"/> is the optional optimistic-concurrency token from the
/// last read (the entry DTO's <c>hash</c>); a mismatch answers 409.</summary>
public sealed record WikiPatchDto(
    string? Title = null,
    string? Body = null,
    IReadOnlyList<string>? Tags = null,
    bool? Context = null,
    string? ExpectedHash = null);

/// <summary>POST /api/wiki/{id}/context — the §5.5 chat-context toggle. A body with
/// an explicit <see cref="Context"/> sets it; NO body TOGGLES it.</summary>
public sealed record WikiContextToggleDto(bool? Context = null);

/// <summary>One accepted wiki entry as delivered to the clients. <see cref="Hash"/> is
/// the durable-file content hash — pass it back as <c>expectedHash</c> on PATCH for
/// optimistic concurrency (optional).</summary>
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

/// <summary>One pending inbox proposal (GET /api/wiki/inbox — list shape; the detail
/// endpoint carries the body).</summary>
public sealed record WikiInboxDto(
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

/// <summary>POST /api/wiki/inbox/{id}/approve — optional overrides (edit & approve,
/// §5.5 tab 4). Nulls keep the proposal's values.</summary>
public sealed record WikiApproveDto(
    string? Title = null,
    IReadOnlyList<string>? Tags = null,
    string? Body = null);

/// <summary>One wiki search hit (accepted entries only — pending never searchable).</summary>
public sealed record WikiSearchHitDto(string Id, string Title, string Snippet, double Score);

/// <summary>GET /api/wiki/search response — hits + the honest search mode
/// ("fts" in Unit 1; "hybrid" arrives with Unit 2's embedding leg).</summary>
public sealed record WikiSearchResponseDto(IReadOnlyList<WikiSearchHitDto> Hits, string SearchMode);
