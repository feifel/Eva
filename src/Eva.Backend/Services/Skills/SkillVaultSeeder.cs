using Eva.Backend.Services.Storage.Vault;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Skills;

/// <summary>
/// Seeds the v1 skill contracts + <c>Agents.md</c> into the vault at startup
/// (TemplateStore.SeedDefaultsAsync precedent, §16: "Skills and Agents.md live in the
/// vault"). Binding rules:
/// <list type="bullet">
///   <item><b>Skills:</b> seeded only when <c>skills/</c> holds NO <c>Skill.md</c> at
///     all (the vault is the source of truth — a user who added/edited skills has taken
///     ownership and is never overwritten; partial seeding would surprise).</item>
///   <item><b>Agents.md:</b> seeded when the file is missing (independently of the
///     skills — policy and contracts evolve on their own).</item>
///   <item>One Git commit covers the whole seed (startup, not tick-paced — §6.7).</item>
/// </list>
/// Idempotent: a second run is a no-op. Returns the number of files written.
/// </summary>
public sealed class SkillVaultSeeder
{
    public const string SkillsDirectory = "skills";
    public const string SkillFileName = "Skill.md";

    private readonly VaultStore _vault;
    private readonly ILogger<SkillVaultSeeder> _logger;

    public SkillVaultSeeder(VaultStore vault, ILogger<SkillVaultSeeder>? logger = null)
    {
        _vault = vault;
        _logger = logger ?? NullLogger<SkillVaultSeeder>.Instance;
    }

    public async Task<int> SeedDefaultsAsync(CancellationToken ct = default)
    {
        var seeded = 0;

        if (!HasAnySkill())
        {
            foreach (var skill in SkillDefaults.All)
            {
                SkillNames.EnsureValid(skill.Name);
                await _vault.WriteRecordAsync(
                    $"{SkillsDirectory}/{skill.Name}/{SkillFileName}",
                    SkillFiles.Serialize(skill),
                    commitMessage: string.Empty, // deferred to the seed commit below
                    expectedHash: null, commit: false, ct: ct);
                seeded++;
            }
            _logger.LogInformation("skills: seeded {Count} v1 skill contracts", seeded);
        }

        var agentsPath = AgentsMdDefaults.FileName;
        if (!File.Exists(_vault.Resolve(agentsPath)))
        {
            await _vault.WriteRecordAsync(
                agentsPath, AgentsMdDefaults.Content,
                commitMessage: string.Empty, expectedHash: null, commit: false, ct: ct);
            seeded++;
            _logger.LogInformation("vault: seeded default Agents.md");
        }

        if (seeded > 0)
            await _vault.CommitPendingAsync(
                $"skills: seed v1 skill contracts + {AgentsMdDefaults.FileName}", ct);

        return seeded;
    }

    /// <summary>
    /// True when any top-level <c>skills/&lt;Name&gt;/Skill.md</c> exists. Deliberately
    /// NOT recursive (review 10C-NIT-2): discovery only ever reads the contract level —
    /// a nested <c>skills/a/b/Skill.md</c> is undiscoverable, so it must not block
    /// seeding either (otherwise a stray nesting would wedge the vault forever).
    /// </summary>
    public bool HasAnySkill()
    {
        var root = Path.Combine(_vault.RootPath, SkillsDirectory);
        if (!Directory.Exists(root))
            return false;
        return Directory.EnumerateDirectories(root)
            .Any(d => File.Exists(Path.Combine(d, SkillFileName)));
    }
}
