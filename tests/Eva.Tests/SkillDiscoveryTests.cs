using Eva.Backend.Services.Skills;
using Eva.Backend.Services.Storage.Vault;

namespace Eva.Tests;

/// <summary>
/// Skill discovery (§6.10: "the proposer scans at proposal time"): taskTypes filtering
/// (named types + the <c>[*]</c> wildcard), the content-hash cache (an external edit
/// invalidates, a deleted folder drops out, an unchanged file is served from cache),
/// tolerance for corrupt contracts, and parity with the SQLite <c>skills</c> mirror the
/// cache rebuild writes from the SAME parser.
/// </summary>
public sealed class SkillDiscoveryTests : IDisposable
{
    private readonly RequestTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private VaultStore Vault => _rig.Vault;

    private async Task WriteSkillAsync(string name, string content)
    {
        await Vault.WriteRecordAsync($"skills/{name}/Skill.md", content, $"skills: write {name}");
    }

    private static string Skill(string name, string taskTypes, string implementedBy = "todo.create") => $"""
        ---
        name: {name}
        purpose: purpose of {name}
        whenToUse: when needed
        taskTypes: {taskTypes}
        implementedBy: {implementedBy}
        ---

        # Skill: {name}

        ## Input contract
        none

        ## Validation rules
        none

        ## Safety
        none
        """;

    // -- filtering ----------------------------------------------------------------------

    [Fact]
    public async Task ForTaskType_FiltersByNamedTypesAndWildcard()
    {
        await WriteSkillAsync("MailOnly", Skill("MailOnly", "[Mails]"));
        await WriteSkillAsync("Universal", Skill("Universal", "[*]"));
        await WriteSkillAsync("JiraOnly", Skill("JiraOnly", "[Jira]"));

        var mails = await _rig.Discovery.ForTaskTypeAsync("Mails");
        Assert.Equal(["MailOnly", "Universal"], mails.Select(s => s.Name)); // wildcard included

        var jira = await _rig.Discovery.ForTaskTypeAsync("Jira");
        Assert.Equal(["JiraOnly", "Universal"], jira.Select(s => s.Name));

        var unknown = await _rig.Discovery.ForTaskTypeAsync("Gitlab");
        Assert.Equal(["Universal"], unknown.Select(s => s.Name)); // only the wildcard applies
    }

    [Fact]
    public async Task Discover_SkipsCorruptContracts_NeverThrows()
    {
        await WriteSkillAsync("Good", Skill("Good", "[*]"));
        await WriteSkillAsync("NoHandler", """
            ---
            name: NoHandler
            purpose: no implementedBy — skipped
            ---
            """);
        await WriteSkillAsync("IdentityMismatch", """
            ---
            name: WrongName
            purpose: frontmatter name != folder — skipped
            implementedBy: todo.create
            ---
            """);

        var skills = await _rig.Discovery.DiscoverAsync();
        Assert.Equal(["Good"], skills.Select(s => s.Name)); // the two bad ones are skipped, logged
    }

    // -- content-hash cache --------------------------------------------------------------

    [Fact]
    public async Task Discovery_CachesByContentHash_ExternalEditInvalidates()
    {
        await WriteSkillAsync("Evolving", Skill("Evolving", "[Mails]", "todo.create"));

        var first = await _rig.Discovery.DiscoverAsync();
        Assert.Equal("purpose of Evolving", first[0].Purpose);

        // External edit (the vault is user-accessible) → new content hash → re-parsed.
        await WriteSkillAsync("Evolving", Skill("Evolving", "[Mails]", "text.copy").Replace("purpose of Evolving", "EVOLVED"));

        var second = await _rig.Discovery.DiscoverAsync();
        Assert.Equal("EVOLVED", second[0].Purpose);
        Assert.Equal("text.copy", second[0].ImplementedBy);
    }

    [Fact]
    public async Task Discovery_DeletedFolder_DropsOutOfCache()
    {
        await WriteSkillAsync("Doomed", Skill("Doomed", "[*]"));
        await WriteSkillAsync("Keeper", Skill("Keeper", "[*]"));
        Assert.Equal(2, (await _rig.Discovery.DiscoverAsync()).Count);

        // Externally delete one skill folder.
        Directory.Delete(Vault.Resolve("skills/Doomed"), recursive: true);

        var skills = await _rig.Discovery.DiscoverAsync();
        Assert.Equal(["Keeper"], skills.Select(s => s.Name));
    }

    [Fact]
    public async Task Discovery_UnchangedFile_ServedFromCache_HashStable()
    {
        await WriteSkillAsync("Stable", Skill("Stable", "[*]"));

        var a = (await _rig.Discovery.DiscoverAsync())[0];
        var b = (await _rig.Discovery.DiscoverAsync())[0];

        // NIT-1: the record CARRIES its content hash (not a vacuous null==null) and a
        // cache hit returns the identical instance — observable proof the unchanged
        // file was served from cache, not re-parsed.
        Assert.NotNull(a.Hash);
        Assert.Equal(a.Hash, b.Hash);
        Assert.Same(a, b);
    }

    [Fact]
    public async Task Discovery_OversizedSkillFile_IsSkipped_BeforeTheFullRead()
    {
        // MINOR-1 (§8 bounded I/O): a Skill.md over the byte bound is skipped with a
        // warning — it is never fully materialized on a scan. Valid siblings survive.
        var huge = "---\n" +
            "name: Huge\npurpose: x\nwhenToUse: y\ntaskTypes: [*]\nimplementedBy: todo.create\n---\n\n" +
            new string('z', SkillFiles.MaxFileBytes);
        await WriteSkillAsync("Huge", huge);
        await WriteSkillAsync("Small", Skill("Small", "[*]"));

        var skills = await _rig.Discovery.DiscoverAsync();

        Assert.DoesNotContain(skills, s => s.Name == "Huge");
        Assert.Contains(skills, s => s.Name == "Small");
    }

    // -- parity with the SQLite skills mirror ----------------------------------------------

    [Fact]
    public async Task CacheRebuild_SkillsMirror_MatchesDiscovery()
    {
        await WriteSkillAsync("Alpha", Skill("Alpha", "[Mails]", "todo.create"));
        await WriteSkillAsync("Beta", Skill("Beta", "[*]", "wiki.create_entry"));
        await WriteSkillAsync("Broken", """
            ---
            name: Broken
            purpose: no implementedBy
            ---
            """);

        var result = await new VaultCacheBuilder(_rig.Cache, _rig.Vault).RebuildFromVaultAsync();
        Assert.Equal(2, result.Skills); // Broken skipped (implementedBy NOT NULL)

        var discovered = await _rig.Discovery.DiscoverAsync();
        Assert.Equal(2, discovered.Count);

        // The mirror and discovery agree on the skill set (one parser, one source of truth).
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_rig.Root, "cache.db")}"))
        {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name, implemented_by FROM skills ORDER BY name;";
            using var reader = await cmd.ExecuteReaderAsync();
            var mirrored = new List<(string Name, string Impl)>();
            while (await reader.ReadAsync())
                mirrored.Add((reader.GetString(0), reader.GetString(1)));

            Assert.Equal(
                discovered.Select(s => (s.Name, s.ImplementedBy)).OrderBy(x => x.Name, StringComparer.Ordinal),
                mirrored);
        }
    }
}
