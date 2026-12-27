namespace Eva.Backend.Api;

using System.Text.Json;

/// <summary>POST /api/requests body (manual intake, §6.10).</summary>
public sealed record RequestCreateDto(
    string TaskType,
    string Subject,
    string? Body,
    string? Priority,
    string? ExternalId,
    IReadOnlyList<string>? Participants);

/// <summary>POST /api/requests/{id}/approve body — <see cref="Actions"/> is the approved
/// SUBSET (null/empty = all proposed actions).</summary>
public sealed record RequestApproveDto(IReadOnlyList<string>? Actions);

/// <summary>PATCH /api/requests/{id}/actions/{actionId} body (refine — rewrite of
/// action-NN.md). Wave 12 (Phase 6) extends the contract ADDITIVELY (new parameters
/// last — existing positional constructions stay valid): <see cref="Skill"/> changes
/// the action's skill (validated against the task type; proposed actions only) and
/// <see cref="Fields"/> carries the TYPED key/value set (validated against the skill's
/// machine-readable field schema and serialized into the flat-YAML payload).
/// <see cref="Payload"/> stays the RAW compatibility field — fields and payload are
/// mutually exclusive (400 when both are sent).</summary>
public sealed record RequestActionRefineDto(
    string? Summary,
    string? Payload,
    string? Skill = null,
    IReadOnlyDictionary<string, JsonElement>? Fields = null);

/// <summary>PATCH /api/requests/{id}/actions/{actionId}/selection body (Wave 12
/// Phase 7 — persist the ReviewApp checkbox state; proposed actions only).</summary>
public sealed record RequestActionSelectionDto(bool Selected);

/// <summary>POST /api/requests/{id}/actions body (Wave 12 Phase 6A — add a proposed
/// action: skill + optional summary + typed fields or raw payload).</summary>
public sealed record RequestActionCreateDto(
    string Skill,
    string? Summary,
    string? Payload,
    IReadOnlyDictionary<string, JsonElement>? Fields);

/// <summary>E2E seam body (POST /api/requests/{id}/propose, <c>requests:e2e</c> gated):
/// deterministic proposal actions; null/empty = one <c>NoAction</c> default.</summary>
public sealed record RequestE2eProposeDto(IReadOnlyList<RequestE2eActionDto>? Actions);

/// <summary>One E2E proposal action.</summary>
public sealed record RequestE2eActionDto(string? Skill, string? Summary, string? Payload);

/// <summary>POST /api/requests/worklog-submission/collect body (Wave-6 built-in daily
/// collector E2E seam, <c>requests:e2e</c> gated): <see cref="Force"/> bypasses the
/// local hour gate — the harness test seam (the accelerated-run pattern; the executor's
/// Zero-Delay seam precedent). Null/false = the normal hour-gated pass.</summary>
public sealed record RequestWorkLogSubmissionCollectDto(bool? Force);

/// <summary>GET /api/requests list item.</summary>
/// <param name="SourceRef">The <c>metadata.json source.reference</c> value (Phase
/// 10D-2a — additive; the 10D-2b bands group list items by their source object).
/// Null for manual intake without an externalId-derived reference.</param>
/// <param name="View">Wave 7a (the 7b saved-view-chips seam — ADDITIVE, last
/// position so existing positional constructors stay valid): the matched saved-view
/// identity of a jira/gitlab item — comma-joined view keys (the adapter's body
/// carries a first-line <c>Views: &lt;key1&gt;, &lt;key2&gt;</c> marker; the parse
/// is a pure projection of the cached body). Null for every other task type —
/// 7b renders the chips only when it is present.</param>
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
    string? View = null,
    // -- Wave 12 (UI round): the todo badges/filters on the LIST row — the cache
    //    RequestRow columns exist since v11; populated ONLY for taskType "ToDo"
    //    (every other type leaves them null). Additive/last — existing positional
    //    constructors stay valid. -------------------------------------------------------
    string? SourceKind = null,
    string? TodoDue = null,
    bool? TodoDone = null,
    string? TodoProject = null);

/// <summary>Action summary embedded in the list view. Wave 12 (Phase 7):
/// <see cref="Selected"/> mirrors the persisted checkbox state (default true —
/// missing/legacy reads as selected).</summary>
public sealed record RequestActionSummaryDto(
    string Id,
    string Skill,
    string Status,
    string? Summary,
    string? ApprovedAt,
    string? ExecutedAt,
    bool Selected = true);

/// <summary>GET /api/requests/{id} detail — state + actions + the durable event trail.
/// Wave 5b (§5.5 per-file detail tabs): <see cref="MetadataJson"/> and
/// <see cref="ProposalMarkdown"/> carry the RAW vault files (null when the file does
/// not exist yet — a requested-only request has no proposal.md).
/// Wave 12: <see cref="Attachments"/> projects the request's attachment folder
/// (request-relative paths only, §9) and <see cref="Todo"/> is the ToDo projection
/// (Phase 9 — populated for taskType "ToDo", null for every other task type).</summary>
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

/// <summary>One action of the detail view. Wave 12 (Phase 7): <see cref="Selected"/>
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

/// <summary>One attachment of the detail view (Wave 12 Phase 8). <see cref="Path"/>
/// is REQUEST-relative (<c>attachments/&lt;name&gt;</c>) — never an absolute vault
/// path (§9). <see cref="Kind"/>: file | skipped (oversized-write placeholder).</summary>
public sealed record RequestAttachmentDto(
    string Name,
    string Path,
    long SizeBytes,
    string MimeType,
    string Kind,
    bool Skipped);

/// <summary>The ToDo projection of the detail view (Wave 12 Phase 9 — todos ARE ToDo
/// requests, §16; populated only for taskType "ToDo", null otherwise). The download
/// route for the todo attachment rides the regular attachment projection.</summary>
public sealed record RequestTodoProjectionDto(
    string? Due,
    bool? Done,
    string? Project,
    string? AttachmentKind,
    string? AttachmentMimeType,
    long? AttachmentSizeBytes,
    string? AttachmentName);

/// <summary>GET /api/requests/page (Wave 12 Phase 2 — the paged contract; the array
/// contract of GET /api/requests stays for existing callers). <see cref="TotalCount"/>
/// counts the FULL filtered set (filter-before-paginate); <see cref="PageSize"/> is
/// clamped to [1, 100], <see cref="Page"/> is 1-based.</summary>
public sealed record RequestPageDto(
    IReadOnlyList<RequestDto> Items,
    int TotalCount,
    int Page,
    int PageSize);

/// <summary>One log.jsonl event of the detail view.</summary>
public sealed record RequestLogEventDto(
    string At,
    string Actor,
    string Event,
    IReadOnlyList<string>? Actions,
    string? Action,
    string? Result,
    string? Detail);