using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Eva.Backend.Services.Storage.Vault;
using Microsoft.Extensions.Configuration;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// Request workflow status (§6.10/SPECS2 §3.3). The pointer's location IS the status:
/// <c>requested</c> (pointer in 01-Requests), <c>proposed</c> (02-AiActionProposals),
/// <c>approved</c> (03-ApprovedActions). <c>completed</c>/<c>rejected</c>/<c>failed</c>
/// are terminal — the pointer is deleted, the data folder is the permanent record.
/// </summary>
public enum RequestStatus
{
    Requested,
    Proposed,
    Approved,
    Completed,
    Rejected,
    Failed,
}

/// <summary>Action status inside a request data folder (§6.10/SPECS2 §3.6):
/// <c>proposed | approved | rejected | executed | failed</c>.</summary>
public enum RequestActionStatus
{
    Proposed,
    Approved,
    Rejected,
    Executed,
    Failed,
}

/// <summary>§6.10 workflow stage = the pointer's workflow folder.</summary>
public enum RequestStage
{
    /// <summary><c>01-Requests</c> — collector's backlog.</summary>
    Requested,
    /// <summary><c>02-AiActionProposals</c> — awaiting review.</summary>
    Proposed,
    /// <summary><c>03-ApprovedActions</c> — awaiting execution.</summary>
    Approved,
}

/// <summary>Provenance of a request (§6.10 <c>metadata.json source{kind,reference,url}</c>).</summary>
public sealed record RequestSource(string Kind, string? Reference, string? Url);

/// <summary>
/// One request's CURRENT state (§6.10 <c>metadata.json</c> — no history; the event trail
/// lives in <c>log.jsonl</c>). Everything except <see cref="Status"/> is immutable after
/// creation. <paramref name="DataPath"/> is the vault-relative data folder
/// (<c>requests/&lt;Type&gt;/Data/yyyy/MM/dd/#####</c>).
/// </summary>
public sealed record RequestRecord(
    string Id,
    string TaskType,
    string? ExternalId,
    RequestSource Source,
    DateTimeOffset CreatedAt,
    RequestStatus Status,
    string Priority,
    string Subject,
    IReadOnlyList<string> Participants,
    string DataPath,
    string? Hash = null,
    // -- Wave 5a: the `todo` metadata extension (SPECS.md §16) — only meaningful for
    //    taskType "ToDo" requests (todos ARE ToDo requests). The top-level metadata
    //    keys stay verbatim per SPECS2 §3.3; the todo-owned fields (user verification
    //    state + scheduling) ride in an OPTIONAL `todo` object that Serialize writes
    //    only when at least one field is set, and Parse reads tolerantly.
    string? TodoDue = null,
    bool? TodoDone = null,
    string? TodoProject = null,
    string? TodoAttachmentKind = null,
    string? TodoAttachmentMimeType = null,
    long? TodoAttachmentSizeBytes = null,
    string? TodoAttachmentName = null);

/// <summary>
/// One proposed/executed action of a request (§6.10 <c>action-NN.md</c>).
/// <paramref name="Payload"/> is the raw YAML payload block, <paramref name="Result"/>
/// the executor-filled Result section text.
/// <paramref name="Selected"/> is the persisted ReviewApp checkbox state (Wave 12 —
/// <c>selected:</c> frontmatter, default true; the approve button approves the selected
/// subset), <paramref name="Removed"/> the Wave-12 add/remove flag (<c>removed:</c>
/// frontmatter — a removed action keeps its file and audit record but is excluded from
/// the Actions tab, the approval subset and every live-action view).
/// </summary>
public sealed record RequestActionRecord(
    string Id,
    string Skill,
    RequestActionStatus Status,
    string? Summary,
    string? Payload,
    DateTimeOffset? ApprovedAt,
    DateTimeOffset? ExecutedAt,
    string? Result,
    string? Hash = null,
    bool Selected = true,
    bool Removed = false);

