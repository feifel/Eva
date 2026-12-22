using System.Text.Json;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Worklog;

namespace Eva.Tests;

/// <summary>
/// Durable worklog storage (§6.7): daily JSONL files (one object per line, snake_case,
/// ISO-8601), append semantics, in-place line rewrites for extends/edits, BATCHED git
/// commits (never per tick) and the rule "a cache failure never invalidates the vault".
/// </summary>
public sealed class WorklogVaultServiceTests : IDisposable
{
    private readonly WorklogTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private WorklogEntryRecord Entry(string id, DateTimeOffset? startedAt = null, string? project = "Eva") => new()
    {
        Id = id,
        StartedAt = startedAt ?? _rig.Now,
        Project = project,
        Task = "pipeline",
        Activity = "coding",
        Source = "stage0",
        WindowTitle = "Rider",
        ProcessName = "rider",
        Confidence = 1.0,
    };

    [Fact]
    public async Task AppendEntry_WritesDailyJsonlFile_SnakeCaseIso8601()
    {
        await _rig.VaultService.AppendEntryAsync(Entry("w1"));

        var path = _rig.WorklogFileFor(_rig.Now);
        Assert.True(File.Exists(path), $"expected daily file {Path.GetFileName(path)}");

        var line = Assert.Single(await File.ReadAllLinesAsync(path));
        using var doc = JsonDocument.Parse(line); // valid JSON per line
        var root = doc.RootElement;
        Assert.Equal("w1", root.GetProperty("id").GetString());
        Assert.Equal("stage0", root.GetProperty("source").GetString());
        Assert.Equal("Rider", root.GetProperty("window_title").GetString()); // snake_case
        Assert.Equal("rider", root.GetProperty("process_name").GetString());
        Assert.Equal(1.0, root.GetProperty("confidence").GetDouble());
        // ISO-8601 timestamp (round-trips exactly).
        Assert.Equal(_rig.Now, DateTimeOffset.Parse(root.GetProperty("started_at").GetString()!));
        // Null fields are omitted (compact lines).
        Assert.False(root.TryGetProperty("ended_at", out _));
        Assert.False(root.TryGetProperty("notes", out _));
    }

    [Fact]
    public async Task AppendEntries_AppendOneLineEach_UnderTheRightDailyFile()
    {
        var day1 = new DateTimeOffset(2026, 12, 20, 23, 59, 0, TimeSpan.Zero);
        var day2 = new DateTimeOffset(2026, 12, 21, 0, 1, 0, TimeSpan.Zero);

        await _rig.VaultService.AppendEntryAsync(Entry("w1", day1));
        await _rig.VaultService.AppendEntryAsync(Entry("w2", day1));
        await _rig.VaultService.AppendEntryAsync(Entry("w3", day2));

        var file1 = _rig.WorklogFileFor(day1);
        var file2 = _rig.WorklogFileFor(day2);
        Assert.Equal(2, (await File.ReadAllLinesAsync(file1)).Length);
        Assert.Single(await File.ReadAllLinesAsync(file2));
        Assert.Contains("w1", await File.ReadAllTextAsync(file1));
        Assert.Contains("w3", await File.ReadAllTextAsync(file2));
    }

    [Fact]
    public async Task Writes_AreBatched_NoCommitPerTick()
    {
        // Pin the clock away from midnight so the daily-file path can't shift mid-test.
        _rig.Now = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
        var baseline = await _rig.Vault.Git.CommitCountAsync();

        // Ten ticks' worth of appends + extends — the vault must stay uncommitted.
        for (var i = 0; i < 10; i++)
        {
            _rig.Now = _rig.Now.AddSeconds(60);
            if (i == 0)
                await _rig.VaultService.AppendEntryAsync(Entry("w1"));
            else
            {
                var entry = Entry("w1");
                entry.EndedAt = _rig.Now;
                await _rig.VaultService.UpdateEntryAsync(entry);
            }
        }

        Assert.Equal(baseline, await _rig.Vault.Git.CommitCountAsync());
        // …but the durable file IS on disk after every write (crash-safe).
        Assert.True(File.Exists(_rig.WorklogFileFor(_rig.Now)));
    }

