using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eva.Backend.Services.Storage.Vault;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// Seeds the v1 collector configs into the vault at startup (SkillVaultSeeder
/// seeding precedent, §6.10: configs live in the vault —
/// "a new task type works with only config.json + Skill.md, no code"). Binding
/// rules:
/// <list type="bullet">
///   <item>Written ONLY when the file is missing — existing configs are user-owned
///     and NEVER touched (a user's edited adapter/poll/settings survives every
///     startup; idempotent: a second run is a no-op).</item>
///   <item>NO secrets in the configs (§6.10: "secrets are never in config — only
///     named references resolved through ISecretStore"); the graph adapter resolves
///     its credentials through <c>IM365Auth</c>/sign-in, never through the config.
///     Since 10E-b the seeds carry the adapter's REQUIRED settings: <c>kind</c>
///     (<c>mail</c>/<c>teams</c> — a graph config without a valid kind is skipped as
///     invalid) and <c>maxAttachmentMb</c> (the §6.10 attachment size limit, default
///     25 — a STRING value, the only shape <see cref="TaskTypeConfig"/> keeps). The
///     Mails seed additionally carries <c>maxAgeDays</c> (the received-date window
///     default 21 — MAIL-only setting; existing configs are never migrated).</item>
///   <item>One Git commit covers the whole seed (startup, not tick-paced — §6.7).</item>
/// </list>
/// The seeded types match the counter policy's task types (§5.6: mail + teams tiles):
/// <c>Mails</c> (graph/mail, 60 min) and <c>Teams</c> (graph/teams, 10 min). NOTE:
/// a config seeded by an EARLIER Eva version (no <c>settings.kind</c>) is now invalid
/// for the graph adapter — the collector logs it and skips it (the system keeps
/// running, §6.10); the user adds <c>"settings": {"kind": "mail"}</c> by hand. The
/// seeder never touches existing files, so it cannot repair that case automatically.
/// </summary>
public sealed class RequestCollectorConfigSeeder
{
    /// <summary>The v1 default configs: (taskType, adapter, pollIntervalMinutes, graph kind).
    /// The GRAPH seeds only — the jira/gitlab seeds carry adapter-specific settings and
    /// are serialized by their own helpers (Wave 7a).</summary>
    public static readonly IReadOnlyList<(string TaskType, string Adapter, int PollMinutes, string Kind)> Defaults =
    [
        ("Mails", "graph", 60, "mail"),
        ("Teams", "graph", 10, "teams"),
    ];

    public const string ConfigFileName = "config.json";

    // -- Wave 7a (§14.1 row 7): the JIRA + GitLab seeds ---------------------------------------------
    //    The program's first real extensibility proof: a new Jira task type runs with only
    //    config.json + skill files. The seeds carry the adapter's REQUIRED settings —
    //    the jira views map (viewKey → JQL, the §5.5 saved views) and the gitlab project
    //    list — so a fresh vault works out of the box (credentials still resolve through
    //    ISecretStore, never the config: §6.10/§9).

    /// <summary>The seeded JIRA task types (counter tiles jira_new/roadmap_ready count them).</summary>
    public const string JiraTicketsTaskType = "JiraTickets";
    public const string RoadmapReadyTaskType = "RoadmapReady";

    /// <summary>The seeded GitLab task type (staleness watch; no counter tile in v1).</summary>
    public const string GitLabTaskType = "GitLab";

    /// <summary>Poll cadences (minutes) of the Wave-7a seeds.</summary>
    public const int JiraTicketsPollMinutes = 60;
    public const int RoadmapReadyPollMinutes = 120;
    public const int GitLabPollMinutes = 120;

    /// <summary>
    /// The four §5.5 saved views for project MP (lead lock, Wave-7a): the JiraTickets
    /// type watches all four; each view key is also the saved-view chip identity the
    /// 7b UI wires (the adapter's body carries <c>Views: &lt;keys&gt;</c> per issue).
    /// </summary>
    public static readonly IReadOnlyList<KeyValuePair<string, string>> JiraTicketsViews =
    [
        new("veracode-open",
            "project = MP AND labels = Veracode AND statusCategory != \"Done\""),
        new("mp-unassigned",
            "project = MP AND assignee is EMPTY AND statusCategory != \"Done\""),
        new("sprint-no-epic",
            "project = MP AND sprint in openSprints() AND \"Epic Link\" is EMPTY " +
            "AND statusCategory != \"Done\""),
        new("unresolved-blocker",
            "project = MP AND issuetype = Blocker AND resolution = Unresolved"),
    ];

    /// <summary>
    /// RoadmapReady's ONE example view (lead lock): a hand-editable starting point —
    /// the user replaces the JQL with the real roadmap query (the config is user-owned
    /// after seeding; the seeder never touches it again).
    /// </summary>
    public static readonly IReadOnlyList<KeyValuePair<string, string>> RoadmapReadyViews =
    [
        new("roadmap-ready",
            "project = MP AND labels in (Roadmap, RoadmapReady) AND statusCategory != \"Done\""),
    ];

