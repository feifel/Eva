namespace Eva.Backend.Api;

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
/// action-NN.md).</summary>
public sealed record RequestActionRefineDto(string? Summary, string? Payload);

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
    string? View = null);

/// <summary>Action summary embedded in the list view.</summary>
public sealed record RequestActionSummaryDto(
    string Id,
    string Skill,
    string Status,
    string? Summary,
    string? ApprovedAt,
    string? ExecutedAt);

/// <summary>GET /api/requests/{id} detail — state + actions + the durable event trail.
/// Wave 5b (§5.5 per-file detail tabs): <see cref="MetadataJson"/> and
/// <see cref="ProposalMarkdown"/> carry the RAW vault files (null when the file does
/// not exist yet — a requested-only request has no proposal.md).</summary>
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

/// <summary>One action of the detail view.</summary>
public sealed record RequestActionDto(
    string Id,
    string Skill,
    string Status,
    string? Summary,
    string? Payload,
    string? ApprovedAt,
    string? ExecutedAt,
    string? Result);

/// <summary>One log.jsonl event of the detail view.</summary>
public sealed record RequestLogEventDto(
    string At,
    string Actor,
    string Event,
    IReadOnlyList<string>? Actions,
    string? Action,
    string? Result,
    string? Detail);