/// <summary>
/// One <c>log.jsonl</c> line (§6.10/SPECS2 §3.7) — the append-only event trail, the
/// single source of truth. Actors: <c>collector | proposer | user | executor</c>;
/// events dotted (<c>request.created</c>, <c>proposal.created</c>, <c>request.approved</c>,
/// <c>request.rejected</c>, <c>action.executed</c>, …). Null fields are omitted on write.
/// </summary>
public sealed record RequestLogEvent(
    DateTimeOffset At,
    string Actor,
    string Event,
    IReadOnlyList<string>? Actions = null,
    string? Action = null,
    string? Result = null,
    string? Detail = null)
{
    public const string ActorCollector = "collector";
    public const string ActorProposer = "proposer";
    public const string ActorUser = "user";
    public const string ActorExecutor = "executor";

    public static RequestLogEvent Created(DateTimeOffset at, string actor = ActorCollector) =>
        new(at, actor, "request.created");

    public static RequestLogEvent Proposed(DateTimeOffset at, IReadOnlyList<string> actions) =>
        new(at, ActorProposer, "proposal.created", Actions: actions);

    public static RequestLogEvent Approved(DateTimeOffset at, IReadOnlyList<string> actions) =>
        new(at, ActorUser, "request.approved", Actions: actions);

    /// <summary>
    /// Subset approval declined the listed actions — they flip to <c>rejected</c> in
    /// the SAME approve transition (otherwise they would stay orphaned forever: the
    /// request has moved to approved→completed, and per-action transitions require
    /// the proposed status). Whole-request approval leaves no remainder.
    /// </summary>
    public static RequestLogEvent ActionDeclined(DateTimeOffset at, IReadOnlyList<string> actions) =>
        new(at, ActorUser, "action.declined", Actions: actions);

    public static RequestLogEvent Rejected(DateTimeOffset at, IReadOnlyList<string> actions) =>
        new(at, ActorUser, "request.rejected", Actions: actions);

    public static RequestLogEvent ActionRefined(DateTimeOffset at, string action) =>
        new(at, ActorUser, "action.refined", Action: action);

    /// <summary>Wave 12 (ReviewApp add/remove): a NEW action was attached to a proposed
    /// request — the next free <c>action-NN</c> slot (ids are never renumbered or reused).
    /// Actor <c>user</c>: a human review decision.</summary>
    public static RequestLogEvent ActionAdded(DateTimeOffset at, string action) =>
        new(at, ActorUser, "action.added", Action: action);

    /// <summary>Wave 12 (ReviewApp add/remove): a proposed action was REMOVED from the
    /// live action set — the <c>action-NN.md</c> file and its audit record survive (the
    /// <c>removed:</c> frontmatter flag excludes it from every live view), post-approval
    /// removals are rejected.</summary>
    public static RequestLogEvent ActionRemoved(DateTimeOffset at, string action) =>
        new(at, ActorUser, "action.removed", Action: action);

    public static RequestLogEvent ActionExecuted(DateTimeOffset at, string action, string result, string? detail = null) =>
        new(at, ActorExecutor, "action.executed", Action: action, Result: result, Detail: detail);

    /// <summary>
    /// Execution-time body fallback (§6.8/§6.10): the approved action's payload left a
    /// body-like skill field EMPTY — the sibling <c>request.md</c>'s <c>## Body</c>
    /// section resolved the field's value at execution time. Detail:
    /// <c>field=&lt;key&gt; bytes=&lt;n&gt;</c> (+ <c>truncated</c> when a cap forced a
    /// truncation). The action file KEEPS the user's payload (empty field) — the
    /// resolution is execution-time only, and this event is the durable proof of where
    /// the executed value came from (actor <c>executor</c>).
    /// </summary>
    public static RequestLogEvent BodyResolved(DateTimeOffset at, string action, string detail) =>
        new(at, ActorExecutor, "action.body_resolved", Action: action, Detail: detail);

    public static RequestLogEvent Completed(DateTimeOffset at) =>
        new(at, ActorExecutor, "request.completed");

    /// <summary>
    /// An inbound attachment of a collector-filed request could NOT be written
    /// (review 10E-MINOR-3): the request is already filed and the event stays SEEN
    /// (.seen.json), so <c>log.jsonl</c> is the only durable trace of the lost
    /// attachment. The detail carries sanitized attachment NAMES + sizes + the error
    /// (NEVER contents). The append is best-effort on the collector side — a failing
    /// append is logged there, never fatal.
    /// </summary>
    public static RequestLogEvent CollectorAttachmentFailed(DateTimeOffset at, string detail) =>
        new(at, ActorCollector, "collector.attachment_failed", Detail: detail);

    /// <summary>
    /// Proposer failure (§6.10: "on LLM/parse failure the pointer stays in 01 with a
    /// retry counter; after N attempts it moves to 01-Requests/_failed/"). The failure
    /// EVENTS are the sidecar-free retry counter — <c>metadata.json</c> stays verbatim
    /// per SPECS2 §3.3 (no extra fields); the count of <c>proposal.failed</c> events
    /// after the last <c>proposal.requeued</c> marker is the attempt number.
    /// </summary>
    public static RequestLogEvent ProposalFailed(DateTimeOffset at, string detail) =>
        new(at, ActorProposer, "proposal.failed", Detail: detail);

    /// <summary>The pointer moved to <c>01-Requests/_failed/</c> (manual retry only, §6.10).</summary>
    public static RequestLogEvent ProposalArchived(DateTimeOffset at, int attempts, string detail) =>
        new(at, ActorProposer, "proposal.archived", Detail: $"attempts={attempts}: {detail}");

    /// <summary>
    /// A pointer that was archived reappeared in <c>01-Requests</c> — a human moved it
    /// back (the manual-retry path). The proposer detects this and logs it (actor
    /// <c>user</c>: the retry was triggered by the user, the proposer only observed it);
    /// the failure counter resets after this marker.
    /// </summary>
    public static RequestLogEvent ProposalRequeued(DateTimeOffset at, string detail) =>
        new(at, ActorUser, "proposal.requeued", Detail: detail);

    // -- executor events (Phase 10D-1, SPECS2 §7.3) -------------------------------------------------

    /// <summary>
    /// One TRANSIENT execution attempt failed (SPECS2 §7.3: "retry with exponential
    /// backoff inside the Executor; max 5 attempts per action per run"). The retry
    /// counter is the in-run attempt loop — these events are the AUDIT trail (written
    /// uncommitted together with the terminal event; the action-pointer deletion commits
    /// them). metadata.json stays verbatim (SPECS2 §3.3).
    /// </summary>
    public static RequestLogEvent ActionRetry(
        DateTimeOffset at, string action, int attempt, int maxAttempts, string detail) =>
        new(at, ActorExecutor, "action.retry",
            Action: action, Detail: $"attempt {attempt}/{maxAttempts}: {detail}");

    /// <summary>
    /// PERMANENT execution failure (SPECS2 §7.3: "action file gets status: failed +
    /// error in ## Result"): the attempt budget (<c>action.retry</c> × max) is exhausted
    /// or the skill/handler could not be resolved at run time.
    /// </summary>
    public static RequestLogEvent ActionFailed(
        DateTimeOffset at, string action, string error, int attempts) =>
        new(at, ActorExecutor, "action.failed",
            Action: action, Result: error, Detail: $"attempts={attempts}");

    /// <summary>
    /// A pointer could not be PROCESSED (corrupt/unreadable action file, contradicting
    /// state — NOT an action failure). The count of these events per action is the
    /// dead-letter budget: once <c>RequestExecutorService.DeadLetterAfter</c> occurrences
    /// have accumulated — CUMULATIVE, the count never resets (review 10D-m5) — the
    /// pointer moves to <c>03-ApprovedActions/_deadletter/</c>.
    /// </summary>
    public static RequestLogEvent ActionProcessingFailed(
        DateTimeOffset at, string? action, int count, string detail) =>
        new(at, ActorExecutor, "action.processing_failed",
            Action: action, Detail: $"count={count}: {detail}");

    /// <summary>
    /// The request reached a terminal state with at least one permanently failed action
    /// (SPECS2 §7.3): all action pointers left <c>03-ApprovedActions</c>, the metadata
    /// status is <c>failed</c>, the data folder stays as the permanent audit record.
    /// Manual retry (failed → approved) re-creates the action pointers.
    /// </summary>
    public static RequestLogEvent RequestFailed(DateTimeOffset at, IReadOnlyList<string> failedActions) =>
        new(at, ActorExecutor, "request.failed",
            Actions: failedActions,
            Detail: $"{failedActions.Count} action(s) failed permanently");

    /// <summary>
    /// Manual retry of a failed request (10D-2 ReviewApp seam): failed actions flip back
    /// to <c>approved</c>, their action pointers are re-created in
    /// <c>03-ApprovedActions</c>, the request status returns to <c>approved</c>. Actor
    /// <c>user</c> — the retry was triggered by a human, the service only executes it.
    /// </summary>
    public static RequestLogEvent Retried(DateTimeOffset at, IReadOnlyList<string> actions) =>
        new(at, ActorUser, "request.retried", Actions: actions);
}

/// <summary>One PROPOSAL-TIME action of the Wave-12 machine-readable block in
/// <c>proposal.md</c> (§6.10: "machine-readable action block = the proposal-time action
/// list"). <see cref="Payload"/> round-trips exactly (Frontmatter.Quote escaping).</summary>
public sealed record ProposalActionEntry(
    string Id,
    string Skill,
    string? Summary,
    string? Payload);

/// <summary>
/// The Wave-12 accepted-actions snapshot (§6.10 <c>accepted-actions.jsonl</c>): ONE
/// JSONL record per APPROVAL decision, covering the COMPLETE final decision — the
/// approved actions AND the declined/unselected ones. Append-only, separate from
/// <c>proposal.md</c> and the executable <c>action-NN.md</c> files, OUT of the normal
/// detail UI: a decision record for FUTURE LEARNING only (no training, no model call
/// consumes it in this wave, §16).
/// </summary>
public sealed record AcceptedActionsSnapshot(
    DateTimeOffset At,
    string RequestId,
    string TaskType,
    DateTimeOffset ApprovedAt,
    IReadOnlyList<AcceptedActionSnapshotEntry> Actions);

/// <summary>One action of an approval decision. <see cref="ProposalActionId"/> is the
/// proposal-time id when the action existed at proposal time (null for an action added
/// post-proposal); <see cref="Selected"/> mirrors the decision (true = approved,
/// false = declined/unselected).</summary>
public sealed record AcceptedActionSnapshotEntry(
    string FinalActionId,
    string? ProposalActionId,
    string Skill,
    string? Summary,
    string? Payload,
    bool Selected,
    string Decision);

/// <summary>
/// Serialization for <c>accepted-actions.jsonl</c> — one compact JSON object per line,
/// camelCase (the worklog JSONL policy), null fields omitted. Tolerant parse (a
/// half-written last line fails and is skipped; the snapshot file is append-only and
/// never rewritten, so no truncation path exists).
/// </summary>
public static class AcceptedActionsFile
{
    public const string FileName = "accepted-actions.jsonl";