    /// <summary>
    /// ALL seeded task types (graph + Wave-7a jira/gitlab) — the stable key set the
    /// backlog counter (<see cref="Counters.RequestBacklogCounterService"/>'s
    /// CountAllBacklog) reports on a fresh vault too, and the widget icon row keys off.
    /// </summary>
    public static readonly IReadOnlyList<string> SeededTaskTypes =
    [
        "Mails", "Teams", JiraTicketsTaskType, RoadmapReadyTaskType, GitLabTaskType,
    ];

    // -- Wave 6 (§6.10 WorkLogSubmission, §16 row 1092) ------------------------------------------
    //    The built-in daily collector's config: adapter "worklog" (the registry marker —
    //    the actual daily collection runs in WorkLogSubmissionCollectorService, born-proposed
    //    filing cannot ride the generic CreateAsync path), the local hour the daily request
    //    opens at (default 18:00), the action-02 report target (wiki | easystep, default
    //    wiki) and the attachment cap (25 — the §6.10 default; this collector files no
    //    attachments, the cap rides for uniformity). No pollIntervalMinutes: the daily
    //    cadence is the hour gate, not a poll interval.

    /// <summary>The WorkLogSubmission task type this seeder fills.</summary>
    public const string WorkLogSubmissionTaskType = "WorkLogSubmission";

    /// <summary>The default local hour (18:00 — §6.10).</summary>
    public const string WorkLogSubmissionDefaultHour = "18:00";

    /// <summary>The default action-02 report target (§16: "EasyStep or Wiki report").</summary>
    public const string WorkLogSubmissionDefaultTarget = "wiki";

    private readonly VaultStore _vault;
    private readonly ILogger<RequestCollectorConfigSeeder> _logger;

    public RequestCollectorConfigSeeder(VaultStore vault, ILogger<RequestCollectorConfigSeeder>? logger = null)
    {
        _vault = vault;
        _logger = logger ?? NullLogger<RequestCollectorConfigSeeder>.Instance;
    }

    public async Task<int> SeedDefaultsAsync(CancellationToken ct = default)
    {
        var seeded = 0;
        foreach (var (taskType, adapter, pollMinutes, kind) in Defaults)
        {
            var relative = $"{RequestVaultStore.RootDirectory}/{taskType}/{ConfigFileName}";
            if (File.Exists(_vault.Resolve(relative)))
                continue; // user-owned — never overwritten (§6.10 config promise)

            await _vault.WriteRecordAsync(
                relative,
                SerializeConfig(taskType, adapter, pollMinutes, kind),
                commitMessage: string.Empty, // deferred to the seed commit below
                expectedHash: null,
                commit: false,
                ct: ct);
            seeded++;
        }

        // Wave 6: the built-in daily collector's config (same idempotent discipline —
        // written ONLY when missing, user-edited configs are never touched).
        var worklogRelative =
            $"{RequestVaultStore.RootDirectory}/{WorkLogSubmissionTaskType}/{ConfigFileName}";
        if (!File.Exists(_vault.Resolve(worklogRelative)))
        {
            await _vault.WriteRecordAsync(
                worklogRelative,
                SerializeWorkLogSubmissionConfig(),
                commitMessage: string.Empty,
                expectedHash: null,
                commit: false,
                ct: ct);
            seeded++;
        }

        // Wave 7a: the JIRA seeds (JiraTickets with the four §5.5 saved views +
        // RoadmapReady with one example view) and the GitLab seed — same idempotent
        // discipline (written ONLY when missing; user edits are never touched).
        foreach (var (taskType, views, pollMinutes) in new[]
                 {
                     (JiraTicketsTaskType, JiraTicketsViews, JiraTicketsPollMinutes),
                     (RoadmapReadyTaskType, RoadmapReadyViews, RoadmapReadyPollMinutes),
                 })
        {
            var relative = $"{RequestVaultStore.RootDirectory}/{taskType}/{ConfigFileName}";
            if (File.Exists(_vault.Resolve(relative)))
                continue; // user-owned — never overwritten (§6.10 config promise)

            await _vault.WriteRecordAsync(
                relative,
                SerializeJiraConfig(taskType, pollMinutes, views),
                commitMessage: string.Empty, // deferred to the seed commit below
                expectedHash: null,
                commit: false,
                ct: ct);
            seeded++;
        }

        var gitlabRelative = $"{RequestVaultStore.RootDirectory}/{GitLabTaskType}/{ConfigFileName}";
        if (!File.Exists(_vault.Resolve(gitlabRelative)))
        {
            await _vault.WriteRecordAsync(
                gitlabRelative,
                SerializeGitLabConfig(),
                commitMessage: string.Empty,
                expectedHash: null,
                commit: false,
                ct: ct);
            seeded++;
        }

        if (seeded > 0)
        {
            await _vault.CommitPendingAsync("requests: seed collector configs", ct);
            _logger.LogInformation("collector: seeded {Count} default config(s): {Types}",
                seeded, string.Join(", ", SeededTaskTypes.Append(WorkLogSubmissionTaskType)));
        }

        return seeded;
    }

