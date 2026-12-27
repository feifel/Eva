using Eva.Backend.Services.Storage.Vault;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Text.Json;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// Fresh-vault demo request seeding (§16 Wave 12, <c>requests:seedDemoRequests</c>,
/// DEFAULT ON): a freshly created vault gets exactly TWO demo requests per known UI
/// task type — one PENDING (born-proposed via the pipeline's <c>CreateWithProposalAsync</c>
/// path, so it lands directly in <c>02-AiActionProposals</c> with a machine-block
/// proposal, ≥2 actions — the ToDo pending one carries the stacked-actions shape — and
/// a full log trail) and one DONE (proposed → rejected through the pipeline's public
/// API — the full audit trail, no executor needed). Every request carries a valid
/// subject (<c>[Demo] </c> prefix), request.md body, metadata (source kind
/// <c>seed</c>), proposal and actions with small typed payloads matching each
/// skill's field schema.
///
/// FRESH-ONLY + IDEMPOTENT: the seeder checks BOTH a vault-level marker
/// (<c>requests/.demoSeed.json</c>, written through VaultStore so it rides a commit)
/// AND the absence of ANY existing request (a subdirectory under <c>requests/</c> =
/// data folders or type/Workflow trees). The marker is written ONLY when seeding
/// actually ran — flipping the flag on later still seeds a vault that stayed fresh.
/// An EXISTING vault is never touched (the user's production vault has requests from
/// day one).
///
/// The demo requests use the GENERAL per-type-per-day allocator (never the fixed
/// 00000 collector pin — that is the WorkLogSubmission COLLECTOR's dedup contract,
/// §16, not an allocation constraint), so both WorkLogSubmission demos get ordinary
/// 00001/00002 ids.
/// </summary>
public sealed class DemoRequestSeeder
{
    /// <summary>The vault-relative marker file (written through VaultStore — it rides
    /// a Git commit like every other durable record).</summary>
    public const string MarkerRelativePath = "requests/.demoSeed.json";

    /// <summary>The demo marker's subject prefix — the UI/harness can spot demo
    /// records by it (§16: "clearly marked as test/demo").</summary>
    public const string DemoSubjectPrefix = "[Demo] ";

    /// <summary>The source kind stamped onto every demo request's metadata.</summary>
    public const string DemoSourceKind = "seed";

    /// <summary>The model name recorded in the proposal frontmatter.</summary>
    public const string DemoModelName = "demo-seeder";

    /// <summary>The known UI task types (§5.5 Tab 1 subtabs) — the seeder's contract
    /// list. A type added here gets its two demos on the NEXT fresh vault (an existing
    /// vault is never touched, so new types do not retrofit into it).</summary>
    public static IReadOnlyList<string> DemoTaskTypes { get; } =
    [
        "ToDo", "Mails", "Teams", "JiraTickets", "GitLab",
        "ToBeDocumented", "WorkLogSubmission", "WikiDraft",
    ];

    private readonly RequestPipelineService _pipeline;
    private readonly VaultStore _vault;
    private readonly RequestOptions _options;
    private readonly ILogger<DemoRequestSeeder> _logger;

    public DemoRequestSeeder(
        RequestPipelineService pipeline,
        VaultStore vault,
        RequestOptions options,
        ILogger<DemoRequestSeeder> logger)
    {
        _pipeline = pipeline;
        _vault = vault;
        _options = options;
        _logger = logger;
    }