    private static readonly System.Text.Json.JsonSerializerOptions Options = new(System.Text.Json.JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Serialize(AcceptedActionsSnapshot snapshot) =>
        System.Text.Json.JsonSerializer.Serialize(snapshot, Options);

    /// <summary>Parses one line (null when unusable — a half-written line fails here).</summary>
    public static AcceptedActionsSnapshot? Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;
        try
        {
            var snapshot = System.Text.Json.JsonSerializer.Deserialize<AcceptedActionsSnapshot>(line, Options);
            return snapshot is null || string.IsNullOrWhiteSpace(snapshot.RequestId) ||
                   snapshot.ApprovedAt == default
                ? null
                : snapshot;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Per-task-type collection configuration (§6.10/SPECS2 §5.1.2 —
/// <c>requests/&lt;Type&gt;/config.json</c>). Parsed/validated here; the ADAPTERS that
/// consume it land in Phase 10E (config-driven collection is out of 10B scope).
/// </summary>
public sealed record TaskTypeConfig(
    string TaskType,
    string Adapter,
    int? PollIntervalMinutes,
    IReadOnlyDictionary<string, string> Settings)
{
    /// <summary>Adapter engine names (§6.10/SPECS2 §5.1). <c>worklog</c> is the Wave-6
    /// built-in daily collector (§6.10 WorkLogSubmission): the config resolves through
    /// the collector registry like every adapter, but the daily collection + born-proposed
    /// filing run in <see cref="WorkLogSubmissionCollectorService"/> — the generic
    /// <see cref="RequestCollectorService"/> files via <c>CreateAsync</c> (requested,
    /// 01-Requests), which cannot carry a born-proposed request (02, fixed sequence,
    /// proposal + two deterministic actions).</summary>
    public static readonly IReadOnlyList<string> Adapters =
        ["graph", "jira", "gitlab", "manual", "custom", "worklog"];

    public static TaskTypeConfig? TryParse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            var taskType = RequestMetadataFile.TryGetString(doc.RootElement, "taskType");
            var adapter = RequestMetadataFile.TryGetString(doc.RootElement, "adapter");
            if (taskType is null || adapter is null || !Adapters.Contains(adapter))
                return null;

            int? poll = null;
            if (doc.RootElement.TryGetProperty("pollIntervalMinutes", out var pollNode) &&
                pollNode.ValueKind == JsonValueKind.Number && pollNode.TryGetInt32(out var pollValue) &&
                pollValue > 0)
                poll = pollValue;

            var settings = new Dictionary<string, string>(StringComparer.Ordinal);
            if (doc.RootElement.TryGetProperty("settings", out var settingsNode) &&
                settingsNode.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in settingsNode.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        settings[prop.Name] = prop.Value.GetString()!;
                    }
                    else if (prop.Value.ValueKind == JsonValueKind.Number)
                    {
                        // Review 10E-NIT-2: a NUMERIC settings value (hand-written
                        // configs naturally write "maxAttachmentMb": 25 as a number)
                        // is accepted as its raw JSON text. TaskTypeConfig only keeps
                        // STRINGS — silently dropping the number would apply the
                        // DEFAULT limit instead of the configured one (the config's
                        // whole point is honoring the user's value). Non-integer
                        // numbers fall through to the consumer's honest default
                        // (ParseMaxAttachmentMb rejects non-ints).
                        settings[prop.Name] = prop.Value.GetRawText();
                    }
                }
            }

            return new TaskTypeConfig(taskType, adapter, poll, settings);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Request id format (§6.10/SPECS2 §3.2): <c>yyyy-MM-dd-#####</c> — the creation date
/// (local time) plus a zero-padded, monotonically increasing sequence PER TASK TYPE PER
/// DAY starting at 00001. Action pointer files append <c>-action-NN</c>.
///
/// <para><b>Wave 6 exception (§16 WorkLogSubmission):</b> the daily worklog submission
/// request is pinned to sequence <c>00000</c> ("the sequence is fixed at 0000") — one
/// request per day, deduped on the DATE via the seen index. The general allocation
/// (<see cref="RequestVaultStore.AllocateIdAsync"/>) still starts at 00001; sequence 0
/// is the fixed-daily-sequence sentinel, accepted by the format/parser so every
/// id-validating surface (detail view, metadata parse, seen index, executor/proposer
/// gates) addresses it like any other id.</para>
/// </summary>
public static class RequestIds
{
    public const int SequenceWidth = 5;

    /// <summary>The fixed daily-sequence sentinel (§16 WorkLogSubmission — "sequence
    /// 0000", rendered 5-wide as <c>00000</c>).</summary>
    public const int FixedDailySequence = 0;

    /// <summary>Renders <c>yyyy-MM-dd-#####</c> (sequence ≥ 0; the general allocation
    /// starts at 00001, the fixed daily submission uses 00000 — §16).</summary>
    public static string Format(DateTimeOffset date, int sequence)
    {
        if (sequence < 0)
            throw new ArgumentOutOfRangeException(nameof(sequence), "sequence starts at 00000 (00001 for general allocation)");
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{date:yyyy-MM-dd}-{sequence.ToString().PadLeft(SequenceWidth, '0')}");
    }

    /// <summary>
    /// Parses a request id. Accepts the BARE <c>yyyy-MM-dd-#####</c> form ONLY —
    /// holders of action pointer names strip the <c>-action-NN</c> suffix first
    /// (the <see cref="RequestVaultStore.AllocateIdAsync"/> pattern). Returns false on
    /// any deviation (wrong width, non-numeric sequence, non-existent calendar date,
    /// sequence &lt; 0). Sequence 0 is valid — the fixed daily-sequence sentinel
    /// (§16 WorkLogSubmission).
    /// </summary>
    public static bool TryParse(string id, out DateTimeOffset date, out int sequence)
    {
        date = default;
        sequence = 0;
        if (string.IsNullOrWhiteSpace(id) || id.Length != 16)
            return false;

        // yyyy-MM-dd-##### : positions 10..15 are the zero-padded sequence.
        var datePart = id[..10];
        var seqPart = id[11..];
        if (id[10] != '-')
            return false;
        if (!int.TryParse(seqPart, NumberStyles.None, CultureInfo.InvariantCulture, out var seq) || seq < 0)
            return false;
        if (!DateTimeOffset.TryParseExact(datePart, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed))
            return false;

        date = parsed;
        sequence = seq;
        return true;
    }

    /// <summary>True when <paramref name="id"/> is a well-formed request id.</summary>
    public static bool IsValid(string id) => TryParse(id, out _, out _);

    /// <summary>Builds the action pointer file name suffix (<c>-action-01</c>).</summary>
    public static string ActionSuffix(int actionNumber) =>
        string.Create(CultureInfo.InvariantCulture, $"-action-{actionNumber.ToString().PadLeft(2, '0')}");

    /// <summary>True when <paramref name="name"/> (a 2-digit action number,
    /// <c>01</c>..`99`) addresses a valid action slot.</summary>
    public static bool IsActionNumber(string name) =>
        name.Length == 2 &&
        name[0] is >= '0' and <= '9' &&
        name[1] is >= '0' and <= '9';
}

/// <summary>Input caps for the request domain (§9: local API, bounded durable rewrites).</summary>
public static class RequestLimits
{
    public const int MaxSubjectLength = 2 * 1024;
    public const int MaxBodyLength = 64 * 1024;

    /// <summary>
    /// Marker that lands INSIDE <see cref="MaxBodyLength"/> when a body was capped —
    /// states that Eva truncated the content. Single source shared by the collector
    /// service (adapter-item caps) and the mail body formatter (full-body fetch): a
    /// pre-capped body passes the other cap unchanged, so the marker is never
    /// doubled.
    /// </summary>
    public const string BodyTruncationMarker = "\n…[truncated by Eva]";

    public const int MaxSummaryLength = 2 * 1024;
    public const int MaxPayloadLength = 64 * 1024;
    public const int MaxTaskTypeLength = 64;
    public const int MaxParticipants = 50;
    public const int MaxParticipantLength = 320;
    public const int MaxExternalIdLength = 512;

    /// <summary>Max proposed actions written by one proposal pass (bounded fan-out).</summary>
    public const int MaxActions = 20;
}

/// <summary>
/// Text normalization for the one-line fields of the request domain (review 10C-MINOR-2).
/// The durable formats are line-based: <c>action-NN.md</c> writes the Summary under a
/// <c>## Summary</c> heading and re-parses by heading, <c>request.md</c> writes the
/// Subject into a header line — a multi-line value would inject REAL sections/lines on
/// re-parse (e.g. a summary ending in <c>\n## Result\n…</c> forges the Result section).
/// The proposal parser COLLAPSES CR/LF runs to a single space instead of rejecting the
/// answer: the prompt contract already demands one short line, and burning the retry
/// budget (quarantining the request after N) over a real provider's harmless formatting
/// quirk is worse than normalizing. Subject intake (<c>CreateAsync</c>) collapses the
/// same way, so the record is single-line from birth.
/// </summary>
public static class RequestText
{
    /// <summary>Collapses CR/LF runs to single spaces and trims — a safe one-liner.</summary>
    public static string OneLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var sb = new StringBuilder(text.Length);
        var lastWasSpace = false;
        foreach (var ch in text)
        {
            if (ch is (char)'\r' or '\n')
            {
                if (!lastWasSpace && sb.Length > 0)
                    sb.Append(' ');
                lastWasSpace = true;
            }
            else
            {
                sb.Append(ch);
                lastWasSpace = false;
            }
        }
        return sb.ToString().Trim();
    }
}

/// <summary>
/// Builds the <c>action-NN.md</c> Payload block for producer-proposed actions
/// (Phase 10D-2a). The durable payload is a FLAT <c>key: value</c> YAML block (the
/// executor bridge feeds it through <c>Frontmatter.Parse</c> to rebuild the §6.8
/// handler <c>Context</c> — <see cref="RequestExecutorService"/> BuildProposal). The
/// legacy todo-action context is stored as JSON (<see cref="Todos.TodoActionContext"/>);
/// this helper re-renders a parsed context dictionary (or an explicit key/value set)
/// into the flat YAML shape the executor can read back.
///
/// <para><b>Formatting guarantee (lead decision 10D-2a-2):</b> values are NOT collapsed
/// to one line. Every value is double-quoted with <see cref="Frontmatter.Quote"/>, which
/// escapes newlines as the two characters <c>\n</c> (and <c>\\</c>/<c>\"</c>), so a
/// multi-line body stays on ONE physical line in the fenced payload block yet survives
/// the round-trip EXACTLY: <c>Frontmatter.Parse</c> unquotes (<c>Unquote</c> resolves
/// <c>\n</c> back to a real newline). A wiki/todo body therefore keeps its paragraph
/// structure (<c>\n\n</c>) through proposal → approve → execute → durable entry. This is
/// the "newline-escape in the flat-YAML value" mechanism — no block scalars, no Base64.</para>
/// </summary>
public static class RequestActionPayload
{
    /// <summary>Renders one flat <c>key: value</c> line. The value is double-quoted with
    /// <see cref="Frontmatter.Quote"/> — newlines are escaped (NOT collapsed), so a
    /// multi-line body round-trips through the executor bridge with formatting intact.</summary>
    public static string Line(string key, string? value) =>
        key + ": " + Frontmatter.Quote(value ?? string.Empty);

    /// <summary>Renders a full payload block from an ordered key/value set
    /// (null/whitespace values are skipped; an empty set yields null — "no payload").
    /// Defensive by design (review n3): an absent/blank key simply does not appear in
    /// the payload — handlers treat a missing key as their own validation failure
    /// (failed outcome, never a half-filled default), so skipping here cannot mask a
    /// producer bug as a successful action.</summary>
    public static string? Build(IEnumerable<KeyValuePair<string, string?>> values)
    {
        var lines = new List<string>();
        foreach (var (key, value) in values)
        {
            if (string.IsNullOrWhiteSpace(value))
                continue;
            lines.Add(Line(key, value));
        }
        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    /// <summary>Renders a payload from a §6.8 handler context dictionary (the legacy
    /// todo-action migration path: <see cref="Todos.TodoActionContext.Parse"/> output).</summary>
    public static string? FromContext(IReadOnlyDictionary<string, string> context)
    {
        if (context.Count == 0)
            return null;
        return Build(context.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value)));
    }

    /// <summary>
    /// Reads one key from a flat-YAML payload (the SAME tolerant wrap the executor
    /// bridge uses: <c>Frontmatter.Parse("---\n" + payload + "\n---")</c>). Wave 5a:
    /// the chat-confirm binding (<c>conversationId</c>) rides the action payload and
    /// the cache mirror extracts it into <c>request_actions.conversation_id</c>.
    /// </summary>
    public static bool TryGetContextValue(string? payload, string key, out string value)
    {
        value = string.Empty;
        if (string.IsNullOrWhiteSpace(payload))
            return false;

        var (fields, _) = Eva.Backend.Services.Storage.Vault.Frontmatter.Parse(
            "---\n" + payload + "\n---");
        return fields.TryGetValue(key, out var found) && !string.IsNullOrWhiteSpace(found) &&
               (value = found.Trim()) is not null;
    }
}

/// <summary>
/// Wire vocabulary for the request enums. Parsers throw <see cref="ArgumentException"/>
/// with a human-readable message on invalid input — endpoints map that to 400 (same
/// discipline as <c>WikiVocabulary</c>/<c>TodoVocabulary</c>).
/// </summary>
public static class RequestVocabulary
{
    public static readonly IReadOnlyList<string> Statuses =
        ["requested", "proposed", "approved", "completed", "rejected", "failed"];

