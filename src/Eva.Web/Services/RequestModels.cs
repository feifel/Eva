namespace Eva.Web.Services;

// Contract mirrors of the Phase-10 request-pipeline REST API (§6.10 / SPECS2) —
// Eva.Web consumes exactly the same surface as any future widget/wiki surface, so the
// maximized view cannot drift from the backend contract. Kept as local records on
// purpose: Eva.Web must not reference Eva.Backend (same discipline as TodoModels).

/// <summary>
/// One request row (GET /api/requests). <see cref="Status"/> is the wire vocabulary
/// requested | proposed | approved | completed | failed | rejected; the stage is
/// DERIVED from it (requested → 01, proposed → 02, approved/completed/failed → 03,
/// rejected → terminal). <see cref="SourceRef"/> is the <c>metadata.json
/// source.reference</c> value — the 10D-2b review bands group list items by their
/// source object (e.g. the todo id of a <c>TodoFollowUp</c> request).
/// </summary>
public sealed record RequestDto(
    string Id,
    string TaskType,
    string? ExternalId,
    string Status,
    string? Priority,
    string? Subject,
    string? CreatedAt,
    string? UpdatedAt,
    string? SourceRef,
    IReadOnlyList<RequestActionSummaryDto> Actions,
    // Wave 7a (the 7b saved-view-chips seam — additive): the matched saved-view
    // identity of a jira/gitlab item (comma-joined view keys; null for every other
    // task type). 7b renders the saved-view chips from this field.
    string? View = null);

/// <summary>Action summary embedded in the list view.</summary>
public sealed record RequestActionSummaryDto(
    string Id,
    string Skill,
    string Status,
    string? Summary,
    string? ApprovedAt,
    string? ExecutedAt);

/// <summary>
/// GET /api/requests/{taskType}/{id} detail — state + actions + the durable
/// <c>log.jsonl</c> trail. <see cref="Body"/> is the <c>request.md</c> content.
/// Wave 5b (§5.5 per-file detail tabs): <see cref="MetadataJson"/> and
/// <see cref="ProposalMarkdown"/> carry the RAW vault files (null when the file
/// does not exist yet — a requested-only request has no proposal.md).
/// </summary>
public sealed record RequestDetailDto(
    string Id,
    string TaskType,
    string? ExternalId,
    string SourceKind,
    string? SourceReference,
    string? SourceUrl,
    string Status,
    string? Priority,
    string? Subject,
    IReadOnlyList<string> Participants,
    string? CreatedAt,
    string? UpdatedAt,
    string? Body,
    IReadOnlyList<RequestActionDto> Actions,
    IReadOnlyList<RequestLogEventDto> Log,
    string? MetadataJson = null,
    string? ProposalMarkdown = null);

/// <summary>One action of the detail view. <see cref="Status"/>: proposed | approved |
/// executed | failed | rejected. <see cref="Payload"/> is the skill's YAML payload
/// (previewed, never re-rendered as structured data); <see cref="Result"/> is filled by
/// the executor for executed/failed actions.</summary>
public sealed record RequestActionDto(
    string Id,
    string Skill,
    string Status,
    string? Summary,
    string? Payload,
    string? ApprovedAt,
    string? ExecutedAt,
    string? Result);

/// <summary>One <c>log.jsonl</c> event of the detail view (append-only trail).</summary>
public sealed record RequestLogEventDto(
    string At,
    string Actor,
    string Event,
    IReadOnlyList<string>? Actions,
    string? Action,
    string? Result,
    string? Detail);

/// <summary>POST /api/requests/{taskType}/{id}/approve body — <see cref="Actions"/> is
/// the approved SUBSET (null/empty = every proposed action of the request).</summary>
public sealed record RequestApproveDto(IReadOnlyList<string>? Actions);

/// <summary>PATCH /api/requests/{taskType}/{id}/actions/{actionId} body (refine —
/// rewrite of <c>action-NN.md</c>; null = keep).</summary>
public sealed record RequestActionRefineDto(string? Summary, string? Payload);
