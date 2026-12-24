using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Microsoft.Data.Sqlite;

namespace Eva.Tests;

/// <summary>
/// Cache rebuild from the vault for the request pipeline (§6.7 schema v7, §6.10):
/// <c>requests</c>/<c>request_actions</c>/<c>skills</c> rows are re-derived from the
/// data folders + action files + Skill.md contracts — with the POINTER LOCATION as the
/// authoritative status source — and the rebuild is idempotent (second run = identical
/// state). The service-mirrored rows are wiped and re-imported, proving the mirror is
/// fully reconstructable (§6.7: "the cache never sinks the vault").
/// </summary>
public sealed class RequestCacheRebuildTests : IDisposable
{
    private readonly RequestTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private string DbPath => Path.Combine(_rig.Root, "cache.db");

    private static ProposeActionInput Action(string skill = "NoAction", string? summary = null) =>
        new(skill, summary, null);

    [Fact]
    public async Task Rebuild_ImportsRequestsActionsSkills_WithPointerDerivedStatuses()
    {
        var service = _rig.Service;

        // Two skills FIRST (the executor resolves them at run time): one valid contract,
        // one without implementedBy (skipped — the column is NOT NULL per §6.7).
        await WriteSkillAsync("WikiCreateEntry", """
            ---
            name: WikiCreateEntry
            purpose: Create a wiki entry from a request
            whenToUse: when a request needs durable documentation
            taskTypes: Mails
            implementedBy: wiki.create_entry
            ---
            """);
        await WriteSkillAsync("BrokenSkill", """
            ---
            name: BrokenSkill
            purpose: no handler wired
            ---
            """);

        // R1 — full pipeline: requested → proposed → approved → EXECUTED for real
        // (WikiCreateEntry → wiki.create_entry handler) → completed (no pointer).
        var r1 = await service.CreateAsync(new CreateRequestInput("Mails", "Full pipeline", "body", "high", "ext-1", null));
        await service.ProposeAsync("Mails", r1.Id, [Action("WikiCreateEntry", "a"), Action("WikiCreateEntry", "b")]);
        await service.ApproveAsync("Mails", r1.Id, null);
        await _rig.Executor.ExecuteRequestAsync("Mails", r1.Id);

        // R2 — stays proposed (pointer in 02). Its metadata is then corrupted to
        // "completed": the rebuild MUST take the pointer location, not the file (§6.10).
        var r2 = await service.CreateAsync(new CreateRequestInput("JiraBlockers", "Stuck in review", null, null, null, null));
        await service.ProposeAsync("JiraBlockers", r2.Id, [Action("JiraComment", "post a comment")]);
        await CorruptStatusAsync(r2, "completed");

        // R3 — proposed then rejected (terminal, no pointer, data kept).
        var r3 = await service.CreateAsync(new CreateRequestInput("Mails", "Doomed", null, null, null, null));
        await service.ProposeAsync("Mails", r3.Id, [Action("NoAction", "nevermind")]);
        await service.RejectAsync("Mails", r3.Id);

        // R4 — fresh request (pointer in 01).
        var r4 = await service.CreateAsync(new CreateRequestInput("Mails", "Fresh", null, null, null, null));

        var result = await new VaultCacheBuilder(_rig.Cache, _rig.Vault).RebuildFromVaultAsync();

        // -- requests ------------------------------------------------------------------------------
        Assert.Equal(4, result.Requests);
        var rows = await QueryRequestsAsync();
        Assert.Equal(4, rows.Count);

        // Key (taskType, id): §6.10 sequences are per task type per day, so the same
        // id can exist under two task types — id alone is ambiguous (§6.7 composite key).
        var byKey = rows.ToDictionary(r => (r.TaskType, r.Id));
        Assert.Equal("completed", byKey[("Mails", r1.Id)].Status);   // terminal: metadata status
        Assert.Equal("proposed", byKey[("JiraBlockers", r2.Id)].Status); // POINTER wins over corrupted metadata
        Assert.Equal("rejected", byKey[("Mails", r3.Id)].Status);    // terminal: metadata status
        Assert.Equal("requested", byKey[("Mails", r4.Id)].Status);   // pointer in 01
        Assert.Equal("high", byKey[("Mails", r1.Id)].Priority);
        Assert.Equal("ext-1", byKey[("Mails", r1.Id)].ExternalId);
        Assert.StartsWith("requests/Mails/Data/", byKey[("Mails", r1.Id)].Path, StringComparison.Ordinal);
        Assert.Equal("JiraBlockers", byKey[("JiraBlockers", r2.Id)].TaskType);

        // -- request_actions -------------------------------------------------------------------------
        Assert.Equal(4, result.RequestActions); // r1: 2, r2: 1, r3: 1
        var r1Actions = await _rig.Repository.GetActionsAsync("Mails", r1.Id);
        Assert.Equal(2, r1Actions.Count);
        Assert.All(r1Actions, a => Assert.Equal("executed", a.Status));
        Assert.Contains(r1Actions, a => a.Outcome is not null); // the executor Result section
        var r2Actions = await _rig.Repository.GetActionsAsync("JiraBlockers", r2.Id);
        Assert.Single(r2Actions);
        Assert.Equal("proposed", r2Actions[0].Status);
        var r3Actions = await _rig.Repository.GetActionsAsync("Mails", r3.Id);
        Assert.Single(r3Actions);
        Assert.Equal("rejected", r3Actions[0].Status);

        // -- skills ------------------------------------------------------------------------------------
        Assert.Equal(1, result.Skills); // BrokenSkill is skipped (no implementedBy)
        using (var conn = OpenDb())
        {
            var skill = await ReadSkillAsync(conn, "WikiCreateEntry");
            Assert.NotNull(skill);
            Assert.Equal("skills/WikiCreateEntry/Skill.md", skill!.Path.Replace(Path.DirectorySeparatorChar, '/'));
            Assert.Equal("wiki.create_entry", skill.ImplementedBy);
            Assert.Equal("Create a wiki entry from a request", skill.Purpose);
            // taskTypes are stored in the canonical normalized form (10C: the cache
            // mirror rides the same SkillFiles parser as discovery — a bare scalar
            // `Mails` becomes the canonical list form `[Mails]`).
            Assert.Equal("[Mails]", skill.TaskTypes);
        }
    }

