namespace Eva.Web.Services;

using System.Text.Json;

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
    string? View = null,
    // Wave 12 (UI round — additive): the todo badges/filters on the LIST row (the
    // detail DTO carried them before). Populated ONLY for taskType "ToDo"; every
    // other type leaves the four fields null.
    string? SourceKind = null,
    string? TodoDue = null,
    bool? TodoDone = null,
    string? TodoProject = null);

/// <summary>Action summary embedded in the list view. Wave 12 (Phase 7):
/// <see cref="Selected"/> mirrors the persisted checkbox state (default true).</summary>
public sealed record RequestActionSummaryDto(
    string Id,
    string Skill,
    string Status,
    string? Summary,
    string? ApprovedAt,
    string? ExecutedAt,
    bool Selected = true);

/// <summary>
/// GET /api/requests/{taskType}/{id} detail — state + actions + the durable
/// <c>log.jsonl</c> trail. <see cref="Body"/> is the <c>request.md</c> content.
/// Wave 5b (§5.5 per-file detail tabs): <see cref="MetadataJson"/> and
/// <see cref="ProposalMarkdown"/> carry the RAW vault files (null when the file
/// does not exist yet — a requested-only request has no proposal.md).
/// Wave 12: <see cref="Attachments"/> projects the attachment folder (Phase 8 —
/// request-relative paths only) and <see cref="Todo"/> is the ToDo projection
/// (Phase 9 — populated only for taskType "ToDo").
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
    string? ProposalMarkdown = null,
    IReadOnlyList<RequestAttachmentDto>? Attachments = null,
    RequestTodoProjectionDto? Todo = null);

/// <summary>One action of the detail view. <see cref="Status"/>: proposed | approved |
/// executed | failed | rejected. <see cref="Payload"/> is the skill's YAML payload
/// (previewed, never re-rendered as structured data); <see cref="Result"/> is filled by
/// the executor for executed/failed actions. Wave 12 (Phase 7): <see cref="Selected"/>
/// mirrors the persisted checkbox state (default true).</summary>
public sealed record RequestActionDto(
    string Id,
    string Skill,
    string Status,
    string? Summary,
    string? Payload,
    string? ApprovedAt,
    string? ExecutedAt,
    string? Result,
    bool Selected = true);

/// <summary>GET /api/requests/page (Wave 12 Phase 2 — the paged contract; the array
/// contract of GET /api/requests stays for existing callers). <see cref="TotalCount"/>
/// counts the FULL filtered set (filter-before-paginate).</summary>
public sealed record RequestPageDto(
    IReadOnlyList<RequestDto> Items,
    int TotalCount,
    int Page,
    int PageSize);

/// <summary>One attachment of the detail view (Wave 12 Phase 8). <see cref="Path"/> is
/// REQUEST-relative (<c>attachments/&lt;name&gt;</c>) — never an absolute vault path
/// (§9). <see cref="Kind"/>: file | skipped (oversized-write placeholder). The download
/// route is <c>GET /api/requests/{taskType}/{id}/attachments/{name}</c>.</summary>
public sealed record RequestAttachmentDto(
    string Name,
    string Path,
    long SizeBytes,
    string MimeType,
    string Kind,
    bool Skipped);

/// <summary>The ToDo projection of the detail view (Wave 12 Phase 9 — todos ARE ToDo
/// requests, §16; populated only for taskType "ToDo", null otherwise).</summary>
public sealed record RequestTodoProjectionDto(
    string? Due,
    bool? Done,
    string? Project,
    string? AttachmentKind,
    string? AttachmentMimeType,
    long? AttachmentSizeBytes,
    string? AttachmentName);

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
/// rewrite of <c>action-NN.md</c>; null = keep). Wave 12 (Phase 6) extends the contract
/// ADDITIVELY: <see cref="Skill"/> changes the skill (validated against the task type),
/// <see cref="Fields"/> carries the TYPED key/value set (validated against the skill's
/// field schema, serialized into the flat-YAML payload); fields and payload are mutually
/// exclusive (400 when both are sent).</summary>
public sealed record RequestActionRefineDto(
    string? Summary,
    string? Payload,
    string? Skill = null,
    IReadOnlyDictionary<string, JsonElement>? Fields = null);

/// <summary>PATCH /api/requests/{taskType}/{id}/actions/{actionId}/selection body
/// (Wave 12 Phase 7 — persist the checkbox state; proposed actions only).</summary>
public sealed record RequestActionSelectionDto(bool Selected);

/// <summary>POST /api/requests/{taskType}/{id}/actions body (Wave 12 Phase 6A — add a
/// proposed action: skill + optional summary + typed fields or raw payload).</summary>
public sealed record RequestActionCreateDto(
    string Skill,
    string? Summary,
    string? Payload,
    IReadOnlyDictionary<string, JsonElement>? Fields);

/// <summary>GET /api/skills list item / GET /api/skills/{name} (Wave 12 Phase 5 —
/// machine-readable skill definitions; <see cref="Fields"/> is the effective field
/// schema, null when the skill carries none — free-form payloads).</summary>
public sealed record SkillDefinitionDto(
    string Name,
    string Purpose,
    string WhenToUse,
    IReadOnlyList<string> TaskTypes,
    string ImplementedBy,
    IReadOnlyList<SkillFieldDefinitionDto>? Fields);

/// <summary>One typed field of a skill's field schema (Wave 12 Phase 5).</summary>
public sealed record SkillFieldDefinitionDto(
    string Key,
    string Label,
    string Type,
    bool Required,
    int? MaxLength,
    string? Default,
    IReadOnlyList<string>? Allowed,
    string? Hint);
