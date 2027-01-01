using System.Text;
using Eva.Backend.Services.Storage.Vault;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// Durable request persistence (§6.10/SPECS2 §2–§4): the vault is the source of truth,
/// the SQLite cache is the rebuildable mirror.
///
/// Layout (verbatim §6.10):
/// <code>
/// requests/&lt;TaskType&gt;/
///   Workflow/01-Requests|02-AiActionProposals|03-ApprovedActions/  (pointer files only)
///   Data/yyyy/MM/dd/#####/   metadata.json, request.md, log.jsonl,
///                            proposal.md, action-NN.md, attachments/
/// </code>
///
/// Binding rules implemented here:
/// <list type="bullet">
///   <item><b>Pointer files</b> (<c>.ptr</c>): UTF-8, exactly one line — the forward-slash
///     relative path from the pointer's directory to the data folder. Moved between
///     workflow folders by atomic rename (never edited in place); a pointer exists in
///     EXACTLY ONE folder at a time. Every read re-validates: the resolved path must
///     land inside <c>requests/&lt;same task type&gt;/Data/</c> — no traversal, no
///     absolute paths, no escaping the vault (§9).</item>
///   <item><b>Request id</b> <c>yyyy-MM-dd-#####</c>: sequence per task type per day,
///     assigned by the writer (single-writer in-process: an in-memory counter seeded by
///     a one-time scan of the existing folders/pointers — a restart loses nothing).</item>
///   <item><b>log.jsonl</b>: append-only. A half-written last line (crash mid-write,
///     JSON parse failure) is detected on read and TRUNCATED on the next write access
///     (the append rewrites the file without the half line — one atomic rename).</item>
///   <item><b>metadata.json</b>: conflict-checked read-modify-write with the file's
///     read-time hash (<c>expectedHash</c>, bounded retries) — an external writer
///     between read and rename surfaces as a conflict, never a silent clobber (§6.7).</item>
///   <item><b>Commits</b>: one Git commit per transition (user-paced, never tick-paced —
///     §6.7 "Todos/Wiki: on save" analogue); the shutdown flush
///     (<c>VaultStore.CommitPendingAsync</c>) covers anything left uncommitted.</item>
///   <item><b>Conventions</b>: UTF-8 no BOM, LF, ISO-8601 timestamps with offset.</item>
/// </list>
///
/// Synchronization (review 10B-MINOR-7: the old "all compound operations hold the
/// store-level gate" claim was wrong): pointer moves/deletes, log appends and the
/// transition commits hold the store-level gate below — within one process the writer
/// of each workflow folder is single-threaded, so the atomic-rename primitive is the
/// only synchronization the workflow folders need (SPECS2 §4). Single-file rewrites
/// (<see cref="UpdateMetadataAsync"/>, <see cref="WriteActionAsync"/>) deliberately do
/// NOT take the gate — their <c>expectedHash</c> conflict check (§6.7) covers them.
///
/// Lock order (documented, acyclic — no deadlock): this class's <c>_gate</c> is always
/// acquired BEFORE <see cref="VaultStore"/>'s <c>_writeLock</c> (taken inside
/// <c>CommitPendingAsync</c> and the vault write/move/delete calls); nothing ever
/// acquires <c>_writeLock</c> before <c>_gate</c>, so the two semaphores cannot cycle.
/// </summary>
public sealed class RequestVaultStore
{
    /// <summary>Bounded re-read attempts when an external writer changed a file between
    /// our read and rename (§6.7 — same discipline as todos/wiki/worklog).</summary>
    public const int MaxConflictRetries = 3;

    public const string RootDirectory = "requests";

    public const string RequestedFolder = "01-Requests";
    public const string ProposedFolder = "02-AiActionProposals";
    public const string ApprovedFolder = "03-ApprovedActions";

    /// <summary>
    /// Quarantine subfolder of <c>01-Requests</c> for requests that exhausted the
    /// proposer retry budget (§6.10: "after N attempts it moves to 01-Requests/_failed/
    /// (manual retry only)"). Pointers here are inert until a human moves them back.
    /// </summary>
    public const string FailedSubfolder = "_failed";

    /// <summary>
    /// Quarantine subfolder of <c>03-ApprovedActions</c> for action pointers that
    /// repeatedly FAIL PROCESSING (corrupt/unreadable action files, contradicting
    /// state — SPECS2 §7.3: "a global _deadletter/ folder per workflow stage catches
    /// pointers that repeatedly fail processing"). Action FAILURES are not dead-lettered
    /// (they are terminal states of their own); only pointers the executor cannot even
    /// process land here. Pointers here are inert until a human moves them back.
    /// </summary>
    public const string DeadLetterSubfolder = "_deadletter";

    public const string PointerExtension = ".ptr";

    private readonly VaultStore _vault;
    private readonly ILogger<RequestVaultStore> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// Test seam (TodoVaultService precedent): invoked after the read-time hash was
    /// captured and BEFORE the durable write — modifying the file there simulates a
    /// concurrent external writer and exercises the conflict-retry path. Null in
    /// production.
    /// </summary>
    private readonly Func<string, CancellationToken, Task>? _beforeDurableWrite;

    /// <summary>In-memory per-task-type-per-day sequence counters (seeded by a one-time
    /// folder/pointer scan on first allocation — restart-safe, §6.10).</summary>
    private readonly Dictionary<(string TaskType, string Day), int> _sequences = new();

    private readonly Lock _sequenceLock = new();

    public RequestVaultStore(
        VaultStore vault,
        ILogger<RequestVaultStore>? logger = null,
        Func<string, CancellationToken, Task>? beforeDurableWrite = null)
    {
        _vault = vault;
        _logger = logger ?? NullLogger<RequestVaultStore>.Instance;
        _beforeDurableWrite = beforeDurableWrite;
    }

    public string RootPath => _vault.RootPath;

    /// <summary>The underlying vault store (Wave 12 Phase 8: the attachment download
    /// route reuses <see cref="RequestAttachments.ValidateAttachmentPath"/> — the
    /// same containment gate the executor-side validator uses, §6.10/§9).</summary>
    public VaultStore Vault => _vault;

    // -- path helpers (pure — no IO) ----------------------------------------------------------

    /// <summary>Vault-relative path of a workflow folder's pointer file.</summary>
    public static string WorkflowPointerPath(string taskType, RequestStage stage, string fileName) =>
        $"{RootDirectory}/{taskType}/Workflow/{FolderFor(stage)}/{fileName}";

    public static string FolderFor(RequestStage stage) => stage switch
    {
        RequestStage.Proposed => ProposedFolder,
        RequestStage.Approved => ApprovedFolder,
        _ => RequestedFolder,
    };

    /// <summary>Vault-relative path of a request's data folder
    /// (<c>requests/&lt;Type&gt;/Data/yyyy/MM/dd/#####</c>).</summary>
    public static string DataFolderPath(string taskType, DateTimeOffset createdAt, int sequence)
    {
        // Segments formatted separately: a literal "/" inside a custom date format
        // string is REPLACED by the culture's DateSeparator (it produced "2026-12-24"
        // on some locales) — the spec layout must be culture-invariant.
        var id = RequestIds.Format(createdAt, sequence);
        return string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{RootDirectory}/{taskType}/Data/{createdAt:yyyy}/{createdAt:MM}/{createdAt:dd}/{id[11..]}");
    }