    [Fact]
    public async Task Rebuild_InvalidTaskTypeInMetadata_SkipsTheRecord_KeepsRebuilding()
    {
        // Review 10B-MINOR-3: a structurally valid metadata.json with an INVALID
        // taskType (hostile/externally edited path segment) must not abort the whole
        // cache rebuild — Parse returns null, the builder skips the record with a log
        // (like every other corrupt record) and the remaining records still import.
        var service = _rig.Service;

        var good = await service.CreateAsync(new CreateRequestInput("Mails", "Good record", null, null, null, null));
        var bad = await service.CreateAsync(new CreateRequestInput("Mails", "Bad taskType", null, null, null, null));

        var metadataPath = _rig.Vault.Resolve($"{bad.DataPath}/metadata.json");
        var original = await File.ReadAllTextAsync(metadataPath);

        // Direct parse tolerance: valid document + invalid taskType → null (never an
        // ArgumentException), the happy path still parses.
        Assert.Null(RequestMetadataFile.Parse(
            original.Replace("\"taskType\": \"Mails\"", "\"taskType\": \"../Evil\""),
            "Mails", bad.DataPath));
        Assert.NotNull(RequestMetadataFile.Parse(original, "Mails", bad.DataPath));
        // A missing taskType falls back to the folder-derived type (unchanged behavior).
        Assert.NotNull(RequestMetadataFile.Parse(
            original.Replace("\"taskType\": \"Mails\",", string.Empty), "Mails", bad.DataPath));

        // Corrupt the durable file the same way.
        await File.WriteAllTextAsync(metadataPath,
            original.Replace("\"taskType\": \"Mails\"", "\"taskType\": \"../Evil\""));

        // The rebuild SURVIVES the corrupt record: the good one still imports.
        var result = await new VaultCacheBuilder(_rig.Cache, _rig.Vault).RebuildFromVaultAsync();
        Assert.Equal(1, result.Requests);

        var rows = await QueryRequestsAsync();
        var row = Assert.Single(rows);
        Assert.Equal(good.Id, row.Id);
        Assert.Equal("Mails", row.TaskType);
    }

