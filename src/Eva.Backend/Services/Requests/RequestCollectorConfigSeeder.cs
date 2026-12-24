using Eva.Backend.Services.Storage.Vault;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// Seeds the v1 collector configs into the vault at startup (SkillVaultSeeder /
/// TemplateStore.SeedDefaultsAsync precedent, §6.10: configs live in the vault —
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
///     25 — a STRING value, the only shape <see cref="TaskTypeConfig"/> keeps).</item>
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
    /// <summary>The v1 default configs: (taskType, adapter, pollIntervalMinutes, graph kind).</summary>
    public static readonly IReadOnlyList<(string TaskType, string Adapter, int PollMinutes, string Kind)> Defaults =
    [
        ("Mails", "graph", 60, "mail"),
        ("Teams", "graph", 10, "teams"),
    ];

    public const string ConfigFileName = "config.json";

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

        if (seeded > 0)
        {
            await _vault.CommitPendingAsync("requests: seed collector configs", ct);
            _logger.LogInformation("collector: seeded {Count} default config(s): {Types}",
                seeded, string.Join(", ", Defaults.Select(d => d.TaskType)));
        }

        return seeded;
    }

    /// <summary>
    /// Renders a seed config: the §6.10 contract fields plus the graph adapter's
    /// required settings (<c>kind</c>, <c>maxAttachmentMb</c> — the size limit as a
    /// STRING, the only value shape <see cref="TaskTypeConfig"/> keeps). No secrets
    /// (§6.10/§6.9): the adapter resolves its credentials through sign-in.
    /// </summary>
    public static string SerializeConfig(
        string taskType, string adapter, int pollIntervalMinutes, string kind) =>
        $$"""
        {
          "taskType": "{{taskType}}",
          "adapter": "{{adapter}}",
          "pollIntervalMinutes": {{pollIntervalMinutes}},
          "settings": {
            "kind": "{{kind}}",
            "maxAttachmentMb": "{{RequestAttachments.DefaultMaxAttachmentMb}}"
          }
        }
        """ + "\n";
}