    public static readonly IReadOnlyList<string> ActionStatuses =
        ["proposed", "approved", "rejected", "executed", "failed"];

    public static readonly IReadOnlyList<string> Priorities = ["low", "normal", "high", "urgent"];

    public static string ToWire(RequestStatus status) => status switch
    {
        RequestStatus.Proposed => "proposed",
        RequestStatus.Approved => "approved",
        RequestStatus.Completed => "completed",
        RequestStatus.Rejected => "rejected",
        RequestStatus.Failed => "failed",
        _ => "requested",
    };

    public static RequestStatus ParseStatus(string? value)
    {
        var normalized = Normalize(value);
        return normalized switch
        {
            "" or "requested" => RequestStatus.Requested,
            "proposed" => RequestStatus.Proposed,
            "approved" => RequestStatus.Approved,
            "completed" => RequestStatus.Completed,
            "rejected" => RequestStatus.Rejected,
            "failed" => RequestStatus.Failed,
            _ => throw new ArgumentException(
                $"unknown request status '{value}' (expected one of: {string.Join(", ", Statuses)})"),
        };
    }

    public static string ToWire(RequestActionStatus status) => status switch
    {
        RequestActionStatus.Approved => "approved",
        RequestActionStatus.Rejected => "rejected",
        RequestActionStatus.Executed => "executed",
        RequestActionStatus.Failed => "failed",
        _ => "proposed",
    };

    public static RequestActionStatus ParseActionStatus(string? value)
    {
        var normalized = Normalize(value);
        return normalized switch
        {
            "" or "proposed" => RequestActionStatus.Proposed,
            "approved" => RequestActionStatus.Approved,
            "rejected" => RequestActionStatus.Rejected,
            "executed" => RequestActionStatus.Executed,
            "failed" => RequestActionStatus.Failed,
            _ => throw new ArgumentException(
                $"unknown action status '{value}' (expected one of: {string.Join(", ", ActionStatuses)})"),
        };
    }

    public static string NormalizePriority(string? value)
    {
        var normalized = Normalize(value);
        return normalized switch
        {
            "" or "normal" => "normal",
            "low" or "high" or "urgent" => normalized,
            _ => throw new ArgumentException(
                $"unknown priority '{value}' (expected one of: {string.Join(", ", Priorities)})"),
        };
    }

    public static RequestStage ToStage(RequestStatus status) => status switch
    {
        RequestStatus.Proposed => RequestStage.Proposed,
        RequestStatus.Approved => RequestStage.Approved,
        _ => RequestStage.Requested,
    };

    private static string Normalize(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant();
}

/// <summary>Validates task-type folder names (§6.10: PascalCase, one folder per type).</summary>
public static class TaskTypeNames
{
    /// <summary>
    /// The CODE-REGISTERED task types Eva itself knows (Phase 10D-2a producers +
    /// Wave 6): <c>Voice</c> (audio→TODO extraction, §5.4), <c>WikiDraft</c> (the
    /// template-3 wiki draft flow, §5.5), <c>TodoFollowUp</c> (the ≥1-proposal-per-todo
    /// guarantee, §5.5), <c>WorkLogSubmission</c> (the built-in daily worklog
    /// collector, §6.10/§16) and <c>ToBeDocumented</c> (the manual-intake documentation
    /// contract, §16 Wave 6 — skill-scoped, no collector). The registry is the canonical
    /// name list for these internal types AND the §5.1 icon-set anchor: the backlog
    /// counter (<see cref="Counters.RequestBacklogCounterService"/>'s CountAllBacklog)
    /// unions it with the collector-seeder defaults and the physically present folders
    /// so the widget renders EVERY known type as an icon on a fresh vault (Wave 9,
    /// §5.1/§16). It is NOT an allow-list gate: <see cref="EnsureValid"/> stays
    /// format-only because external/config-driven adapters (Phase 10E/11 — JIRA etc.)
    /// and manual intake register their own PascalCase types at runtime ("no-code"
    /// criterion per §6.10 applies to the config adapters, not to these).
    /// </summary>
    public static readonly IReadOnlyList<string> Known =
        ["Voice", "WikiDraft", "TodoFollowUp", "ToDo", "WorkLogSubmission", "ToBeDocumented"];

    /// <summary>The todo-owned task type. Its request's proposals are generated
    /// INLINE at todo-creation time by TodoProposalService.EnsureProposalsAsync
    /// (due date → reminder, else text.copy) — the generic proposer scan must
    /// NEVER propose for it: it has no todo context and would emit
    /// <c>todo.create</c> (duplicating an already-existing todo) while racing
    /// the inline pass (observed 2026-12-25: the scan won the commit race,
    /// RequestConflictException aborted the inline proposal). Single source of
    /// truth — TodoRequestFacade.TaskType derives from it.</summary>
    public const string TodoTaskType = "ToDo";