    [Fact]
    public async Task Rebuild_IsIdempotent_SecondRunMatchesTheFirst()
    {
        var service = _rig.Service;
        var r1 = await service.CreateAsync(new CreateRequestInput("Mails", "Idempotent", null, null, null, null));
        await service.ProposeAsync("Mails", r1.Id, [Action("SkillA", "a"), Action("SkillB", "b")]);
        await service.ApproveAsync("Mails", r1.Id, ["action-01"]);
        await WriteSkillAsync("TextCopy", """
            ---
            implementedBy: text.copy
            purpose: copy text to the clipboard
            ---
            """);

        await new VaultCacheBuilder(_rig.Cache, _rig.Vault).RebuildFromVaultAsync();
        var firstRequests = await QueryRequestsAsync();
        var firstActions = await _rig.Repository.GetActionsAsync("Mails", r1.Id);

        await new VaultCacheBuilder(_rig.Cache, _rig.Vault).RebuildFromVaultAsync();
        var secondRequests = await QueryRequestsAsync();
        var secondActions = await _rig.Repository.GetActionsAsync("Mails", r1.Id);

        Assert.Equal(SnapshotOf(firstRequests), SnapshotOf(secondRequests));
        Assert.Equal(SnapshotOf(firstActions), SnapshotOf(secondActions));

        // The subset approval survived the rebuild: action-01 approved, action-02
        // rejected (subset semantics — the unselected action flips in the same
        // transition, review MAJOR fix).
        Assert.Equal(
            ["approved", "rejected"],
            secondActions.Select(a => a.Status).OrderBy(s => s, StringComparer.Ordinal).ToArray());
    }

    // -- helpers ----------------------------------------------------------------------------------------------------

    private async Task CorruptStatusAsync(RequestRecord record, string fakeStatus)
    {
        var path = _rig.Vault.Resolve($"{record.DataPath}/metadata.json");
        var text = await File.ReadAllTextAsync(path);
        await File.WriteAllTextAsync(path, text.Replace("\"status\": \"proposed\"", $"\"status\": \"{fakeStatus}\""));
    }

    private async Task WriteSkillAsync(string name, string skillMd)
    {
        var dir = Path.Combine(_rig.Root, "skills", name);
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "Skill.md"), skillMd);
    }

    private SqliteConnection OpenDb()
    {
        var conn = new SqliteConnection($"Data Source={DbPath}");
        conn.Open();
        return conn;
    }

    private async Task<IReadOnlyList<RequestRow>> QueryRequestsAsync() =>
        await _rig.Repository.QueryAsync(taskType: null, status: null, sourceRef: null, offset: 0, limit: 200);

    private static string SnapshotOf(IReadOnlyList<RequestRow> rows) =>
        string.Join("\n", rows.Select(r =>
            $"{r.Id}|{r.TaskType}|{r.Path}|{r.ExternalId}|{r.Status}|{r.Priority}|{r.Subject}|{r.CreatedAt}|{r.UpdatedAt}"));

    private static string SnapshotOf(IReadOnlyList<RequestActionRow> rows) =>
        string.Join("\n", rows.Select(a =>
            $"{a.Id}|{a.RequestId}|{a.Skill}|{a.Status}|{a.Summary}|{a.ApprovedAt}|{a.ExecutedAt}|{a.Outcome}"));

    private static async Task<SkillRow?> ReadSkillAsync(SqliteConnection conn, string name)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT name, path, purpose, when_to_use, task_types, implemented_by
            FROM skills WHERE name = $name LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$name", name);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return null;
        return new SkillRow(
            reader.GetString(0), reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetString(5));
    }
}