using Eva.Backend.Services.Storage.Vault;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Skills;

/// <summary>
/// Seeds the v1 skill contracts + <c>Agents.md</c> into the vault at startup
/// (TemplateStore.SeedDefaultsAsync precedent, §16: "Skills and Agents.md live in the
/// vault"). Binding rules:
/// <list type="bullet">
///   <item><b>Skills:</b> every <c>SkillDefaults.All</c> contract whose folder does NOT
///     exist yet is written (the vault is the source of truth — existing skill folders
///     are user-owned and NEVER touched). A non-empty skills/ folder with missing
///     defaults (partial seed / crash window / deleted folder — review 10C-MINOR-3) is
///     REPAIRED: only the missing names are added, with a warning log; a pristine
///     vault seeds everything quietly.</item>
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

        // Repair policy (review 10C-MINOR-3): the old all-or-nothing check
        // ("skills/ empty → seed everything") wedged a vault whose skills/ folder held a
        // PARTIAL set — a crash mid-seed (or a user who deleted one default folder) left
        // the missing defaults stranded forever: HasAnySkill() was true, so nothing was
        // ever written again. Detection: "skills/ not empty, but default names missing"
        // → write ONLY the missing defaults (idempotent, ONE commit) and warn. A user
        // edit is never touched — existing skill folders are owned by the user; only
        // names from SkillDefaults.All that have no folder are added.
        var existingNames = new HashSet<string>(StringComparer.Ordinal);
        var skillsRoot = Path.Combine(_vault.RootPath, SkillsDirectory);
        if (Directory.Exists(skillsRoot))
        {
            foreach (var dir in Directory.EnumerateDirectories(skillsRoot))
                if (File.Exists(Path.Combine(dir, SkillFileName)))
                    existingNames.Add(Path.GetFileName(dir));
        }

        var missing = SkillDefaults.All.Where(s => !existingNames.Contains(s.Name)).ToList();
        if (missing.Count > 0)
        {
            foreach (var skill in missing)
            {
                SkillNames.EnsureValid(skill.Name);
                await _vault.WriteRecordAsync(
                    $"{SkillsDirectory}/{skill.Name}/{SkillFileName}",
                    SkillFiles.Serialize(skill),
                    commitMessage: string.Empty, // deferred to the seed commit below
                    expectedHash: null, commit: false, ct: ct);
                seeded++;
            }

            if (existingNames.Count > 0)
                _logger.LogWarning(
                    "skills: repair — {Count} default contract(s) missing from a non-empty " +
                    "skills/ folder (partial seed / crash window / deleted folder): {Names} — " +
                    "added; existing skills untouched",
                    missing.Count, string.Join(", ", missing.Select(s => s.Name)));
            else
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