    /// <summary>Seeds the demo set IF (and only if) the vault is fresh AND the flag is
    /// on. Returns the number of requests seeded (0 = skipped). Never throws on the
    /// skip paths; per-type failures are logged and the remaining types still seed
    /// (the marker is then NOT written — a partial set stays visible as incomplete and
    /// the log says so). The startup wiring wraps this in its own never-throw guard:
    /// a demo seed must never brick the app.</summary>
    public async Task<int> SeedIfFreshAsync(CancellationToken ct = default)
    {
        if (!_options.SeedDemoRequests)
        {
            _logger.LogDebug("Demo request seeding disabled (requests:seedDemoRequests=false) — skipping");
            return 0;
        }

        if (await MarkerExistsAsync(ct))
        {
            _logger.LogDebug("Demo request seeding: marker {Path} present — vault already seeded, skipping",
                MarkerRelativePath);
            return 0;
        }

        if (HasExistingRequests())
        {
            _logger.LogInformation(
                "Demo request seeding skipped — the vault already carries requests (existing vaults are never touched)");
            return 0;
        }

        var now = DateTimeOffset.UtcNow;
        var seeded = 0;
        var failures = 0;
        foreach (var taskType in DemoTaskTypes)
        {
            try
            {
                await SeedPendingAsync(taskType, now, ct);
                await SeedDoneAsync(taskType, now, ct);
                seeded += 2;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures++;
                _logger.LogWarning(ex,
                    "Demo request seeding: type {TaskType} failed — continuing with the remaining types",
                    taskType);
            }
        }

        if (failures == 0)
        {
            await WriteMarkerAsync(now, ct);
            _logger.LogInformation(
                "Demo request seeding: {Count} demo request(s) seeded into the fresh vault ({Types} task types)",
                seeded, DemoTaskTypes.Count);
        }
        else
        {
            // INCOMPLETE — no marker (the seeded requests themselves make the vault
            // non-fresh for the next startup; the log is the honest record).
            _logger.LogWarning(
                "Demo request seeding INCOMPLETE — {Failed} of {Total} task type(s) failed; marker NOT written",
                failures, DemoTaskTypes.Count);
        }
        return seeded;
    }

    // -- the fresh-detection rule -----------------------------------------------------------------