    [Fact]
    public async Task SyncAsync_CommitsPendingChanges_ReturnsCommitId()
    {
        var baseline = await _rig.Vault.Git.CommitCountAsync();
        await _rig.VaultService.AppendEntryAsync(Entry("w1"));

        var commit = await _rig.VaultService.SyncAsync();

        Assert.NotNull(commit);
        Assert.Equal(baseline + 1, await _rig.Vault.Git.CommitCountAsync());
        Assert.Contains("w1", await File.ReadAllTextAsync(_rig.WorklogFileFor(_rig.Now)));

        // A second sync with a clean tree commits nothing (idempotent).
        Assert.Null(await _rig.VaultService.SyncAsync());
        Assert.Equal(baseline + 1, await _rig.Vault.Git.CommitCountAsync());
    }

    [Fact]
    public async Task UpdateEntry_RewritesTheLineInPlace_NoDuplicates()
    {
        await _rig.VaultService.AppendEntryAsync(Entry("w1"));

        var entry = Entry("w1");
        entry.EndedAt = _rig.Now.AddSeconds(120);
        entry.Project = "Eva-renamed";
        await _rig.VaultService.UpdateEntryAsync(entry);

        var lines = await File.ReadAllLinesAsync(_rig.WorklogFileFor(_rig.Now));
        Assert.Single(lines);
        using var doc = JsonDocument.Parse(lines[0]);
        Assert.Equal("Eva-renamed", doc.RootElement.GetProperty("project").GetString());
        Assert.NotNull(doc.RootElement.GetProperty("ended_at").GetString());
    }

    [Fact]
    public async Task UpdateEntry_UnknownId_AppendsSelfHealing()
    {
        // The record was removed externally — the next rewrite re-establishes it
        // instead of silently dropping the change (the vault stays complete).
        await _rig.VaultService.UpdateEntryAsync(Entry("ghost"));

        var lines = await File.ReadAllLinesAsync(_rig.WorklogFileFor(_rig.Now));
        Assert.Single(lines);
        Assert.Contains("ghost", lines[0]);
    }

    [Fact]
    public async Task Segments_WriteToTheirOwnDailyFile()
    {
        var segment = new WorklogSegmentRecord
        {
            Id = "s1",
            Kind = "work",
            StartedAt = _rig.Now,
            Trigger = "toggle",
        };
        await _rig.VaultService.AppendSegmentAsync(segment);

        var path = _rig.SegmentFileFor(_rig.Now);
        Assert.True(File.Exists(path));
        var line = Assert.Single(await File.ReadAllLinesAsync(path));
        using var doc = JsonDocument.Parse(line);
        Assert.Equal("work", doc.RootElement.GetProperty("kind").GetString());
        Assert.Equal("toggle", doc.RootElement.GetProperty("trigger").GetString());

        // Segment files are NOT mixed into the entry file (and vice versa).
        Assert.False(File.Exists(_rig.WorklogFileFor(_rig.Now)));
    }

    [Fact]
    public async Task CacheFailure_DoesNotInvalidateTheVault()
    {
        // A repository whose cache DB has no schema (simulating a broken/locked cache)
        // must not sink the durable write: the JSONL file is on disk afterwards.
        using var brokenCache = new EvaCache(Path.Combine(_rig.Root, "broken.db")); // never initialized
        var brokenRepo = new Eva.Backend.Services.Storage.WorklogRepository(brokenCache);
        var brokenVault = new WorklogVaultService(_rig.Vault, brokenRepo);

        await brokenVault.AppendEntryAsync(Entry("w1")); // must not throw

        Assert.True(File.Exists(_rig.WorklogFileFor(_rig.Now)));
        Assert.Contains("w1", await File.ReadAllTextAsync(_rig.WorklogFileFor(_rig.Now)));
    }

