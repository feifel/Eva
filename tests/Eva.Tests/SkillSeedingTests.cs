using Eva.Backend.Services.Skills;

namespace Eva.Tests;

/// <summary>
/// Vault seeding of the v1 skill contracts + <c>Agents.md</c> (§16 "Skills and Agents.md
/// live in the vault"): an empty <c>skills/</c> is
/// filled with the 8 defaults, the seeder is idempotent, a user's edited/extended
/// skills are never overwritten, and <c>Agents.md</c> is seeded independently.
/// </summary>
public sealed class SkillSeedingTests : IDisposable
{
    private readonly RequestTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    [Fact]
    public async Task Seed_EmptyVault_WritesTheTwelveDefaultsPlusAgentsMd()
    {
        Assert.False(_rig.Seeder.HasAnySkill());

        var seeded = await _rig.Seeder.SeedDefaultsAsync();

        Assert.Equal(13, seeded); // 12 skills + Agents.md (Wave 7a: + jira.create_issue)
        Assert.True(_rig.Seeder.HasAnySkill());

        foreach (var skill in SkillDefaults.All)
        {
            var path = _rig.Vault.Resolve($"skills/{skill.Name}/Skill.md");
            Assert.True(File.Exists(path), $"{skill.Name}/Skill.md must exist");
            var text = await File.ReadAllTextAsync(path);
            Assert.Contains($"name: {skill.Name}", text, StringComparison.Ordinal);
            Assert.Contains($"implementedBy: \"{skill.ImplementedBy}\"", text, StringComparison.Ordinal);
        }

        var agents = await File.ReadAllTextAsync(_rig.Vault.Resolve("Agents.md"));
        Assert.Equal(AgentsMdDefaults.Content, agents);
    }

    [Fact]
    public async Task Seed_SecondRun_IsANoOp()
    {
        await _rig.Seeder.SeedDefaultsAsync();
        var again = await _rig.Seeder.SeedDefaultsAsync();

        Assert.Equal(0, again); // idempotent — nothing left to seed
        Assert.True(_rig.Seeder.HasAnySkill());
    }

    [Fact]
    public async Task Seed_ExistingSkills_AreNeverOverwritten_EditedSkillSurvives()
    {
        // A user's edited skill + a custom skill already in the vault (+ Agents.md, so
        // the seed run has nothing left to write for THOSE files). MINOR-3 repair
        // policy: the MISSING defaults are still added (a non-empty skills/ folder no
        // longer wedges the vault) — the user's files are never touched.
        await _rig.Vault.WriteRecordAsync("Agents.md", AgentsMdDefaults.Content, "agents: seed");
        await _rig.Vault.WriteRecordAsync("skills/todo.create/Skill.md",
            """
            ---
            name: todo.create
            purpose: MY CUSTOM PURPOSE
            whenToUse: my rule
            taskTypes: [Mails]
            implementedBy: todo.create
            ---
            """, "skills: user edit");
        await _rig.Vault.WriteRecordAsync("skills/MyOwn/Skill.md",
            """
            ---
            name: MyOwn
            purpose: user extension
            implementedBy: text.copy
            ---
            """, "skills: user extension");

        var seeded = await _rig.Seeder.SeedDefaultsAsync();

        // 11 of the 12 defaults are missing (todo.create is the user's edited copy) —
        // Agents.md already exists → 11 files written by the repair.
        Assert.Equal(11, seeded);
        var edited = await File.ReadAllTextAsync(_rig.Vault.Resolve("skills/todo.create/Skill.md"));
        Assert.Contains("MY CUSTOM PURPOSE", edited, StringComparison.Ordinal); // preserved — never overwritten
        Assert.True(File.Exists(_rig.Vault.Resolve("skills/MyOwn/Skill.md"))); // untouched
        Assert.True(File.Exists(_rig.Vault.Resolve("skills/url.open/Skill.md"))); // the repair added it
        Assert.True(_rig.Seeder.HasAnySkill());
    }