    private async Task<bool> MarkerExistsAsync(CancellationToken ct)
    {
        string? raw;
        try
        {
            raw = await _vault.ReadRecordAsync(MarkerRelativePath, ct);
        }
        catch (IOException)
        {
            return false; // unreadable marker = absent; the requests-tree check still guards
        }
        if (raw is null)
            return false;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.TryGetProperty("seededAt", out _);
        }
        catch (JsonException)
        {
            return false; // corrupt marker = absent (re-seed is guarded by the requests tree anyway)
        }
    }

    /// <summary>The requests-tree scan: a subdirectory under <c>requests/</c> counts as
    /// an EXISTING type tree only when it actually carries request content — a
    /// <c>Data/</c> (data folders <c>Data/yyyy/MM/dd/#####</c>) or <c>Workflow/</c>
    /// (<c>01|02|03</c> pointer folders) subfolder. A folder holding nothing but a
    /// <c>config.json</c> is the product's OWN collector-config seed (RequestCollector-
    /// ConfigSeeder runs BEFORE this seeder at startup) or a harness fixture — NOT user
    /// request data; counting those folders would permanently disable the feature on
    /// every fresh vault. The marker itself is a FILE, so it never trips this check.</summary>
    private bool HasExistingRequests()
    {
        var requestsRoot = Path.Combine(_vault.RootPath, RequestVaultStore.RootDirectory);
        if (!Directory.Exists(requestsRoot))
            return false;
        try
        {
            return Directory.EnumerateDirectories(requestsRoot)
                .Any(dir => Directory.Exists(Path.Combine(dir, "Data"))
                         || Directory.Exists(Path.Combine(dir, "Workflow")));
        }
        catch (IOException)
        {
            return true; // unreadable tree = assume NOT fresh (never touch what we cannot see)
        }
    }

    private async Task WriteMarkerAsync(DateTimeOffset now, CancellationToken ct)
    {
        // camelCase — the marker is read back by MarkerExistsAsync and the harness
        // (JsonNamingPolicy default is PascalCase, which would mismatch both).
        var marker = JsonSerializer.Serialize(new DemoSeedMarker
        {
            Version = 1,
            SeededAt = now,
            TaskTypes = DemoTaskTypes,
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        await _vault.WriteRecordAsync(
            MarkerRelativePath, marker, "requests: demo seeding marker", ct: ct);
    }

    private sealed record DemoSeedMarker
    {
        public int Version { get; init; }
        public DateTimeOffset SeededAt { get; init; }
        public IReadOnlyList<string> TaskTypes { get; init; } = [];
    }

    // -- the two demo requests per type ------------------------------------------------------------

    private Task<RequestRecord> SeedPendingAsync(string taskType, DateTimeOffset now, CancellationToken ct) =>
        CreateDemoAsync(taskType, "pending", "review the proposal",
            ActionsFor(taskType, now, pending: true), now, ct);

    private async Task SeedDoneAsync(string taskType, DateTimeOffset now, CancellationToken ct)
    {
        var record = await CreateDemoAsync(taskType, "done", "archive the demo",
            ActionsFor(taskType, now, pending: false), now, ct);
        // DONE = proposed → rejected through the pipeline's PUBLIC API — the full audit
        // trail (request.rejected + the action flips), pointer deleted, data kept.
        await _pipeline.RejectAsync(taskType, record.Id, ct);
    }

    private async Task<RequestRecord> CreateDemoAsync(
        string taskType, string flavour, string purpose,
        IReadOnlyList<ProposeActionInput> actions, DateTimeOffset now, CancellationToken ct)
    {
        var input = new CreateRequestInput(
            TaskType: taskType,
            Subject: DemoSubjectPrefix + $"{taskType} demo — {flavour} request ({purpose})",
            Body:
                $"This is a **demo seed request** ({DemoSubjectPrefix} marker, source kind `{DemoSourceKind}`) " +
                $"created by the fresh-vault seeder so the {taskType} request-type UI state is exercisable " +
                $"immediately. It is safe to delete; an existing vault is never touched by the seeder.",
            Priority: null,
            ExternalId: $"demo-seed:{taskType}:{flavour}",
            Participants: null,
            Source: new RequestSource(DemoSourceKind, $"demo-seed:{taskType}:{flavour}", null),
            CreatedAt: now);

        // BORN-PROPOSED: the request lands directly in 02-AiActionProposals (never
        // `requested` — the proposer scan would rewrite the seeded proposal), with the
        // standard proposal.md machine block, ONE commit. fixedSequence stays null:
        // the GENERAL per-type-per-day allocator (the fixed 00000 pin belongs to the
        // WorkLogSubmission collector's dedup contract, §16).
        return await _pipeline.CreateWithProposalAsync(input, actions,
            model: DemoModelName, proposalMarkdown: null, fixedSequence: null, ct: ct);
    }

    // -- the per-type action sets (ONLY skills that apply to the task type; typed payloads
    //    match each skill's field schema — §6.10 machine-readable schema) --------------------------

    private static IReadOnlyList<ProposeActionInput> ActionsFor(string taskType, DateTimeOffset now, bool pending)
    {
        var day = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var dueAt = now.AddDays(7).ToString("yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture);

        return taskType switch
        {
            // The stacked-actions shape: TWO actions so the Actions tab (checkboxes,
            // add/remove, subset approval) is exercisable on the ToDo type too.
            "ToDo" =>
            [
                Action("todo.create", "Create a todo from the demo request",
                    ("title", "[Demo] Review the Eva worklog pipeline"),
                    ("body", "Demo seed action — safe to delete.")),
                Action("todo.schedule_reminder", "Remind about the demo todo",
                    ("title", "[Demo] Review the Eva worklog pipeline"),
                    ("dueAt", dueAt)),
            ],

            "Mails" => pending
                ?
                [
                    Action("mail.draft", "Draft a reply to the demo mail",
                        ("to", "colleague@contoso.com"),
                        ("subject", "Re: [Demo] quarterly report"),
                        ("body", "Draft body — demo seed content.")),
                    Action("text.copy", "Copy the demo result text",
                        ("text", "[Demo] copied result text")),
                ]
                : [Action("mail.draft", "Draft a reply (done demo)",
                    ("to", "colleague@contoso.com"),
                    ("subject", "Re: [Demo] done"),
                    ("body", "Done-demo draft body."))],

            "Teams" => pending
                ?
                [
                    Action("teams.draft", "Open a Teams deep link with the demo answer",
                        ("to", "Roman (demo)"),
                        ("text", "[Demo] Prefilled Teams answer text.")),
                    Action("text.copy", "Copy the demo link text",
                        ("text", "[Demo] teams copy text")),
                ]
                : [Action("teams.draft", "Open a Teams deep link (done demo)",
                    ("to", "Roman (demo)"),
                    ("text", "[Demo] done text."))],

            "JiraTickets" => pending
                ?
                [
                    Action("jira.create_issue", "Create the demo JIRA issue",
                        ("title", "[Demo] Investigate the demo finding"),
                        ("body", "Issue body — demo seed content."),
                        ("issuetype", "Task")),
                    Action("text.copy", "Copy the demo issue key placeholder",
                        ("text", "[Demo] DEMO-1")),
                ]
                : [Action("jira.create_issue", "Create the demo issue (done demo)",
                    ("title", "[Demo] done issue"),
                    ("issuetype", "Task"))],

            "GitLab" => pending
                ?
                [
                    Action("url.open", "Open the demo merge request",
                        ("url", "https://gitlab.example.com/demo/project/-/merge_requests/1")),
                    Action("text.copy", "Copy the demo branch name",
                        ("text", "demo/feature-branch")),
                ]
                : [Action("url.open", "Open the demo MR (done demo)",
                    ("url", "https://gitlab.example.com/demo/project/-/merge_requests/2"))],

            "ToBeDocumented" => pending
                ?
                [
                    Action("todo.document", "Document the demo topic",
                        ("title", "[Demo] Document the demo topic"),
                        ("body", "Notes for the documentation todo.")),
                    Action("todo.create", "Create the documentation todo",
                        ("title", "[Demo] Write the demo documentation")),
                ]
                : [Action("todo.document", "Document the topic (done demo)",
                    ("title", "[Demo] done documentation topic"))],

            // Both skills declare WorkLogSubmission explicitly — the only type whose
            // skills are NOT wildcards. day = the seed's day; groups = the per-ticket
            // submission JSON the handler expects (never executed in the demo).
            "WorkLogSubmission" => pending
                ?
                [
                    Action("jira.tempo.submit", "Submit the demo day to Tempo",
                        ("day", day),
                        ("groups",
                         """[{"ticket":"DEMO-1","entries":[{"startedAt":"09:00:00","endedAt":"10:30:00","seconds":5400}]}]"""),
                        ("tickets", "DEMO-1")),
                    Action("worklog.report", "Create the demo worklog report",
                        ("day", day),
                        ("target", "wiki"),
                        ("title", "[Demo] daily report"),
                        ("entries", "## Demo day\n\n- DEMO-1: 1.5 h")),
                ]
                : [Action("worklog.report", "Create the report (done demo)",
                    ("day", day),
                    ("target", "wiki"),
                    ("entries", "## Demo day (done)\n\n- DEMO-1: 1.0 h"))],

            "WikiDraft" => pending
                ?
                [
                    Action("wiki.create_entry", "Create the demo wiki entry",
                        ("title", "[Demo] Wiki entry seed"),
                        ("body", "Markdown body — demo seed content."),
                        ("tags", "demo, seed")),
                    Action("text.copy", "Copy the demo entry title",
                        ("text", "[Demo] Wiki entry seed")),
                ]
                : [Action("wiki.create_entry", "Create the wiki entry (done demo)",
                    ("title", "[Demo] done wiki entry"),
                    ("body", "Done-demo body."))],

            _ => throw new ArgumentException($"unknown demo task type '{taskType}'"),
        };

        // One action factory: the payload is the existing flat-YAML format built with
        // the same RequestActionPayload.Build the executor bridge uses (values are
        // quoted/escaped by Frontmatter.Quote — newlines survive).
        static ProposeActionInput Action(
            string skill, string summary, params (string Key, string Value)[] fields) =>
            new(skill, summary, RequestActionPayload.Build(
                fields.Select(f => new KeyValuePair<string, string?>(f.Key, f.Value))));
    }
}