    /// <summary>True when <paramref name="taskType"/> is one of the registered
    /// producer types (exact, case-sensitive match).</summary>
    public static bool IsKnown(string? taskType) =>
        taskType is not null && Known.Contains(taskType, StringComparer.Ordinal);

    /// <summary>
    /// A task type is a single path-safe PascalCase identifier: an ASCII letter followed
    /// by letters/digits (no separators, no traversal, no case-only variants of each
    /// other beyond the first character). Used for every vault path built from a
    /// taskType (§9 — a hostile name can never become a path).
    /// </summary>
    public static string EnsureValid(string? taskType)
    {
        var validated = TryEnsureValid(taskType, out var error);
        if (validated is null)
            throw new ArgumentException(error);
        return validated;
    }

    /// <summary>
    /// Same validation as <see cref="EnsureValid"/> without throwing — the scan loop
    /// uses it to skip foreign/invalid folder names SILENTLY (review 10C-NIT-6: a
    /// lowercase folder would otherwise log a warning on every 60 s pass).
    /// </summary>
    public static bool IsValid(string? taskType) =>
        TryEnsureValid(taskType, out _) is not null;

    private static string? TryEnsureValid(string? taskType, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(taskType))
        {
            error = "taskType is required";
            return null;
        }
        var trimmed = taskType.Trim();
        if (trimmed.Length > RequestLimits.MaxTaskTypeLength)
        {
            error = $"taskType exceeds {RequestLimits.MaxTaskTypeLength} characters";
            return null;
        }
        if (!char.IsAsciiLetterUpper(trimmed[0]))
        {
            error = $"taskType '{taskType}' must be PascalCase (start with an uppercase letter)";
            return null;
        }
        foreach (var ch in trimmed[1..])
        {
            if (!char.IsAsciiLetterOrDigit(ch))
            {
                error = $"taskType '{taskType}' contains an invalid character '{ch}' " +
                        "(allowed: letters and digits after the first character)";
                return null;
            }
        }
        return trimmed;
    }
}

/// <summary>Raised when a request transition conflicts with the current durable state
/// (invalid state-machine step, pointer mismatch, external change) — endpoints map it
/// to 409, the same shape the vault conflict path uses.</summary>
public sealed class RequestConflictException(string message) : Exception(message);

// -- durable file formats (§6.10/SPECS2 §3.3–§3.7) ---------------------------------------

/// <summary>
/// <c>metadata.json</c> serialization (§3.3): current state only, camelCase, UTF-8 no
/// BOM. Everything except <c>status</c> is immutable after creation — the writer never
/// re-derives it, the transition code only flips <c>status</c>.
/// </summary>
public static class RequestMetadataFile
{
    private static readonly JsonSerializerOptions WriteOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    public static string Serialize(RequestRecord record)
    {
        var document = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = record.Id,
            ["taskType"] = record.TaskType,
            ["externalId"] = record.ExternalId,
            ["source"] = new Dictionary<string, string?>
            {
                ["kind"] = record.Source.Kind,
                ["reference"] = record.Source.Reference,
                ["url"] = record.Source.Url,
            },
            ["createdAt"] = record.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
            ["status"] = RequestVocabulary.ToWire(record.Status),
            ["priority"] = record.Priority,
            ["subject"] = record.Subject,
            ["participants"] = record.Participants.ToList(),
        };

        // Wave 5a: the OPTIONAL `todo` extension object (taskType "ToDo" only) — written
        // only when at least one todo field is set, so non-todo metadata stays verbatim
        // §3.3. `done` defaults false when the object is present but the flag absent.
        if (record.TodoDue is not null || record.TodoDone is not null ||
            record.TodoProject is not null || record.TodoAttachmentKind is not null)
        {
            var todo = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["done"] = record.TodoDone ?? false,
                ["due"] = record.TodoDue,
                ["project"] = record.TodoProject,
                ["attachmentKind"] = record.TodoAttachmentKind,
                ["attachmentMimeType"] = record.TodoAttachmentMimeType,
                ["attachmentSizeBytes"] = record.TodoAttachmentSizeBytes,
                ["attachmentName"] = record.TodoAttachmentName,
            };
            document["todo"] = todo;
        }

        return JsonSerializer.Serialize(document, WriteOptions) + "\n";
    }

    /// <summary>
    /// Parses a durable <c>metadata.json</c>. Tolerant by contract (the vault may be
    /// edited externally): missing/unknown values fall back to safe defaults; an
    /// unparseable document returns null (callers skip the record — the cache never
    /// sinks the vault, §6.7). A structurally valid document with an INVALID
    /// <c>taskType</c> (hostile/externally edited folder name, review 10B-MINOR-3)
    /// also returns null instead of throwing — the rebuild must skip the record, never
    /// abort over one corrupt file.
    /// </summary>
    public static RequestRecord? Parse(string json, string taskType, string fallbackDataPath)
    {
        JsonElement root;
        try
        {
            // Clone: the document is disposed at the end of the using — a bare
            // RootElement would reference freed state (review 10B-MINOR-2: the old
            // code never disposed it at all).
            using var doc = JsonDocument.Parse(json);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        var id = TryGetString(root, "id");
        if (id is null || !RequestIds.IsValid(id))
            return null;

        // The taskType is a vault PATH segment (§9) — an invalid one makes the record
        // untrustworthy; skip it (null) rather than aborting the caller's loop.
        string validatedTaskType;
        try
        {
            validatedTaskType = TaskTypeNames.EnsureValid(TryGetString(root, "taskType") ?? taskType);
        }
        catch (ArgumentException)
        {
            return null;
        }

        RequestStatus status;
        try { status = RequestVocabulary.ParseStatus(TryGetString(root, "status")); }
        catch (ArgumentException) { status = RequestStatus.Requested; }

        string priority;
        try { priority = RequestVocabulary.NormalizePriority(TryGetString(root, "priority")); }
        catch (ArgumentException) { priority = "normal"; }

        var createdAt = TryGetTimestamp(root, "createdAt") ?? DateTimeOffset.MinValue;

        var source = new RequestSource("manual", null, null);
        if (root.TryGetProperty("source", out var sourceNode) &&
            sourceNode.ValueKind == JsonValueKind.Object)
        {
            source = new RequestSource(
                TryGetString(sourceNode, "kind") ?? "manual",
                TryGetString(sourceNode, "reference"),
                TryGetString(sourceNode, "url"));
        }

        var participants = new List<string>();
        if (root.TryGetProperty("participants", out var participantsNode) &&
            participantsNode.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in participantsNode.EnumerateArray())
                if (element.ValueKind == JsonValueKind.String)
                    participants.Add(element.GetString()!);
        }

        // Wave 5a: the optional `todo` extension — tolerant by contract (a missing or
        // corrupt object yields null fields; a ToDo record with no `todo` object reads
        // as "not done, no due" rather than failing the rebuild).
        string? todoDue = null;
        bool? todoDone = null;
        string? todoProject = null;
        string? todoAttKind = null;
        string? todoAttMime = null;
        long? todoAttSize = null;
        string? todoAttName = null;
        if (root.TryGetProperty("todo", out var todoNode) &&
            todoNode.ValueKind == JsonValueKind.Object)
        {
            todoDue = TryGetString(todoNode, "due");
            todoProject = TryGetString(todoNode, "project");
            todoAttKind = TryGetString(todoNode, "attachmentKind");
            todoAttMime = TryGetString(todoNode, "attachmentMimeType");
            todoAttName = TryGetString(todoNode, "attachmentName");
            if (todoNode.TryGetProperty("done", out var doneNode) &&
                doneNode.ValueKind is JsonValueKind.True or JsonValueKind.False)
                todoDone = doneNode.GetBoolean();
            if (todoNode.TryGetProperty("attachmentSizeBytes", out var sizeNode) &&
                sizeNode.ValueKind == JsonValueKind.Number &&
                sizeNode.TryGetInt64(out var size))
                todoAttSize = size;
        }

        return new RequestRecord(
            id,
            validatedTaskType,
            TryGetString(root, "externalId"),
            source,
            createdAt,
            status,
            priority,
            TryGetString(root, "subject") ?? string.Empty,
            participants,
            fallbackDataPath,
            Hash: null,
            TodoDue: todoDue,
            TodoDone: todoDone,
            TodoProject: todoProject,
            TodoAttachmentKind: todoAttKind,
            TodoAttachmentMimeType: todoAttMime,
            TodoAttachmentSizeBytes: todoAttSize,
            TodoAttachmentName: todoAttName);
    }

    internal static string? TryGetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var node) && node.ValueKind == JsonValueKind.String
            ? node.GetString()
            : null;

    private static DateTimeOffset? TryGetTimestamp(JsonElement element, string property) =>
        TryGetString(element, property) is { } raw &&
        DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;
}