    /// <summary>
    /// Builds the pointer content for the canonical layout: the forward-slash relative
    /// path from the pointer's OWN directory (requests/&lt;Type&gt;/Workflow/&lt;stage&gt;/)
    /// to the data folder — i.e. <c>../../Data/yyyy/MM/dd/#####</c> (SPECS2 §3.1:
    /// "relative to the pointer file's own location").
    /// </summary>
    public static string CanonicalPointerContent(string dataFolderPath)
    {
        // requests/<Type>/Data/… — everything from "/Data/" on is re-anchored under
        // ../../ (pointer dir = requests/<Type>/Workflow/<stage>, two levels below
        // requests/<Type>).
        var dataIdx = dataFolderPath.IndexOf("/Data/", StringComparison.Ordinal);
        if (dataIdx < 0 || !dataFolderPath.StartsWith(RootDirectory + "/", StringComparison.Ordinal))
            throw new ArgumentException(
                $"data folder '{dataFolderPath}' is not a requests/<Type>/Data/… path");
        return "../.." + dataFolderPath[dataIdx..];
    }

    /// <summary>
    /// Canonical shape gate for ACTION pointer file names
    /// (<c>&lt;requestId&gt;-action-NN{PointerExtension}</c>) — defense-in-depth for
    /// the quarantine moves (review 10D-m4): callers construct the name from
    /// already-validated stems, but the boundary that BUILDS a vault path from it
    /// re-validates (id formats per §6.10 — no traversal, no stray names).
    /// </summary>
    public static bool IsCanonicalActionPointerFileName(string fileName)
    {
        if (string.IsNullOrEmpty(fileName) ||
            !fileName.EndsWith(PointerExtension, StringComparison.Ordinal))
            return false;

        var stem = fileName[..^PointerExtension.Length];
        var marker = "-action-";
        var index = stem.LastIndexOf(marker, StringComparison.Ordinal);
        if (index <= 0)
            return false;

        return RequestIds.IsValid(stem[..index]) &&
               RequestActionFile.IsCanonicalActionId("action-" + stem[(index + marker.Length)..]);
    }

    // -- pointer validation (§9: resolved target must stay inside the task type's Data/) ------

    /// <summary>
    /// Validates pointer content and resolves it: exactly one non-empty line, forward
    /// slashes only (no backslashes/drive colons), no absolute path, and the resolved
    /// folder must be an EXISTING directory under
    /// <c>requests/&lt;taskType&gt;/Data/</c> — a hostile pointer can never escape its
    /// task type, the vault, or point at a missing record.
    /// </summary>
    public string ResolvePointer(string taskType, string pointerRelativePath, string content)
    {
        var lines = content.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length != 1)
            throw new VaultException(
                $"pointer '{pointerRelativePath}' must contain exactly one line, found {lines.Length}");

        var raw = lines[0].Trim();
        if (raw.Length == 0 ||
            raw.StartsWith('/') || raw.StartsWith('\\') ||
            raw.Contains('\\') || raw.Contains(':') ||
            Path.IsPathRooted(raw))
        {
            throw new VaultException(
                $"pointer '{pointerRelativePath}' content '{raw}' is not a relative forward-slash path");
        }

        var pointerDir = Path.GetDirectoryName(_vault.Resolve(pointerRelativePath))!;
        var resolved = Path.GetFullPath(Path.Combine(pointerDir, raw.Replace('/', Path.DirectorySeparatorChar)));

        var dataRoot = _vault.Resolve($"{RootDirectory}/{taskType}/Data");
        var dataPrefix = dataRoot.EndsWith(Path.DirectorySeparatorChar)
            ? dataRoot
            : dataRoot + Path.DirectorySeparatorChar;
        if (!resolved.StartsWith(dataPrefix, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal) ||
            !Directory.Exists(resolved))
        {
            throw new VaultException(
                $"pointer '{pointerRelativePath}' resolves outside 'requests/{taskType}/Data/' " +
                $"or to a missing folder — refusing");
        }