    /// <summary>
    /// Renders a seed config: the §6.10 contract fields plus the graph adapter's
    /// required settings (<c>kind</c>, <c>maxAttachmentMb</c> — the size limit as a
    /// STRING, the only value shape <see cref="TaskTypeConfig"/> keeps). The MAIL seed
    /// additionally carries <c>maxAgeDays</c> (the received-date window default —
    /// fresh-vault visibility/discoverability; MAIL-only setting, the Teams seed does
    /// not carry it). No secrets (§6.10/§6.9): the adapter resolves its credentials
    /// through sign-in. Existing configs are user-owned and NEVER touched (the seeder
    /// only writes missing files — no migration/repair of existing configs).
    /// </summary>
    public static string SerializeConfig(
        string taskType, string adapter, int pollIntervalMinutes, string kind)
    {
        var settings = new JsonObject
        {
            ["kind"] = kind,
            ["maxAttachmentMb"] =
                RequestAttachments.DefaultMaxAttachmentMb.ToString(CultureInfo.InvariantCulture),
        };
        if (string.Equals(kind, "mail", StringComparison.OrdinalIgnoreCase))
            settings["maxAgeDays"] =
                GraphCollectorSettings.DefaultMaxAgeDays.ToString(CultureInfo.InvariantCulture);

        var doc = new JsonObject
        {
            ["taskType"] = taskType,
            ["adapter"] = adapter,
            ["pollIntervalMinutes"] = pollIntervalMinutes,
            ["settings"] = settings,
        };
        return doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    /// <summary>
    /// Renders a JIRA seed config (Wave 7a): the views map is a JSON-object STRING
    /// (<c>settings.views</c> — the only structured shape <see cref="TaskTypeConfig"/>
    /// keeps; the flat <c>view.&lt;key&gt;</c> keys are the user-editable alternative
    /// the adapter also accepts). Built with <see cref="JsonNode"/> so the JQL quotes
    /// escape correctly. No secrets (§6.10/§6.9): the PAT/e-mail resolve through
    /// ISecretStore, never the config.
    /// </summary>
    public static string SerializeJiraConfig(
        string taskType, int pollIntervalMinutes,
        IReadOnlyList<KeyValuePair<string, string>> views)
    {
        var viewsObj = new JsonObject();
        foreach (var (key, jql) in views)
            viewsObj[key] = jql;

        var doc = new JsonObject
        {
            ["taskType"] = taskType,
            ["adapter"] = "jira",
            ["pollIntervalMinutes"] = pollIntervalMinutes,
            ["settings"] = new JsonObject
            {
                ["views"] = viewsObj.ToJsonString(),
                ["maxAttachmentMb"] =
                    RequestAttachments.DefaultMaxAttachmentMb.ToString(CultureInfo.InvariantCulture),
            },
        };
        return doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    /// <summary>
    /// Renders the GitLab seed config (Wave 7a): an EMPTY project list is the honest
    /// starting point (the user fills <c>settings.projects</c> with their
    /// group/project paths; the adapter logs the skipped poll until then — config-
    /// warning-throttled). Age threshold defaults to 30 days. No secrets: the PAT
    /// resolves through ISecretStore (<c>Eva/gitlab/pat</c>).
    /// </summary>
    public static string SerializeGitLabConfig(string projects = "")
    {
        var doc = new JsonObject
        {
            ["taskType"] = GitLabTaskType,
            ["adapter"] = "gitlab",
            ["pollIntervalMinutes"] = GitLabPollMinutes,
            ["settings"] = new JsonObject
            {
                ["projects"] = projects,
                ["ageDays"] = GitLabCollectorSettings.DefaultAgeDays.ToString(CultureInfo.InvariantCulture),
                ["maxAttachmentMb"] =
                    RequestAttachments.DefaultMaxAttachmentMb.ToString(CultureInfo.InvariantCulture),
            },
        };
        return doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    /// <summary>
    /// Renders the WorkLogSubmission seed config (Wave 6, §6.10): the adapter marker
    /// ("worklog" — resolves through the collector registry), the local hour, the
    /// action-02 target and the attachment cap. All settings are STRINGS (the only
    /// value shape <see cref="TaskTypeConfig"/> keeps). No secrets (§6.10/§6.9) and no
    /// poll interval — the daily cadence is the hour gate.
    /// </summary>
    public static string SerializeWorkLogSubmissionConfig() =>
        $$"""
        {
          "taskType": "{{WorkLogSubmissionTaskType}}",
          "adapter": "{{WorkLogSubmissionCollectorService.AdapterId}}",
          "settings": {
            "hour": "{{WorkLogSubmissionDefaultHour}}",
            "reportTarget": "{{WorkLogSubmissionDefaultTarget}}",
            "maxAttachmentMb": "{{RequestAttachments.DefaultMaxAttachmentMb}}"
          }
        }
        """ + "\n";
}