/// <summary>
/// <c>request.md</c> serialization (§3.4): human/LLM-readable description with the
/// metadata header, the body and (empty in 10B — attachments land in 10E) the
/// attachments section.
/// </summary>
public static class RequestDescriptionFile
{
    public static string Serialize(RequestRecord record, string? body)
    {
        var sb = new StringBuilder();
        sb.Append("# Request ").Append(record.Id).Append('\n').Append('\n');
        sb.Append("- **Type:** ").Append(record.TaskType).Append('\n');
        if (record.Participants.Count > 0)
            sb.Append("- **From:** ").Append(string.Join(", ", record.Participants)).Append('\n');
        sb.Append("- **Subject:** ").Append(record.Subject).Append('\n');
        sb.Append("- **Received:** ")
          .Append(record.CreatedAt.ToString("O", CultureInfo.InvariantCulture)).Append('\n');
        sb.Append('\n').Append("## Body").Append('\n').Append('\n');
        sb.Append(string.IsNullOrWhiteSpace(body) ? "_(no description)_" : body.Trim()).Append('\n');
        return sb.ToString();
    }

    /// <summary>
    /// Wave 5a: extracts the body section from a durable <c>request.md</c> — the text
    /// between the <c>## Body</c> heading and the <c>## Attachments</c> section
    /// (AppendReferencesAsync appends it; it is the ONLY heading Serialize/Append
    /// emits below the body) or end of file. Truncation is deliberately NARROW: a
    /// body that CONTAINS a markdown heading (a "## Notes" note, a voice excerpt)
    /// must survive the round-trip byte-identically — <see cref="Serialize"/> writes
    /// the body RAW, so any other <c>## </c> line inside the body is body content
    /// (review MAJOR-3: a wider truncation lost everything after the first heading
    /// and ExtendAsync then PATCHed the truncated body back — permanent loss).
    /// Tolerant: missing <c>## Body</c> heading → null. The cache rebuild uses it to
    /// mirror the body (the <c>/api/todos</c> list + LIKE q-search read it from the
    /// mirror).
    /// </summary>
    public static string? TryParseBody(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return null;

        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var start = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Trim() == "## Body")
            {
                start = i + 1;
                break;
            }
        }
        if (start < 0)
            return null;

        var body = new List<string>();
        for (var i = start; i < lines.Length; i++)
        {
            var line = lines[i];
            // Line-anchored ONLY at the attachments heading (the same rule
            // RequestAttachments.HasReferenceSection applies) — every other
            // line is body content.
            if (line.TrimEnd('\r') == "## Attachments")
                break;
            body.Add(line);
        }

        // Trim the blank line right after the heading + trailing blanks; the placeholder
        // reads back as null (nothing was described).
        var text = string.Join("\n", body).Trim();
        return text.Length == 0 || text == "_(no description)_" ? null : text;
    }
}

/// <summary>
/// <c>action-NN.md</c> serialization (§3.6): YAML frontmatter (id/skill/status/
/// approvedAt/executedAt) + Summary + Payload (fenced YAML block) + Result sections.
/// </summary>
public static class RequestActionFile
{
    public static string Serialize(RequestActionRecord action)
    {
        var sb = new StringBuilder();
        sb.Append("---\n");
        sb.Append("id: ").Append(action.Id).Append('\n');
        sb.Append("skill: ").Append(Frontmatter.Quote(action.Skill)).Append('\n');
        sb.Append("status: ").Append(RequestVocabulary.ToWire(action.Status)).Append('\n');
        sb.Append("approvedAt: ").Append(FormatTimestamp(action.ApprovedAt)).Append('\n');
        sb.Append("executedAt: ").Append(FormatTimestamp(action.ExecutedAt)).Append('\n');
        // Wave 12 review fields — written ONLY when non-default (the files of a plain
        // proposal stay byte-identical to the pre-Wave-12 shape):
        //   selected: false  (the persisted checkbox; missing reads as true)
        //   removed: true    (removed from the live set; the file stays as audit record)
        if (!action.Selected)
            sb.Append("selected: false").Append('\n');
        if (action.Removed)
            sb.Append("removed: true").Append('\n');
        sb.Append("---\n");
        sb.Append('\n').Append("## Summary").Append('\n');
        sb.Append(string.IsNullOrWhiteSpace(action.Summary) ? "_(no summary)_" : action.Summary.Trim()).Append('\n');
        sb.Append('\n').Append("## Payload").Append('\n');
        if (string.IsNullOrWhiteSpace(action.Payload))
        {
            sb.Append("_(no payload)_").Append('\n');
        }
        else
        {
            sb.Append("```yaml").Append('\n').Append(action.Payload.Trim()).Append('\n').Append("```").Append('\n');
        }
        sb.Append('\n').Append("## Result").Append('\n');
        sb.Append(string.IsNullOrWhiteSpace(action.Result) ? "<!-- Filled in by the Executor after execution -->" : action.Result.Trim()).Append('\n');
        return sb.ToString();
    }

    /// <summary>
    /// Parses a durable <c>action-NN.md</c>. Tolerant: missing frontmatter falls back to
    /// the file-name id; unknown status → proposed; sections are extracted by heading.
    /// The record's id is PINNED to the canonical file-name id (10B backlog) — see the
    /// <see cref="Parse(string, string, out bool)"/> overload for the mismatch report.
    /// </summary>
    public static RequestActionRecord Parse(string content, string fallbackId) =>
        Parse(content, fallbackId, out _);

    /// <summary>
    /// Parses a durable <c>action-NN.md</c>, pinning the record id to the CANONICAL
    /// file-name id (<paramref name="fallbackId"/>, derived from the <c>action-NN.md</c>
    /// slot — 10B backlog item "frontmatter-id-vs-Dateiname-Reconcile"). A frontmatter
    /// <c>id</c> is never trusted as the record identity: a hand-edited vault file
    /// (<c>action-01.md</c> claiming <c>id: action-05</c>) must never cause a cross-file
    /// write (WriteActionAsync derives the target path from the record id). A declared id
    /// that is not a canonical <c>action-NN</c> or disagrees with the slot is a MISMATCH:
    /// the record is still returned with the canonical id (the file's content is pinned
    /// to its slot; the next rewrite repairs the frontmatter), and <paramref name="idMismatch"/>
    /// reports the mismatch so callers can surface it (the ReviewApp/executor paths).
    /// </summary>
    public static RequestActionRecord Parse(string content, string fallbackId, out bool idMismatch)
    {
        var (fields, body) = Frontmatter.Parse(content);
        var declaredId = Frontmatter.Get(fields, "id");

        var id = fallbackId; // the file-name slot is canonical — never the frontmatter (§9)
        idMismatch = declaredId is not null &&
                     (!IsCanonicalActionId(declaredId) ||
                      !string.Equals(declaredId, fallbackId, StringComparison.Ordinal));

        RequestActionStatus status;
        try { status = RequestVocabulary.ParseActionStatus(Frontmatter.Get(fields, "status")); }
        catch (ArgumentException) { status = RequestActionStatus.Proposed; }

        // Wave 12 review fields — tolerant: missing/garbage falls back to the defaults
        // (selected: true, removed: false), so a legacy action-NN.md reads exactly as
        // before and a hand-edited file can never wedge the pipeline.
        var selected = !bool.TryParse(Frontmatter.Get(fields, "selected"), out var parsedSelected)
            || parsedSelected;
        var removed = bool.TryParse(Frontmatter.Get(fields, "removed"), out var parsedRemoved) && parsedRemoved;

        return new RequestActionRecord(
            id,
            Frontmatter.Get(fields, "skill") ?? "unknown",
            status,
            ExtractSection(body, "Summary"),
            ExtractPayload(body),
            ParseTimestamp(Frontmatter.Get(fields, "approvedAt")),
            ParseTimestamp(Frontmatter.Get(fields, "executedAt")),
            ExtractSection(body, "Result"),
            Selected: selected,
            Removed: removed);
    }

    /// <summary>True when <paramref name="id"/> is a canonical <c>action-NN</c> (NN = 01..99).</summary>
    internal static bool IsCanonicalActionId(string id) =>
        id.Length == "action-NN".Length &&
        id.StartsWith("action-", StringComparison.Ordinal) &&
        RequestIds.IsActionNumber(id[7..]);