        return Path.GetRelativePath(_vault.RootPath, resolved).Replace(Path.DirectorySeparatorChar, '/');
    }

    // -- id allocation (§6.10: sequence per task type per day) ------------------------------------

    /// <summary>
    /// Allocates the next request id for a task type on a date: the in-memory counter,
    /// seeded on first use by scanning the existing data folders AND the workflow
    /// pointers of that day (a pointer whose data folder was deleted externally must not
    /// cause a re-used sequence).
    /// </summary>
    public async Task<string> AllocateIdAsync(string taskType, DateTimeOffset createdAt, CancellationToken ct = default)
    {
        var day = createdAt.ToString("yyyy-MM-dd");
        lock (_sequenceLock)
        {
            if (_sequences.TryGetValue((taskType, day), out var known))
            {
                _sequences[(taskType, day)] = known + 1;
                return RequestIds.Format(createdAt, known + 1);
            }
        }

        var max = 0;
        // Invariant segments — a "/" in a custom format string is culture-replaced
        // (same trap as DataFolderPath); the scan must target the canonical layout.
        var dataDayDir = _vault.Resolve(string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{RootDirectory}/{taskType}/Data/{createdAt:yyyy}/{createdAt:MM}/{createdAt:dd}"));
        if (Directory.Exists(dataDayDir))
        {
            foreach (var dir in Directory.EnumerateDirectories(dataDayDir))
            {
                var name = Path.GetFileName(dir);
                // M1 (Wave-6 review): the folder name is the 5-char sequence segment
                // ("00001") — NOT a 16-char request id, so RequestIds.TryParse never
                // matched and this branch was DEAD since 10B: a post-restart same-day
                // allocation whose pointers were all consumed re-allocated an existing
                // sequence and WriteUncommittedAsync (expectedHash: null) silently
                // overwrote the permanent audit record. The folder is already inside
                // the correct day directory, so a strict int parse is the whole check;
                // the strict `>` keeps the fixed-daily 00000 pin (§16) out of the
                // general max.
                if (int.TryParse(name, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var seq) &&
                    seq > max)
                    max = seq;
            }
        }

        // Pointers carry the id even when the data folder is (externally) gone.
        foreach (var stage in new[] { RequestStage.Requested, RequestStage.Proposed, RequestStage.Approved })
        {
            var pointerDir = _vault.Resolve(
                $"{RootDirectory}/{taskType}/Workflow/{FolderFor(stage)}");
            if (!Directory.Exists(pointerDir))
                continue;
            foreach (var file in Directory.EnumerateFiles(pointerDir, "*" + PointerExtension))
            {
                var stem = Path.GetFileNameWithoutExtension(file);
                var actionIdx = stem.IndexOf("-action-", StringComparison.Ordinal);
                if (actionIdx > 0)
                    stem = stem[..actionIdx];
                if (RequestIds.TryParse(stem, out var date, out var seq) &&
                    date == createdAt.Date && seq > max)
                    max = seq;
            }
        }

        lock (_sequenceLock)
        {
            // Another allocation may have raced us into the map while we scanned.
            _sequences.TryGetValue((taskType, day), out var known);
            var next = Math.Max(max, known) + 1;
            _sequences[(taskType, day)] = next;
            return RequestIds.Format(createdAt, next);
        }
    }

    // -- creation ---------------------------------------------------------------------------------

    /// <summary>
    /// Creates a request: allocates the id, writes the data folder (metadata.json,
    /// request.md, an empty attachments/ folder, the first log.jsonl line
    /// <c>request.created</c>) and the pointer into <c>01-Requests</c> — ONE Git commit
    /// for the whole transition. The durable writes use the uncommitted mode; the single
    /// commit at the end is the transition boundary.
    /// </summary>
    /// <param name="actor">
    /// The <c>log.jsonl</c> actor of the <c>request.created</c> line (§6.10 actor list:
    /// collector | proposer | user | executor). Null → <c>collector</c> (the historical
    /// default). The manual-intake ENDPOINT passes <see cref="RequestLogEvent.ActorUser"/>
    /// explicitly (a human action), the Phase 10E-a collector passes
    /// <see cref="RequestLogEvent.ActorCollector"/> explicitly — the trail always names
    /// its producer, whatever the default evolves into.
    /// </param>
    public async Task<(RequestRecord Record, string DataPath, string PointerPath)> CreateRequestAsync(
        RequestRecord record,
        string? body,
        CancellationToken ct = default,
        string? actor = null)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var taskType = TaskTypeNames.EnsureValid(record.TaskType);
            var id = await AllocateIdAsync(taskType, record.CreatedAt, ct);
            var dataPath = DataFolderPath(taskType, record.CreatedAt, SequenceOf(id));
            record = record with { Id = id, TaskType = taskType, DataPath = dataPath };

            await WriteUncommittedAsync(
                $"{dataPath}/metadata.json", RequestMetadataFile.Serialize(record), ct);
            await WriteUncommittedAsync(
                $"{dataPath}/request.md", RequestDescriptionFile.Serialize(record, body), ct);
            await WriteUncommittedAsync(
                $"{dataPath}/log.jsonl",
                RequestLogLine.Serialize(
                    RequestLogEvent.Created(record.CreatedAt, actor ?? RequestLogEvent.ActorCollector)) + "\n",
                ct);
            Directory.CreateDirectory(_vault.Resolve($"{dataPath}/attachments"));

            var pointerPath = WorkflowPointerPath(taskType, RequestStage.Requested, id + PointerExtension);
            await WriteUncommittedAsync(
                pointerPath, CanonicalPointerContent(dataPath) + "\n", ct);

            // Transition commit: routed through VaultStore.CommitPendingAsync (review
            // 10B-MAJOR-1 — it runs under the vault's _writeLock, so it can never race
            // the other commit paths' `git add -A`/commit on .git/index.lock). NOT
            // CommitAsync: that would re-acquire the non-reentrant _gate and deadlock.
            await GitCommitAsync($"requests: create {id} ({taskType})", ct);
            _logger.LogInformation("request {Id} created in {TaskType} at {Path}", id, taskType, dataPath);
            return (record, dataPath, pointerPath);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Creates a request BORN-PROPOSED (Phase 10D-2a — the producer path: voice
    /// extraction, wiki drafts, todo follow-ups already know their action): the data
    /// folder (metadata.json with <c>status: proposed</c> FROM BIRTH, request.md, the
    /// action-NN.md files, proposal.md, log.jsonl with <c>request.created</c> +
    /// <c>proposal.created</c>, attachments/), the pointer written DIRECTLY into
    /// <c>02-AiActionProposals</c> — all in ONE Git commit.
    ///
    /// <para>This bypasses the requested→proposed proposer loop on purpose: a crash
    /// between a plain create and a separate propose would leave an orphan in
    /// <c>01-Requests</c> that the generic proposer loop would re-propose with the
    /// WRONG skill (it has none of the producer's extraction context). Born-proposed
    /// removes that window entirely — one commit, no intermediate state.</para>
    /// </summary>
    public async Task<(RequestRecord Record, string DataPath, IReadOnlyList<RequestActionRecord> Actions)>
        CreateProposedRequestAsync(
            RequestRecord record,
            string? body,
            IReadOnlyList<ProposeActionInput> actions,
            string? model,
            string? proposalMarkdown = null,
            int? fixedSequence = null,
            CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var taskType = TaskTypeNames.EnsureValid(record.TaskType);
            // n3 (Wave-6 review): the fixed-sequence seam exists ONLY for the daily pin
            // (§16 WorkLogSubmission = 00000) — a foreign value would collide with the
            // general allocation's own sequence space.
            if (fixedSequence is not null and not RequestIds.FixedDailySequence)
                throw new ArgumentOutOfRangeException(nameof(fixedSequence),
                    $"fixedSequence must be null or RequestIds.FixedDailySequence ({RequestIds.FixedDailySequence})");
            // Wave 6 (§16 WorkLogSubmission): the FIXED-DAILY-SEQUENCE pin — the daily
            // worklog submission is the only request of its day, sequence 00000 forever.
            // The general allocation (≥ 00001) stays untouched for every other producer;
            // a 00000 folder never inflates the general max (TryParse accepts seq 0,
            // the scan takes seq > max starting from 0).
            var id = fixedSequence is null
                ? await AllocateIdAsync(taskType, record.CreatedAt, ct)
                : RequestIds.Format(record.CreatedAt, fixedSequence.Value);
            var dataPath = DataFolderPath(taskType, record.CreatedAt, SequenceOf(id));
            record = record with { Id = id, TaskType = taskType, DataPath = dataPath, Status = RequestStatus.Proposed };

            await WriteUncommittedAsync(
                $"{dataPath}/metadata.json", RequestMetadataFile.Serialize(record), ct);
            await WriteUncommittedAsync(
                $"{dataPath}/request.md", RequestDescriptionFile.Serialize(record, body), ct);

            // Action files — proposed status from birth (the proposal.md references them).
            var written = new List<RequestActionRecord>(actions.Count);
            for (var i = 0; i < actions.Count; i++)
            {
                var action = actions[i];
                var actionId = RequestActionFile.BuildId(i + 1);
                var actionRecord = new RequestActionRecord(
                    actionId, action.Skill.Trim(), RequestActionStatus.Proposed,
                    action.Summary?.Trim(), action.Payload,
                    null, null, null);
                await WriteUncommittedAsync(
                    $"{dataPath}/{actionId}.md", RequestActionFile.Serialize(actionRecord), ct);
                written.Add(actionRecord);
            }

            // proposal.md — the producer's OWN content (Wave 6, §16 WorkLogSubmission:
            // "proposal.md = AI cleanup") when supplied, verbatim; otherwise the standard
            // action-list proposal. The action list ALWAYS lives in the action-NN.md files
            // (the UI renders those individually), so the override never hides an action.
            await WriteUncommittedAsync(
                $"{dataPath}/proposal.md",
                proposalMarkdown ?? SerializeProposal(record.CreatedAt, written, model), ct);

            // log.jsonl — the creation line + the proposal line in ONE write (the file
            // is created here; AppendLogEventAsync's read-repair semantics are for the
            // incremental appends).
            var logSb = new StringBuilder();
            logSb.Append(RequestLogLine.Serialize(RequestLogEvent.Created(record.CreatedAt))).Append('\n');
            logSb.Append(RequestLogLine.Serialize(
                RequestLogEvent.Proposed(record.CreatedAt, written.Select(a => a.Id).ToList()))).Append('\n');
            await WriteUncommittedAsync($"{dataPath}/log.jsonl", logSb.ToString(), ct);

            Directory.CreateDirectory(_vault.Resolve($"{dataPath}/attachments"));

            // The pointer is BORN in 02-AiActionProposals — its location IS the status
            // (§6.10); no 01 pointer ever exists for this request.
            var pointerPath = WorkflowPointerPath(taskType, RequestStage.Proposed, id + PointerExtension);
            await WriteUncommittedAsync(
                pointerPath, CanonicalPointerContent(dataPath) + "\n", ct);

            // ONE transition commit (same discipline as CreateRequestAsync — routed
            // through VaultStore.CommitPendingAsync under the vault's _writeLock).
            await GitCommitAsync($"requests: create+propose {id} ({taskType})", ct);
            _logger.LogInformation(
                "request {Id} created+proposed in {TaskType} at {Path} ({Actions} actions)",
                id, taskType, dataPath, written.Count);
            return (record, dataPath, written);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Renders <c>proposal.md</c> (§3.5): frontmatter + the proposed action list + the
    /// Wave-12 MACHINE-READABLE action block (the proposal-time action list — id/skill/
    /// summary/payload per action in a fenced <c>yaml</c> block, payload values escaped
    /// via <see cref="Frontmatter.Quote"/> so multi-line payloads round-trip exactly).
    /// Shared by <see cref="RequestPipelineService.ProposeAsync"/> (requested → proposed
    /// transition) and <see cref="CreateProposedRequestAsync"/> (born-proposed) — one
    /// format, one place. <c>proposal.md</c> is IMMUTABLE after creation: no review
    /// path (refine/add/remove/approve) ever rewrites it.
    /// </summary>
    public static string SerializeProposal(
        DateTimeOffset proposedAt, IReadOnlyList<RequestActionRecord> actions, string? model)
    {
        var sb = new StringBuilder();
        sb.Append("---\n");
        sb.Append("proposedAt: ").Append(proposedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        // Provenance (§3.5 model: <model-id>) — the LLM path names its provider model,
        // the deterministic seam keeps the 10B marker.
        sb.Append("model: ").Append(string.IsNullOrWhiteSpace(model)
            ? "deterministic-pipeline-core"
            : model.Trim()).Append('\n');
        sb.Append("confidence: high\n");
        sb.Append("---\n");
        sb.Append('\n').Append("## Proposed Actions").Append('\n');
        foreach (var action in actions)
        {
            sb.Append('\n').Append("### ").Append(action.Id).Append('\n');
            sb.Append("- **skill:** ").Append(action.Skill).Append('\n');
            sb.Append("- **summary:** ").Append(action.Summary ?? "(none)").Append('\n');
        }

        // Wave 12 (§6.10): the machine-readable action block — the proposal-time action
        // list the Proposal tab renders/compar
        if (actions.Count > 0)
        {
            sb.Append('\n').Append("## Proposal Actions (machine)").Append('\n').Append('\n');
            sb.Append("```yaml").Append('\n');
            sb.Append("proposalActions:").Append('\n');
            foreach (var action in actions)
            {
                sb.Append("- id: ").Append(Frontmatter.Quote(action.Id)).Append('\n');
                sb.Append("  skill: ").Append(Frontmatter.Quote(action.Skill)).Append('\n');
                sb.Append("  summary: ").Append(Frontmatter.Quote(action.Summary ?? string.Empty)).Append('\n');
                if (action.Payload is { Length: > 0 } payload)
                    sb.Append("  payload: ").Append(Frontmatter.Quote(payload)).Append('\n');
            }
            sb.Append("```").Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>
    /// Parses the Wave-12 machine-readable action block of a <c>proposal.md</c> — the
    /// PROPOSAL-TIME action list (id/skill/summary/payload). Tolerant (the 10B-m3
    /// discipline): <c>null</c> when the block is absent (a legacy proposal predating
    /// Wave 12) or unparseable; a malformed block yields an EMPTY list (no ids — the
    /// caller's proposal-time mapping then degrades to "unknown", never a wrong guess).
    /// </summary>
    public static IReadOnlyList<ProposalActionEntry>? ParseProposalActions(string? proposalMarkdown)
    {
        if (string.IsNullOrWhiteSpace(proposalMarkdown))
            return null;

        // Locate the machine section, then its fenced yaml block.
        var lines = proposalMarkdown.Replace("\r\n", "\n").Split('\n');
        var sectionStart = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Trim() == "## Proposal Actions (machine)")
            {
                sectionStart = i;
                break;
            }
        }
        if (sectionStart < 0)
            return null; // legacy proposal — no machine block

        var fenceStart = -1;
        for (var i = sectionStart + 1; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("## ", StringComparison.Ordinal))
                return []; // section present but no fence before the next heading
            if (lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                fenceStart = i;
                break;
            }
        }
        if (fenceStart < 0)
            return [];

        var fenceEnd = -1;
        for (var i = fenceStart + 1; i < lines.Length; i++)
        {
            if (lines[i].Trim() == "```")
            {
                fenceEnd = i;
                break;
            }
        }
        if (fenceEnd < 0)
            return []; // unterminated fence — malformed

        return ParseProposalBlock(string.Join("\n", lines[(fenceStart + 1)..fenceEnd]));
    }

    /// <summary>Parses the <c>proposalActions:</c> list block (list of flat maps — the
    /// same tolerant reader as the field schema). Malformed → empty list.</summary>
    private static IReadOnlyList<ProposalActionEntry>? ParseProposalBlock(string block)
    {
        var entries = new List<ProposalActionEntry>();
        List<Dictionary<string, string>>? items = null;
        Dictionary<string, string>? current = null;
        var sawKey = false;

        foreach (var rawLine in block.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Trim().Length == 0)
                continue;

            if (line.Trim() == "proposalActions:")
            {
                sawKey = true;
                continue;
            }

            if (line.StartsWith("- ", StringComparison.Ordinal) || line == "-")
            {
                current = new Dictionary<string, string>(StringComparer.Ordinal);
                items ??= [];
                items.Add(current);
                var rest = line[2..].Trim();
                if (rest.Length > 0 && TrySplitEntry(rest, out var k, out var v))
                {
                    if (k is not null)
                        current[k] = v!;
                }
                continue;
            }

            if (current is not null && TrySplitEntry(line.Trim(), out var key, out var value) && key is not null)
                current[key] = value!;
        }

        if (!sawKey || items is null || items.Count == 0)
            return []; // malformed or empty — degrade to "no proposal-time ids"

        foreach (var item in items)
        {
            if (!item.TryGetValue("id", out var id) || string.IsNullOrWhiteSpace(id))
                return []; // an entry without id — the block is not trustworthy
            item.TryGetValue("skill", out var skill);
            item.TryGetValue("summary", out var summary);
            item.TryGetValue("payload", out var payload);
            entries.Add(new ProposalActionEntry(
                id, skill ?? string.Empty,
                string.IsNullOrEmpty(summary) ? null : summary,
                string.IsNullOrEmpty(payload) ? null : payload));
        }
        return entries;
    }

    private static bool TrySplitEntry(string text, out string? key, out string? value)
    {
        key = null;
        value = null;
        var colon = text.IndexOf(':');
        if (colon <= 0)
            return false;
        key = text[..colon].Trim();
        value = Frontmatter.Unquote(text[(colon + 1)..].Trim());
        return true;
    }

    // -- metadata (conflict-checked RMW) ------------------------------------------------------------

    /// <summary>
    /// Read-modify-write of <c>metadata.json</c> WITH external-change detection (§6.7):
    /// reads the file and its hash, applies <paramref name="mutate"/>, writes with
    /// <c>expectedHash</c> (bounded by <see cref="MaxConflictRetries"/>; exhaustion
    /// throws instead of clobbering). The mutate callback re-runs on every attempt
    /// against the FRESH record. <paramref name="commit"/> = false defers the Git commit
    /// to the caller's transition boundary.
    /// </summary>
    public async Task<RequestRecord> UpdateMetadataAsync(
        string dataPath,
        Func<RequestRecord, RequestRecord> mutate,
        string commitMessage,
        bool commit = true,
        CancellationToken ct = default)
    {
        EnsureDataPath(dataPath);

        for (var attempt = 1; ; attempt++)
        {
            var full = _vault.Resolve($"{dataPath}/metadata.json");
            var text = await _vault.ReadRecordAsync(full, ct)
                ?? throw new VaultException(
                    $"request metadata '{dataPath}/metadata.json' is missing — " +
                    "refusing to recreate a record that was removed externally");

            var expectedHash = RecordHashing.Compute(text);
            var taskType = dataPath.Split('/')[1];
            var record = RequestMetadataFile.Parse(text, taskType, dataPath)
                         ?? throw new VaultException(
                             $"request metadata '{dataPath}/metadata.json' is unparseable — refusing to overwrite");
            var updated = mutate(record);

            if (_beforeDurableWrite is not null)
                await _beforeDurableWrite(full, ct);

            var result = await _vault.WriteRecordAsync(
                $"{dataPath}/metadata.json", RequestMetadataFile.Serialize(updated),
                commitMessage, expectedHash: expectedHash, commit: commit, ct: ct);

            if (result.Status != VaultWriteStatus.Conflict)
                // commit = true → WriteRecordAsync already committed this rewrite
                // (one commit per transition; commit = false defers to the caller's
                // transition boundary).
                return updated with { Hash = result.CurrentHash };

            if (attempt >= MaxConflictRetries)
                throw new RequestConflictException(
                    $"request metadata '{dataPath}' changed externally {attempt}x during rewrite — " +
                    "refusing to clobber the external change (retry the operation)");

            _logger.LogWarning(
                "request metadata {Path} changed externally mid-rewrite — re-reading (attempt {Attempt}/{Max})",
                dataPath, attempt, MaxConflictRetries);
        }
    }

    // -- log.jsonl (append-only, half-line truncation) ------------------------------------------------

    /// <summary>
    /// Reads the durable event trail. A half-written last line (crash mid-write) is
    /// DETECTED here (parse failure → warning, the line is skipped) — the TRUNCATION
    /// happens on the next write access (<see cref="AppendLogEventAsync"/>), per §6.10.
    /// Pure reads never rewrite the vault.
    /// </summary>
    public async Task<IReadOnlyList<RequestLogEvent>> ReadLogAsync(string dataPath, CancellationToken ct = default)
    {
        EnsureDataPath(dataPath);
        var text = await _vault.ReadRecordAsync($"{dataPath}/log.jsonl", ct);
        if (text is null)
            return [];

        var events = new List<RequestLogEvent>();
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            if (RequestLogLine.Parse(line) is { } evt)
                events.Add(evt);
            else
                _logger.LogWarning(
                    "request log {Path}: half-written/corrupt line detected — skipped " +
                    "(truncated on the next append)", dataPath);
        }
        return events;
    }

    /// <summary>
    /// Appends one event line to <c>log.jsonl</c> — append-only by contract. The write
    /// rewrites the file with the (repaired) existing lines plus the new one under a
    /// single atomic rename with <c>expectedHash</c>: a crash-left half line is
    /// TRUNCATED here (§6.10), an external rewrite between read and rename surfaces as
    /// a bounded retry. <paramref name="commit"/> = false defers the commit to the
    /// caller's transition boundary.
    /// </summary>
    public async Task AppendLogEventAsync(
        string dataPath,
        RequestLogEvent evt,
        string commitMessage,
        bool commit = true,
        CancellationToken ct = default)
    {
        EnsureDataPath(dataPath);
        await _gate.WaitAsync(ct);
        try
        {
            var relative = $"{dataPath}/log.jsonl";
            var full = _vault.Resolve(relative);

            var existing = await _vault.ReadRecordAsync(relative, ct);
            var expectedHash = existing is null ? null : RecordHashing.Compute(existing);

            if (_beforeDurableWrite is not null)
                await _beforeDurableWrite(full, ct);

            // Rebuild from the VALID lines only — seeding the buffer with `existing`
            // as well would duplicate every line (the half line is dropped here).
            var sb = new StringBuilder();
            foreach (var line in (existing ?? string.Empty).Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                if (RequestLogLine.Parse(line) is null)
                {
                    _logger.LogWarning(
                        "request log {Path}: truncating half-written line on append (§6.10)", dataPath);
                    continue; // half line — dropped by the rewrite (truncation)
                }
                sb.Append(line.TrimEnd('\r')).Append('\n');
            }

            sb.Append(RequestLogLine.Serialize(evt)).Append('\n');

            var result = await _vault.WriteRecordAsync(
                relative, sb.ToString(), commitMessage,
                expectedHash: expectedHash, commit: commit, ct: ct);

            if (result.Status == VaultWriteStatus.Conflict)
                throw new RequestConflictException(
                    $"request log '{relative}' changed externally during append — retry the operation");
            // commit = true → WriteRecordAsync already committed (transition boundary);
            // commit = false → the caller's final pointer move/delete commits everything.
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Withdraws an UNCOMMITTED log event (review 10D-m6: the archive marker is written
    /// BEFORE the quarantine move so the move's commit carries both — when the move
    /// CONFLICTS, the marker must not dangle in the working tree; a dangling
    /// <c>proposal.archived</c> would falsely trigger the manual-requeue detection and
    /// cycle the retry counter forever — review 10C-NIT-3). Rewrites <c>log.jsonl</c>
    /// without the event's line — and ONLY when it is exactly the last line: committed
    /// history is untouched (the append-only contract protects committed lines; this
    /// line never entered a commit), and an external change in between surfaces as a
    /// refusal rather than a clobber.
    /// </summary>
    /// <returns>True when the event was withdrawn (or was never on disk); false when
    /// the last line is no longer the event (external change — the stray marker stays
    /// for the startup reconcile / the requeue detector's harmless-reset path).</returns>
    public async Task<bool> UndoLastLogEventAsync(
        string dataPath, RequestLogEvent evt, CancellationToken ct = default)
    {
        EnsureDataPath(dataPath);
        await _gate.WaitAsync(ct);
        try
        {
            var relative = $"{dataPath}/log.jsonl";
            var existing = await _vault.ReadRecordAsync(relative, ct);
            if (existing is null)
                return true; // nothing was written — nothing to undo

            var expectedHash = RecordHashing.Compute(existing);
            var serialized = RequestLogLine.Serialize(evt);

            var lines = existing.Split('\n')
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Select(l => l.TrimEnd('\r'))
                .ToList();
            if (lines.Count == 0 || lines[^1] != serialized)
            {
                _logger.LogWarning(
                    "request log {Path}: log-event undo skipped — the last line is not the event " +
                    "(external change landed; the stray line stays for the reconcile/requeue path)",
                    dataPath);
                return false;
            }

            lines.RemoveAt(lines.Count - 1);
            var sb = new StringBuilder();
            foreach (var line in lines)
                sb.Append(line).Append('\n');

            var result = await _vault.WriteRecordAsync(
                relative, sb.ToString(), commitMessage: string.Empty,
                expectedHash: expectedHash, commit: false, ct: ct);

            if (result.Status == VaultWriteStatus.Conflict)
            {
                _logger.LogError(
                    "request log {Path}: log-event undo hit an external change — the line stays " +
                    "(the requeue detector resets the counter on a stray marker)", dataPath);
                return false;
            }

            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Appends one JSONL line to <c>accepted-actions.jsonl</c> (Wave 12 §6.10 — the
    /// approval snapshot, append-only by contract). UNCOMMITTED: the caller's approve
    /// transition boundary (the 02-pointer deletion) carries it. Conflict-checked
    /// against the file's read-time hash — an external change surfaces as a conflict,
    /// never a clobber. No half-line repair here (unlike <c>log.jsonl</c>): the file
    /// is written only by this gated path, one line per approval.
    /// </summary>
    public async Task AppendAcceptedActionsAsync(
        string dataPath, string line, CancellationToken ct = default)
    {
        EnsureDataPath(dataPath);
        await _gate.WaitAsync(ct);
        try
        {
            var relative = $"{dataPath}/{AcceptedActionsFile.FileName}";
            var full = _vault.Resolve(relative);

            // ABSENT file → expectedHash null (no expectation — WriteRecordAsync compares
            // currentHash=null against it); an EXISTING file rides its read-time hash,
            // so an external change in between surfaces as a conflict, never a clobber.
            var existing = await _vault.ReadRecordAsync(relative, ct);
            var expectedHash = existing is null ? null : RecordHashing.Compute(existing);

            if (_beforeDurableWrite is not null)
                await _beforeDurableWrite(full, ct);

            var content = existing is null || existing.EndsWith('\n')
                ? (existing ?? string.Empty) + line + "\n"
                : existing + "\n" + line + "\n";

            var result = await _vault.WriteRecordAsync(
                relative, content, commitMessage: string.Empty,
                expectedHash: expectedHash, commit: false, ct: ct);

            if (result.Status == VaultWriteStatus.Conflict)
                throw new RequestConflictException(
                    $"'{relative}' changed externally during the approval snapshot — retry the operation");
        }
        finally
        {
            _gate.Release();
        }
    }

    // -- workflow pointers (atomic moves, single-folder invariant) ------------------------------------

    /// <summary>
    /// Moves a pointer between workflow folders by ATOMIC RENAME (§6.10/SPECS2 §4 —
    /// the only synchronization primitive): the source content is preserved verbatim,
    /// the target must be free, one Git commit covers the move. The pointer exists in
    /// EXACTLY ONE folder at any point after the call.
    /// </summary>
    public async Task MovePointerAsync(
        string taskType,
        string requestId,
        RequestStage from,
        RequestStage to,
        string commitMessage,
        string? pointerFileName = null,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var name = pointerFileName ?? requestId + PointerExtension;
            var source = WorkflowPointerPath(taskType, from, name);
            var target = WorkflowPointerPath(taskType, to, name);

            var sourceFull = _vault.Resolve(source);
            if (!File.Exists(sourceFull))
                throw new RequestConflictException(
                    $"pointer '{source}' does not exist — the request is not in stage " +
                    $"{FolderFor(from)} (state changed externally?)");

            var content = await _vault.ReadRecordAsync(sourceFull, ct)
                ?? throw new VaultException($"pointer '{sourceFull}' no longer exists");
            // Conflict-checked move (review 10B-MINOR-7): the read-time hash guards the
            // source — an external pointer edit between read and move surfaces as a
            // conflict instead of a silent move of a changed file.
            var result = await _vault.MoveRecordAsync(
                source, target, content, commitMessage,
                expectedSourceHash: RecordHashing.Compute(content), ct: ct);

            if (result.Status == VaultWriteStatus.Conflict)
                throw new RequestConflictException(
                    result.Path == source
                        ? $"pointer '{source}' changed externally during the move — refusing to move a changed pointer"
                        : $"target pointer '{target}' already exists — refusing to move");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Moves a 01-Requests pointer into the <c>_failed</c> quarantine subfolder (§6.10:
    /// "after N attempts it moves to 01-Requests/_failed/ (manual retry only)") — one
    /// atomic rename, one commit, conflict-checked against the source content.
    ///
    /// The pointer CONTENT stays canonical for <c>01-Requests</c> (<c>../../Data/…</c>):
    /// while it sits in <c>_failed/</c> it is inert — no scanner descends into the
    /// subfolder (<see cref="FindPointerAsync"/>, the id-allocation scan and the cache
    /// rebuild all enumerate files non-recursively). Manual retry = a human moves the
    /// file back to <c>01-Requests</c>, where its content is valid again; the proposer
    /// detects the requeue via the log marker and resets the failure counter.
    /// </summary>
    public async Task MovePointerToFailedAsync(
        string taskType,
        string requestId,
        string commitMessage,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var name = requestId + PointerExtension;
            var source = WorkflowPointerPath(taskType, RequestStage.Requested, name);
            var target =
                $"{RootDirectory}/{taskType}/Workflow/{RequestedFolder}/{FailedSubfolder}/{name}";

            var sourceFull = _vault.Resolve(source);
            if (!File.Exists(sourceFull))
                throw new RequestConflictException(
                    $"pointer '{source}' does not exist — the request is not in {RequestedFolder} " +
                    "(state changed externally?)");

            var content = await _vault.ReadRecordAsync(sourceFull, ct)
                ?? throw new VaultException($"pointer '{sourceFull}' no longer exists");
            var result = await _vault.MoveRecordAsync(
                source, target, content, commitMessage,
                expectedSourceHash: RecordHashing.Compute(content), ct: ct);

            if (result.Status == VaultWriteStatus.Conflict)
                throw new RequestConflictException(
                    result.Path == source
                        ? $"pointer '{source}' changed externally during the move — refusing to move a changed pointer"
                        : $"target '{target}' already exists — refusing to move");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Moves an <c>03-ApprovedActions</c> ACTION pointer into the <c>_deadletter</c>
    /// quarantine subfolder (SPECS2 §7.3: "a global _deadletter/ folder per workflow
    /// stage catches pointers that repeatedly fail processing") — one atomic rename,
    /// one commit, conflict-checked against the source content. The pointer content
    /// stays canonical for <c>03-ApprovedActions</c> (<c>../../Data/…</c>): while it
    /// sits in <c>_deadletter/</c> it is inert — no scanner descends into the
    /// subfolder. Manual retry = a human moves the file back.
    ///
    /// <paramref name="pointerFileName"/> is the full pointer file name
    /// (<c>&lt;requestId&gt;-action-NN.ptr</c>) — action pointers carry the action
    /// suffix, so the name is a parameter (unlike the request-level quarantine above).
    /// </summary>
    public async Task MovePointerToDeadLetterAsync(
        string taskType,
        string pointerFileName,
        string commitMessage,
        CancellationToken ct = default)
    {
        // Defense-in-depth (review 10D-m4): the name is built into vault paths below —
        // re-validate the canonical shape at this boundary (callers pass stems that
        // came from validated pointers, but a corrupt caller must never steer the move).
        if (!IsCanonicalActionPointerFileName(pointerFileName))
            throw new ArgumentException(
                $"'{pointerFileName}' is not a canonical action pointer file name " +
                $"(<requestId>-action-NN{PointerExtension}) — refusing to build a quarantine " +
                "path from it");

        await _gate.WaitAsync(ct);
        try
        {
            var source = WorkflowPointerPath(taskType, RequestStage.Approved, pointerFileName);
            var target =
                $"{RootDirectory}/{taskType}/Workflow/{ApprovedFolder}/{DeadLetterSubfolder}/{pointerFileName}";

            var sourceFull = _vault.Resolve(source);
            if (!File.Exists(sourceFull))
                throw new RequestConflictException(
                    $"pointer '{source}' does not exist — the action is not in {ApprovedFolder} " +
                    "(state changed externally?)");

            var content = await _vault.ReadRecordAsync(sourceFull, ct)
                ?? throw new VaultException($"pointer '{sourceFull}' no longer exists");
            var result = await _vault.MoveRecordAsync(
                source, target, content, commitMessage,
                expectedSourceHash: RecordHashing.Compute(content), ct: ct);

            if (result.Status == VaultWriteStatus.Conflict)
                throw new RequestConflictException(
                    result.Path == source
                        ? $"pointer '{source}' changed externally during the move — refusing to move a changed pointer"
                        : $"target '{target}' already exists — refusing to move " +
                          "(manual intervention required: the dead-letter slot is occupied)");
        }
        finally
        {
            _gate.Release();
        }
    }
    /// <summary>Writes a NEW pointer file (uncommitted — the caller's transition commits).</summary>
    public async Task WritePointerAsync(
        string taskType,
        RequestStage stage,
        string fileName,
        string dataPath,
        CancellationToken ct = default)
    {
        EnsureDataPath(dataPath);
        var relative = WorkflowPointerPath(taskType, stage, fileName);
        await WriteUncommittedAsync(relative, CanonicalPointerContent(dataPath) + "\n", ct);
    }

    /// <summary>
    /// Deletes a pointer and commits the deletion. Used by reject (pointer gone, data
    /// kept) and by the executor once all actions are terminal (no 04-Completed folder
    /// — §6.10). The commit is the transition boundary: everything the caller wrote
    /// uncommitted before this call (log lines, metadata, action files) rides the same
    /// <c>git add -A</c> commit — ONE commit per transition.
    ///
    /// When the pointer was ALREADY gone (external change), <c>DeleteRecordAsync</c>
    /// returns false WITHOUT committing — the boundary would silently not fire and the
    /// caller's pending writes would dangle in the working tree (review 10B-MINOR-7).
    /// This method then flushes the pending writes itself under the same message, so
    /// the transition boundary always commits exactly once. Returns whether the pointer
    /// file existed (false = it was already gone).
    /// </summary>
    public async Task<bool> DeletePointerAsync(
        string taskType,
        RequestStage stage,
        string fileName,
        string commitMessage,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var relative = WorkflowPointerPath(taskType, stage, fileName);
            var deleted = await _vault.DeleteRecordAsync(relative, commitMessage, ct);
            if (!deleted)
            {
                _logger.LogWarning(
                    "pointer '{Path}' was already gone — flushing the pending transition writes " +
                    "so the commit boundary still fires (one commit per transition)", relative);
                await _vault.CommitPendingAsync(commitMessage, ct);
            }
            return deleted;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Wave 5a (todo discard): deletes EVERY pointer of a request across all three
    /// workflow folders — an approved request carries one pointer per approved action,
    /// and a discard must remove all of them (a stale 03 pointer would let the executor
    /// run actions of a discarded request). Each deletion commits (git creates a commit
    /// only when the tree changed — the first carries the pending transition writes);
    /// when NO pointer existed the pending writes are flushed anyway, so the commit
    /// boundary fires exactly as in <see cref="DeletePointerAsync"/>.
    /// </summary>
    public async Task<int> DeleteAllPointersAsync(
        string taskType, string requestId, string commitMessage, CancellationToken ct = default)
    {
        var deleted = 0;
        foreach (var stage in new[] { RequestStage.Requested, RequestStage.Proposed, RequestStage.Approved })
        {
            var dir = _vault.Resolve($"{RootDirectory}/{taskType}/Workflow/{FolderFor(stage)}");
            if (!Directory.Exists(dir))
                continue;

            foreach (var file in Directory.EnumerateFiles(dir, requestId + "*").ToList())
            {
                var name = Path.GetFileName(file);
                if (!name.EndsWith(PointerExtension, StringComparison.Ordinal))
                    continue;
                var stem = name[..^PointerExtension.Length];
                if (stem != requestId && !stem.StartsWith(requestId + "-action-", StringComparison.Ordinal))
                    continue;

                var relative = $"{RootDirectory}/{taskType}/Workflow/{FolderFor(stage)}/{name}";
                if (await _vault.DeleteRecordAsync(relative, commitMessage, ct))
                    deleted++;
            }
        }

        if (deleted == 0)
        {
            _logger.LogWarning(
                "no pointer for '{RequestId}' existed — flushing the pending discard writes " +
                "so the commit boundary still fires", requestId);
            await _vault.CommitPendingAsync(commitMessage, ct);
        }
        return deleted;
    }

    /// <summary>
    /// Locates a request's pointer across all three workflow folders (the pointer's
    /// location IS the status, §6.10). Returns the stage, the vault-relative pointer
    /// path and the resolved data folder, or null when no pointer exists (terminal
    /// states have none).
    /// </summary>
    public async Task<(RequestStage Stage, string PointerPath, string DataPath)?> FindPointerAsync(
        string taskType,
        string requestId,
        CancellationToken ct = default)
    {
        foreach (var stage in new[] { RequestStage.Requested, RequestStage.Proposed, RequestStage.Approved })
        {
            var folder = FolderFor(stage);
            var dir = _vault.Resolve($"{RootDirectory}/{taskType}/Workflow/{folder}");
            if (!Directory.Exists(dir))
                continue;

            foreach (var file in Directory.EnumerateFiles(dir, requestId + "*"))
            {
                var name = Path.GetFileName(file);
                if (!name.EndsWith(PointerExtension, StringComparison.Ordinal))
                    continue;

                // Match the exact request pointer or one of its action pointers.
                var stem = name[..^PointerExtension.Length];
                if (stem != requestId && !stem.StartsWith(requestId + "-action-", StringComparison.Ordinal))
                    continue;

                var relative = $"{RootDirectory}/{taskType}/Workflow/{folder}/{name}";
                var content = await _vault.ReadRecordAsync(relative, ct);
                if (content is null)
                    continue; // moved after enumeration
                var dataPath = ResolvePointer(taskType, relative, content);
                return (stage, relative, dataPath);
            }
        }
        return null;
    }

    internal async Task<string?> ReadApprovedPointerTargetAsync(
        string taskType, string pointerName, CancellationToken ct)
    {
        var relative = WorkflowPointerPath(taskType, RequestStage.Approved, pointerName);
        var content = await _vault.ReadRecordAsync(relative, ct);
        return content is null ? null : ResolvePointer(taskType, relative, content);
    }

    // -- action files ----------------------------------------------------------------------------------

    /// <summary>Reads one <c>action-NN.md</c> (null when missing).</summary>
    public async Task<RequestActionRecord?> ReadActionAsync(string dataPath, string actionId, CancellationToken ct = default)
    {
        EnsureDataPath(dataPath);
        EnsureActionId(actionId);

        var text = await _vault.ReadRecordAsync($"{dataPath}/{actionId}.md", ct);
        if (text is null)
            return null;

        // The record id is pinned to the file-name slot (10B backlog — frontmatter ids
        // are never trusted); a mismatch is surfaced as a warning and the file is
        // pinned to its slot (the next rewrite repairs the frontmatter).
        var action = RequestActionFile.Parse(text, actionId, out var idMismatch);
        if (idMismatch)
            _logger.LogWarning(
                "action file '{Path}' declares a frontmatter id that does not match its file-name slot — " +
                "pinned to '{Id}' (fix the frontmatter in the vault)",
                $"{dataPath}/{actionId}.md", actionId);
        return action with { Hash = RecordHashing.Compute(text) };
    }

    /// <summary>
    /// Writes/rewrites one <c>action-NN.md</c> conflict-checked against the file's
    /// read-time hash (the refine/approve/execute rewrites). <paramref name="commit"/> =
    /// false defers the commit to the caller's transition boundary.
    /// </summary>
    public async Task<RequestActionRecord> WriteActionAsync(
        string dataPath,
        RequestActionRecord action,
        string commitMessage,
        bool commit = true,
        CancellationToken ct = default)
    {
        EnsureDataPath(dataPath);
        EnsureActionId(action.Id);

        for (var attempt = 1; ; attempt++)
        {
            var relative = $"{dataPath}/{action.Id}.md";
            var full = _vault.Resolve(relative);
            var expectedHash = await _vault.CurrentHashAsync(relative, ct);

            if (_beforeDurableWrite is not null)
                await _beforeDurableWrite(full, ct);

            var result = await _vault.WriteRecordAsync(
                relative, RequestActionFile.Serialize(action), commitMessage,
                expectedHash: expectedHash, commit: commit, ct: ct);

            if (result.Status != VaultWriteStatus.Conflict)
                return action with { Hash = result.CurrentHash };

            if (attempt >= MaxConflictRetries)
                throw new RequestConflictException(
                    $"action '{relative}' changed externally {attempt}x during rewrite — " +
                    "refusing to clobber the external change (retry the operation)");

            _logger.LogWarning(
                "action file {Path} changed externally mid-rewrite — re-reading (attempt {Attempt}/{Max})",
                relative, attempt, MaxConflictRetries);
        }
    }

    /// <summary>Applies a handler result only to the exact approved file it ran against.</summary>
    internal async Task WriteExecutionActionAsync(string dataPath, RequestActionRecord action, CancellationToken ct)
    {
        EnsureDataPath(dataPath);
        EnsureActionId(action.Id);
        var relative = $"{dataPath}/{action.Id}.md";
        var expectedHash = action.Hash ?? throw new InvalidOperationException("Execution requires the approved action hash.");
        if (_beforeDurableWrite is not null)
            await _beforeDurableWrite(_vault.Resolve(relative), ct);
        var result = await _vault.WriteRecordAsync(relative, RequestActionFile.Serialize(action),
            commitMessage: string.Empty, expectedHash: expectedHash, commit: false, ct: ct);
        if (result.Status == VaultWriteStatus.Conflict)
            throw new RequestExecutionDataException($"approved action '{action.Id}' changed before the handler result could be written");
    }

    /// <summary>Reads one data-folder file (request.md, proposal.md …; null when missing).</summary>
    public async Task<string?> ReadDataFileAsync(string dataPath, string fileName, CancellationToken ct = default)
    {
        EnsureDataPath(dataPath);
        return await _vault.ReadRecordAsync($"{dataPath}/{fileName}", ct);
    }

    /// <summary>
    /// Reads one vault-root file (e.g. <c>Agents.md</c> — the global proposal policy,
    /// §6.10); null when missing. No data-folder validation — the path comes from an
    /// internal constant, never from a request.
    /// </summary>
    public async Task<string?> ReadVaultFileAsync(string relativePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(relativePath) ||
            relativePath.Contains('\\') || Path.IsPathRooted(relativePath) ||
            relativePath.Split('/').Any(s => s is "." or ".."))
            throw new VaultException($"'{relativePath}' is not a safe vault-relative path");
        return await _vault.ReadRecordAsync(relativePath, ct);
    }

    /// <summary>Writes one data-folder file (proposal.md …; uncommitted within a transition).</summary>
    public async Task WriteDataFileAsync(
        string dataPath, string fileName, string content, CancellationToken ct = default)
    {
        EnsureDataPath(dataPath);
        await WriteUncommittedAsync($"{dataPath}/{fileName}", content, ct);
    }

    // -- commit boundary --------------------------------------------------------------------------------

    /// <summary>
    /// Commits everything pending (the transition boundary — one Git commit per
    /// transition, §6.7 user-paced). No-op when the tree is clean.
    /// </summary>
    public async Task CommitAsync(string message, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await GitCommitAsync(message, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Transition commit — routed through <see cref="VaultStore.CommitPendingAsync"/>,
    /// which runs under the vault's <c>_writeLock</c> (review 10B-MAJOR-1). Before this
    /// fix the commit ran <c>git add -A</c>/<c>commit</c> OUTSIDE that lock, racing the
    /// other commit paths (WriteRecordAsync/DeleteRecordAsync/MoveRecordAsync) on
    /// <c>.git/index.lock</c> → spurious VaultExceptions/500s on transitions.
    ///
    /// Lock order (see the class doc): <c>_gate</c> (held by the callers of this method)
    /// → <c>_writeLock</c> (taken inside CommitPendingAsync). Nothing acquires
    /// <c>_writeLock</c> before <c>_gate</c> → no deadlock. A clean tree is a no-op
    /// (CommitPendingAsync returns null) — the same "no-op when clean" semantics the
    /// direct path had. Callers that already hold <c>_gate</c> must NOT call
    /// <see cref="CommitAsync"/> (non-reentrant — deadlock); they call this.
    /// </summary>
    private async Task GitCommitAsync(string message, CancellationToken ct)
    {
        await _vault.CommitPendingAsync(message, ct);
    }

    private async Task WriteUncommittedAsync(string relativePath, string content, CancellationToken ct)
    {
        await _vault.WriteRecordAsync(
            relativePath, content, commitMessage: string.Empty,
            expectedHash: null, commit: false, ct: ct);
    }

    private static void EnsureActionId(string actionId)
    {
        if (actionId.Length != "action-NN".Length ||
            !actionId.StartsWith("action-", StringComparison.Ordinal) ||
            !RequestIds.IsActionNumber(actionId[7..]))
        {
            throw new ArgumentException($"invalid action id '{actionId}' (expected action-NN)");
        }
    }

    private static int SequenceOf(string requestId) =>
        int.Parse(requestId[11..], System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Verifies a data path is a canonical <c>requests/&lt;Type&gt;/Data/yyyy/MM/dd/#####</c>
    /// folder — every durable access goes through this (§9: a crafted path from an API
    /// client can never reach outside the requests tree).
    /// </summary>
    private void EnsureDataPath(string dataPath)
    {
        if (!IsCanonicalDataPath(dataPath))
            throw new VaultException(
                $"data path '{dataPath}' is not a canonical requests/<Type>/Data/yyyy/MM/dd/##### folder");
    }

    /// <summary>
    /// True when <paramref name="dataPath"/> is the canonical
    /// <c>requests/&lt;Type&gt;/Data/yyyy/MM/dd/#####</c> folder shape (the same rules
    /// <see cref="EnsureDataPath"/> enforces — shared with the attachment writer,
    /// Phase 10E-b, so the path rule has one source). The task-type segment must be
    /// identifier-safe: it becomes a path component (§9).
    /// </summary>
    public static bool IsCanonicalDataPath(string? dataPath)
    {
        if (dataPath is null ||
            !dataPath.StartsWith(RootDirectory + "/", StringComparison.Ordinal) ||
            dataPath.Contains('\\') || dataPath.Contains(':') ||
            dataPath.Split('/').Length != 7 ||
            dataPath.Split('/')[^1].Length != 5 ||
            !int.TryParse(dataPath.Split('/')[^1], out _))
            return false;

        var taskType = dataPath.Split('/')[1];
        return taskType.Length > 0 &&
               char.IsAsciiLetterUpper(taskType[0]) &&
               taskType.All(char.IsAsciiLetterOrDigit);
    }
}