    [Fact]
    public async Task Seed_PartialDefaultSet_IsRepaired_Idempotently()
    {
        // Review 10C-MINOR-3 (the crash-window case): skills/ holds a PARTIAL set of
        // defaults (e.g. a seed run interrupted after 2 of 8). The old all-or-nothing
        // check saw "skills not empty" and never repaired — the vault was wedged
        // forever. The repair adds ONLY the missing default contracts; user files are
        // untouched; a second run is a no-op.
        await _rig.Vault.WriteRecordAsync("skills/todo.create/Skill.md",
            """
            ---
            name: todo.create
            purpose: user-edited contract
            whenToUse: my rule
            taskTypes: [Mails]
            implementedBy: todo.create
            ---
            """, "skills: user edit");
        await _rig.Vault.WriteRecordAsync("skills/url.open/Skill.md",
            """
            ---
            name: url.open
            purpose: user-relocated contract
            whenToUse: my rule
            taskTypes: [Mails]
            implementedBy: url.open
            ---
            """, "skills: pre-existing");

        var seeded = await _rig.Seeder.SeedDefaultsAsync();

        // 10 missing defaults (12 - 2 existing) + Agents.md = 11 files.
        Assert.Equal(11, seeded);
        var todo = await File.ReadAllTextAsync(_rig.Vault.Resolve("skills/todo.create/Skill.md"));
        Assert.Contains("user-edited contract", todo, StringComparison.Ordinal); // user file preserved
        var url = await File.ReadAllTextAsync(_rig.Vault.Resolve("skills/url.open/Skill.md"));
        Assert.Contains("user-relocated contract", url, StringComparison.Ordinal); // user file preserved

        foreach (var missing in SkillDefaults.All.Where(s => s.Name is not ("todo.create" or "url.open")))
            Assert.True(File.Exists(_rig.Vault.Resolve($"skills/{missing.Name}/Skill.md")),
                $"{missing.Name} must be repaired");

        // Idempotent: everything exists now → a second run writes nothing.
        Assert.Equal(0, await _rig.Seeder.SeedDefaultsAsync());
    }

    [Fact]
    public async Task Seed_AgentsMd_IndependentlyOfSkills()
    {
        // Skills present, Agents.md missing → only Agents.md is seeded.
        await _rig.Seeder.SeedDefaultsAsync();
        File.Delete(_rig.Vault.Resolve("Agents.md"));
        await _rig.Vault.CommitPendingAsync("test: remove Agents.md");

        var seeded = await _rig.Seeder.SeedDefaultsAsync();

        Assert.Equal(1, seeded); // only Agents.md
        Assert.True(File.Exists(_rig.Vault.Resolve("Agents.md")));
        Assert.True(_rig.Seeder.HasAnySkill()); // skills untouched
    }

    [Fact]
    public async Task NestedSkillMd_DoesNotBlockSeeding()
    {
        // NIT-2: HasAnySkill is TOP-LEVEL only (the discovery contract level). A stray
        // nested skills/a/b/Skill.md is undiscoverable — it must not wedge seeding
        // either (otherwise the vault would never receive the v1 contracts).
        await _rig.Vault.WriteRecordAsync("skills/stray/nested/Skill.md", """
            ---
            name: nested
            purpose: stray
            implementedBy: todo.create
            ---
            """, "skills: stray nesting");

        Assert.False(_rig.Seeder.HasAnySkill());

        var seeded = await _rig.Seeder.SeedDefaultsAsync();
        Assert.Equal(13, seeded); // 12 skills + Agents.md — the stray nesting is irrelevant
        Assert.True(_rig.Seeder.HasAnySkill());
    }

    [Fact]
    public async Task SeededSkills_AreDiscoverableAndFilterable()
    {
        await _rig.Seeder.SeedDefaultsAsync();

        var skills = await _rig.Discovery.DiscoverAsync();
        Assert.Equal(12, skills.Count);

        var mails = await _rig.Discovery.ForTaskTypeAsync("Mails");
        // The v1 defaults carry the [*] wildcard (Wave 7a: + jira.create_issue); the
        // three Wave-6 contracts are task-type scoped (WorkLogSubmission / ToBeDocumented).
        Assert.Equal(9, mails.Count);

        var noAction = await _rig.Discovery.FindAsync(SkillRecord.NoActionName);
        Assert.NotNull(noAction);
        Assert.Equal(SkillRecord.NoActionImplementedBy, noAction!.ImplementedBy);
    }
}