    /// <summary>Builds the action file id (<c>action-01</c>) for action number NN.</summary>
    public static string BuildId(int actionNumber) =>
        string.Create(CultureInfo.InvariantCulture, $"action-{actionNumber.ToString().PadLeft(2, '0')}");

    /// <summary>
    /// Extracts the <c>## {name}</c> section text from an action-file body (up to the
    /// next heading or end); the placeholder markers and the executor comment are
    /// normalized to null.
    /// </summary>
    private static string? ExtractSection(string body, string name)
    {
        var lines = body.Replace("\r\n", "\n").Split('\n');
        var header = "## " + name;
        var found = false;
        var section = new List<string>();
        foreach (var line in lines)
        {
            if (!found)
            {
                if (line.Trim().Equals(header, StringComparison.Ordinal))
                    found = true;
                continue;
            }
            if (line.StartsWith("## ", StringComparison.Ordinal))
                break;
            section.Add(line);
        }
        if (!found)
            return null;

        var text = string.Join("\n", section).Trim();
        return text is "" or "_(no summary)_" or "_(no payload)_" or
               "<!-- Filled in by the Executor after execution -->"
            ? null
            : text;
    }

    /// <summary>Extracts the fenced YAML block under <c>## Payload</c> (fences stripped).</summary>
    private static string? ExtractPayload(string body)
    {
        var section = ExtractSection(body, "Payload");
        if (section is null)
            return null;

        var lines = section.Split('\n');
        if (lines.Length >= 2 &&
            lines[0].TrimStart().StartsWith("```", StringComparison.Ordinal) &&
            lines[^1].Trim() == "```")
            return string.Join("\n", lines[1..^1]).Trim();
        return section;
    }

    private static string FormatTimestamp(DateTimeOffset? value) =>
        value?.ToString("O", CultureInfo.InvariantCulture) ?? "null";

    private static DateTimeOffset? ParseTimestamp(string? value) =>
        string.IsNullOrWhiteSpace(value) || value == "null"
            ? null
            : DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                  DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : null;
}

/// <summary>
/// <c>log.jsonl</c> line serialization (§3.7): one compact JSON object per line,
/// camelCase, null fields omitted (the worklog JSONL policy).
/// </summary>
public static class RequestLogLine
{
    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Serialize(RequestLogEvent evt) => JsonSerializer.Serialize(evt, Options);