    [Fact]
    public async Task VaultRecords_RoundTripThroughCacheRebuild()
    {
        // §6.7: the cache is rebuildable from the vault — entries AND segments survive
        // a full wipe+rebuild (segments prove the segments-*.jsonl import path).
        await _rig.VaultService.AppendEntryAsync(Entry("w1"));
        await _rig.VaultService.AppendSegmentAsync(new WorklogSegmentRecord
        {
            Id = "s1", Kind = "break", StartedAt = _rig.Now, Trigger = "toggle",
        });

        var rebuild = new Eva.Backend.Services.Storage.Vault.VaultCacheBuilder(_rig.Cache, _rig.Vault);
        var result = await rebuild.RebuildFromVaultAsync();

        Assert.Equal(1, result.WorklogEntries);
        var entries = await _rig.Repository.QueryAsync(null, null, null, null);
        Assert.Single(entries);
        Assert.Equal("w1", entries[0].Id);

        var segments = await _rig.Repository.GetSegmentsAsync(null, null);
        var segment = Assert.Single(segments);
        Assert.Equal("s1", segment.Id);
        Assert.Equal("break", segment.Kind);
        Assert.Equal("toggle", segment.Trigger);
    }

    // -- external-change conflict handling (review m7, §6.7) -----------------------------------

    [Fact]
    public async Task UpdateEntry_ExternalChangeBetweenReadAndWrite_Retries_ExternalChangeSurvives()
    {
        await _rig.VaultService.AppendEntryAsync(Entry("w1"));

        // One-shot external writer: after the service reads the daily file, an
        // externally-written line lands (rig seam — fires after the read, before the
        // durable write). The write's expectedHash no longer matches → Conflict → the
        // cycle re-reads (picking the external line up) and re-writes on top of it —
        // the external change is never silently clobbered.
        var armed = true;
        _rig.BeforeDurableWrite = (path, _) =>
        {
            if (!armed) return Task.CompletedTask;
            armed = false;
            File.AppendAllText(path,
                "{\"id\":\"external\",\"started_at\":\"2026-12-21T10:00:00+00:00\",\"source\":\"manual\"}\n");
            return Task.CompletedTask;
        };

        var entry = Entry("w1");
        entry.EndedAt = _rig.Now.AddSeconds(120);
        entry.Project = "Eva-renamed";
        await _rig.VaultService.UpdateEntryAsync(entry);

        var lines = await File.ReadAllLinesAsync(_rig.WorklogFileFor(_rig.Now));
        Assert.Equal(2, lines.Length); // external line + updated w1 — no clobber
        using var w1 = JsonDocument.Parse(lines.Single(l => l.Contains("\"w1\"")));
        Assert.Equal("Eva-renamed", w1.RootElement.GetProperty("project").GetString());
        Assert.NotNull(w1.RootElement.GetProperty("ended_at").GetString());
        Assert.Contains(lines, l => l.Contains("\"external\""));
    }

    [Fact]
    public async Task UpdateEntry_PersistentExternalConflict_Throws_ExternalChangeNeverClobbered()
    {
        await _rig.VaultService.AppendEntryAsync(Entry("w1"));

        // Hostile external writer: every rewrite is followed by another external
        // change → every attempt conflicts → the bounded retries exhaust and the
        // operation SURFACES instead of silently overwriting (review m7).
        _rig.BeforeDurableWrite = (path, _) =>
        {
            File.AppendAllText(path, $"{{\"external\":\"{Guid.NewGuid():N}\"}}\n");
            return Task.CompletedTask;
        };

        var entry = Entry("w1");
        entry.Project = "Eva-renamed";
        await Assert.ThrowsAsync<VaultException>(
            () => _rig.VaultService.UpdateEntryAsync(entry));

        // The external lines survive …
        var lines = await File.ReadAllLinesAsync(_rig.WorklogFileFor(_rig.Now));
        Assert.Equal(1 + WorklogVaultService.MaxConflictRetries, lines.Length);
        // …and the failed operation left w1's original line intact (the edit never landed).
        using var w1 = JsonDocument.Parse(lines.Single(l => l.Contains("\"w1\"")));
        Assert.Equal("Eva", w1.RootElement.GetProperty("project").GetString());
    }
}