    /// <summary>Parses one line (null when unusable — a half-written line fails here
    /// and is truncated on the next write access, §6.10).</summary>
    public static RequestLogEvent? Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;
        try
        {
            var evt = JsonSerializer.Deserialize<RequestLogEvent>(line, Options);
            return evt is null || evt.At == default || string.IsNullOrWhiteSpace(evt.Event)
                ? null
                : evt;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Request pipeline configuration (§6.9 layering: appsettings defaults &lt; user
/// config.json &lt; env <c>requests__*</c>).
/// </summary>
public sealed record RequestOptions
{
    /// <summary>
    /// Config-gated E2E seam (§13, <c>voicetodo:e2e</c> precedent): when true,
    /// <c>POST /api/requests/{id}/propose</c> and <c>/execute</c> expose the
    /// deterministic proposer/executor path so the QA harness can run the whole
    /// pipeline without models or adapters. DEFAULT FALSE — production config never
    /// enables it.
    /// </summary>
    public bool E2eEnabled { get; init; }

    /// <summary>
    /// Proposer retry budget (§6.10: "after N attempts it moves to 01-Requests/_failed/").
    /// Default 3; the attempts are the <c>proposal.failed</c> log events (see
    /// <see cref="RequestLogEvent.ProposalFailed"/> — metadata.json stays verbatim).
    /// </summary>
    public int MaxProposeAttempts { get; init; } = 3;

    /// <summary>
    /// Proposer scan-loop interval (<c>requests:proposeScanSeconds</c>, default 60,
    /// clamped 1..3600 by the loop service) — the trigger cadence of §6.10's
    /// in-process proposer (BackgroundService + PeriodicTimer, Eva scheduler pattern).
    /// </summary>
    public int ProposeScanSeconds { get; init; } = 60;

    /// <summary>
    /// Kill-switch for the proposer scan loop (<c>requests:proposeLoop:enabled</c>,
    /// DEFAULT TRUE — the lead decision wires the loop live in 10C: MockProvider
    /// answers deterministically, and with a real provider auto-proposing is the
    /// intended behavior). An explicit <c>false</c> stops the loop entirely — the
    /// test factory uses it so the background pass never races request-state
    /// assertions inside API tests (EvaApiFactory precedent).
    /// </summary>
    public bool ProposeLoopEnabled { get; init; } = true;

    /// <summary>
    /// Executor scan-loop interval (<c>requests:executeScanSeconds</c>, default 10,
    /// clamped 1..3600 by the loop service) — the trigger cadence of §6.10's in-process
    /// executor (BackgroundService + PeriodicTimer; <c>03-ApprovedActions</c> pointers
    /// are executed as soon as they appear, SPECS2 §7).
    /// </summary>
    public int ExecuteScanSeconds { get; init; } = 10;

    /// <summary>
    /// Kill-switch for the executor scan loop (<c>requests:executeLoop:enabled</c>,
    /// DEFAULT TRUE — same live-by-default reasoning as the proposer loop). An explicit
    /// <c>false</c> stops the loop entirely — the test factory uses it so the background
    /// pass never races request-state assertions inside API tests.
    /// </summary>
    public bool ExecuteLoopEnabled { get; init; } = true;

    /// <summary>
    /// Kill-switch for the one-time legacy-proposal migration + freeze
    /// (<c>requests:legacyMigration:enabled</c>, DEFAULT TRUE — production runs the
    /// migration at startup so the legacy writers freeze). An explicit <c>false</c>
    /// skips it entirely — the API test factory uses it so the legacy proposal
    /// lifecycle surface (voice accept/reject/edit) stays seedable and unfrozen while
    /// the migration itself is covered at the service level (LegacyProposalMigrationTests).
    /// </summary>
    public bool LegacyMigrationEnabled { get; init; } = true;

    /// <summary>
    /// Kill-switch for the one-time Wave-5a todo migration + consumption
    /// (<c>requests:todoMigration:enabled</c>, DEFAULT TRUE — production runs the
    /// migration at startup so <c>todos/</c> dissolves into <c>ToDo</c> requests). An
    /// explicit <c>false</c> skips it entirely — the API test factory uses it so the
    /// legacy todo surface stays seedable while the migration itself is covered at the
    /// service level (TodoMigrationTests).
    /// </summary>
    public bool TodoMigrationEnabled { get; init; } = true;

    /// <summary>
    /// Collector scan-loop interval (<c>requests:collectors:scanSeconds</c>, default
    /// 60, clamped 1..3600 by the loop service) — the trigger cadence of §6.10's
    /// in-process collector (BackgroundService + PeriodicTimer). The PER-TYPE poll
    /// cadence is the config's <c>pollIntervalMinutes</c> (default 60 min) — the scan
    /// tick only decides how OFTEN due types are checked, not how often they poll.
    /// </summary>
    public int CollectorsScanSeconds { get; init; } = 60;

    /// <summary>
    /// Kill-switch for the collector scan loop (<c>requests:collectors:enabled</c>,
    /// DEFAULT TRUE — same live-by-default reasoning as the proposer/executor loops).
    /// An explicit <c>false</c> stops the loop entirely — the test factory uses it so
    /// the background pass never races request-state assertions inside API tests.
    /// </summary>
    public bool CollectorsEnabled { get; init; } = true;

    /// <summary>
    /// Config-gated Graph fake for the collector adapter (Phase 10E-b; §13 E2E-gate
    /// discipline like <c>requests:e2e</c>/<c>voicetodo:e2e</c>): when true, the
    /// <c>graph</c> collector is constructed with a deterministic canned-data fake
    /// (fake <c>IM365Auth</c> + fake <see cref="Eva.Backend.Services.M365.GraphClient"/>
    /// handler) instead of the real MSAL/Graph client — the QA harness and API tests
    /// drive the whole collector path without models, cloud or sign-in. Config key:
    /// <c>requests:collectors:graphFake:enabled</c>. DEFAULT FALSE — production config
    /// never enables it; the real adapter requires M365 sign-in.
    /// </summary>
    public bool GraphFakeEnabled { get; init; }

    /// <summary>
    /// Config-gated JIRA/Tempo fake for the collectors + action handlers (Wave-7a,
    /// §13 E2E-gate discipline like <c>graphFake</c>): when true, the <c>jira</c>
    /// collector, the <c>jira.create_issue</c> handler and the Tempo submission are
    /// constructed with deterministic canned answers (fake secret store + fake
    /// <see cref="System.Net.Http.HttpMessageHandler"/>) instead of the real
    /// <see cref="Eva.Backend.Services.Jira.JiraClient"/>/<see cref="Eva.Backend.Services.Jira.TempoClient"/> —
    /// the QA harness and API tests drive the whole path without JIRA credentials or
    /// network. Config key: <c>requests:collectors:jiraFake:enabled</c>. DEFAULT
    /// FALSE — production config never enables it; real JIRA/Tempo traffic verifies
    /// on Windows (§14.1 row 7).
    /// </summary>
    public bool JiraFakeEnabled { get; init; }

    /// <summary>
    /// Config-gated GitLab fake for the collector (Wave-7a, same discipline as
    /// <see cref="GraphFakeEnabled"/>/<see cref="JiraFakeEnabled"/>): when true, the
    /// <c>gitlab</c> collector is constructed with a deterministic canned-data fake
    /// instead of the real client + credential store. Config key:
    /// <c>requests:collectors:gitlabFake:enabled</c>. DEFAULT FALSE.
    /// </summary>
    public bool GitLabFakeEnabled { get; init; }

    /// <summary>
    /// Backlog counter safety-net tick (<c>requests:backlogScanSeconds</c>, default 60,
    /// clamped 1..3600 by the service) — §5.6/Phase 10E-c: the mail/teams tiles count
    /// the <c>01-Requests</c> pointers; the PRIMARY trigger is event-driven (every
    /// <c>request-updated</c> transition), this tick only catches external vault edits
    /// and missed writes.
    /// </summary>
    public int BacklogScanSeconds { get; init; } = 60;

    /// <summary>
    /// Kill-switch for the backlog counter service (<c>requests:backlogLoop:enabled</c>,
    /// DEFAULT TRUE — the tiles must count). An explicit <c>false</c> keeps the service
    /// registered but inert (the tiles keep their last cached values). EvaApiFactory
    /// deliberately does NOT disable it: the counter cache is needed for the /api/state
    /// shape and writing it is harmless (no request-state race).
    /// </summary>
    public bool BacklogLoopEnabled { get; init; } = true;

    /// <summary>
    /// WorkLogSubmission collector loop interval (<c>requests:worklogSubmission:scanSeconds</c>,
    /// default 60, clamped 1..3600 by the loop service) — the trigger cadence of §6.10's
    /// built-in daily collector (Wave 6): the loop only decides how OFTEN the hour gate +
    /// seen-index dedup are re-checked; the collection itself happens once per day, at/after
    /// the config's local hour (default 18:00).
    /// </summary>
    public int WorkLogSubmissionScanSeconds { get; init; } = 60;

    /// <summary>
    /// Kill-switch for the WorkLogSubmission collector loop
    /// (<c>requests:worklogSubmission:enabled</c>, DEFAULT TRUE — the daily submission is
    /// live in production per the Wave-6 lead decision). An explicit <c>false</c> stops the
    /// loop entirely — the test factory uses it so the background pass never races
    /// request-state assertions inside API tests.
    /// </summary>
    public bool WorkLogSubmissionLoopEnabled { get; init; } = true;

    /// <summary>
    /// Kill-switch for the fresh-vault demo request seeding (§16 Wave 12,
    /// <c>requests:seedDemoRequests</c>, DEFAULT TRUE — a freshly created vault gets
    /// exactly TWO demo requests per known UI task type so every request-type UI state
    /// is exercisable immediately). FRESH-ONLY: the seeder checks BOTH a vault-level
    /// marker (<c>requests/.demoSeed.json</c>) AND the absence of any existing request —
    /// an existing vault is never touched. An explicit <c>false</c> skips the seeding
    /// entirely (and writes NO marker, so flipping the flag on later still seeds a fresh
    /// vault) — the API test factory uses it so the demo data never pollutes API
    /// assertions; the QA harness can set <c>requests__seedDemoRequests=false</c>.
    /// </summary>
    public bool SeedDemoRequests { get; init; } = true;

    public static RequestOptions Bind(IConfiguration configuration)
    {
        var options = new RequestOptions();
        var section = configuration.GetSection("requests:e2e");
        if (bool.TryParse(section["enabled"], out var enabled) && enabled)
            options = options with { E2eEnabled = true };

        var attempts = configuration.GetValue<int?>("requests:maxProposeAttempts");
        if (attempts is > 0)
            options = options with { MaxProposeAttempts = attempts.Value };

        if (int.TryParse(configuration["requests:proposeScanSeconds"], out var scan) &&
            scan is > 0 and <= 3600)
            options = options with { ProposeScanSeconds = scan };

        // Only an explicit "false" disables the loop — absent/invalid stays live.
        if (bool.TryParse(configuration["requests:proposeLoop:enabled"], out var loop) && !loop)
            options = options with { ProposeLoopEnabled = false };

        if (int.TryParse(configuration["requests:executeScanSeconds"], out var execScan) &&
            execScan is > 0 and <= 3600)
            options = options with { ExecuteScanSeconds = execScan };

        if (bool.TryParse(configuration["requests:executeLoop:enabled"], out var execLoop) && !execLoop)
            options = options with { ExecuteLoopEnabled = false };

        // Only an explicit "false" skips the migration — absent/invalid stays enabled
        // (production runs it; the API test factory disables it via the env override).
        if (bool.TryParse(configuration["requests:legacyMigration:enabled"], out var migration) && !migration)
            options = options with { LegacyMigrationEnabled = false };

        if (bool.TryParse(configuration["requests:todoMigration:enabled"], out var todoMigration) && !todoMigration)
            options = options with { TodoMigrationEnabled = false };

        if (int.TryParse(configuration["requests:collectors:scanSeconds"], out var collectScan) &&
            collectScan is > 0 and <= 3600)
            options = options with { CollectorsScanSeconds = collectScan };

        // Only an explicit "false" disables the collector loop — absent/invalid stays live.
        if (bool.TryParse(configuration["requests:collectors:enabled"], out var collectors) && !collectors)
            options = options with { CollectorsEnabled = false };

        // Config-gated graph fake for the collector (10E-b) — only an explicit "true"
        // enables it (default off; the production adapter never fakes).
        if (bool.TryParse(configuration["requests:collectors:graphFake:enabled"], out var graphFake) && graphFake)
            options = options with { GraphFakeEnabled = true };

        // Wave-7a: the JIRA/Tempo + GitLab fakes — same explicit-"true" discipline.
        if (bool.TryParse(configuration["requests:collectors:jiraFake:enabled"], out var jiraFake) && jiraFake)
            options = options with { JiraFakeEnabled = true };

        if (bool.TryParse(configuration["requests:collectors:gitlabFake:enabled"], out var gitlabFake) && gitlabFake)
            options = options with { GitLabFakeEnabled = true };

        if (int.TryParse(configuration["requests:backlogScanSeconds"], out var backlogScan) &&
            backlogScan is > 0 and <= 3600)
            options = options with { BacklogScanSeconds = backlogScan };

        // Only an explicit "false" disables the backlog counter service — absent/invalid stays live.
        if (bool.TryParse(configuration["requests:backlogLoop:enabled"], out var backlogLoop) && !backlogLoop)
            options = options with { BacklogLoopEnabled = false };

        if (int.TryParse(configuration["requests:worklogSubmission:scanSeconds"], out var wlScan) &&
            wlScan is > 0 and <= 3600)
            options = options with { WorkLogSubmissionScanSeconds = wlScan };

        // Only an explicit "false" disables the worklog-submission loop — absent/invalid stays live.
        if (bool.TryParse(configuration["requests:worklogSubmission:enabled"], out var wlLoop) && !wlLoop)
            options = options with { WorkLogSubmissionLoopEnabled = false };

        // §16 Wave 12: only an explicit "false" disables the fresh-vault demo seeding —
        // absent/invalid stays ON (the default test/dev vault behavior).
        if (bool.TryParse(configuration["requests:seedDemoRequests"], out var seedDemo) && !seedDemo)
            options = options with { SeedDemoRequests = false };
        return options;
    }
}
