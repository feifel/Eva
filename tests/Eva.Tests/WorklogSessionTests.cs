using Eva.Backend.Api;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Worklog;

namespace Eva.Tests;

/// <summary>
/// Recording-toggle semantics (§5.4) and entry dedupe (§6.1) at the session layer:
/// ON opens a work segment (first time after OFF), OFF closes the open worklog entry
/// AND the open work segment and starts a break. Transitions are idempotent per kind
/// (a retry after a partial failure converges).
///
/// Also covers the user review/edit path (<see cref="WorklogSessionService.EditEntryAsync"/>
/// — the PATCH surface, §6.7 user-owned partition): its whole read-validate-write
/// cycle runs under the session gate (review M1), which the barrier tests below pin
/// down for both tick/PATCH interleavings; plus the durable-write-failure ordering
/// (review m6) and the cache-miss vault fallback (review m9).
/// </summary>
public sealed class WorklogSessionTests : IDisposable
{
    private readonly WorklogTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    // -- toggle sequences ---------------------------------------------------------------

    [Fact]
    public async Task ToggleOn_OpensWorkSegment_TriggerToggle()
    {
        _rig.State.SetScreenRecording(true);
        await _rig.Session.OnRecordingToggledAsync(true);

        var segment = Assert.Single(_rig.Segments());
        Assert.Equal("work", segment.Kind);
        Assert.Equal("toggle", segment.Trigger);
        Assert.Null(segment.EndedAt);
        Assert.Equal(_rig.Now.ToString("O"), segment.StartedAt);
        Assert.Equal(segment.Id, _rig.Session.OpenSegment!.Id);
    }

    [Fact]
    public async Task ToggleOff_ClosesOpenEntry_AndOpensBreak()
    {
        // Seed: recording ON with one open entry (as a tick would have produced).
        _rig.State.SetScreenRecording(true);
        await _rig.Session.OnRecordingToggledAsync(true);
        _rig.Now = _rig.Now.AddMinutes(5);
        await _rig.Session.ObserveAsync(new WorklogObservation(
            "Rider", "rider", "stage0", "Eva", "pipeline", "coding", 1.0));
        var entryId = _rig.Session.OpenEntry!.Id;

        // OFF at +10 min.
        _rig.Now = _rig.Now.AddMinutes(10);
        _rig.State.SetScreenRecording(false);
        await _rig.Session.OnRecordingToggledAsync(false);

        // The open entry is closed with ended_at = the OFF moment.
        var entries = _rig.Entries();
        var entry = Assert.Single(entries);
        Assert.Equal(entryId, entry.Id);
        Assert.Equal(_rig.Now.ToString("O"), entry.EndedAt);
        Assert.Null(_rig.Session.OpenEntry);

        // The work segment is closed; a break segment is open.
        var segments = _rig.Segments();
        Assert.Equal(2, segments.Count);
        var work = segments.Single(s => s.Kind == "work");
        var breakSegment = segments.Single(s => s.Kind == "break");
        Assert.Equal(_rig.Now.ToString("O"), work.EndedAt);
        Assert.Null(breakSegment.EndedAt);
        Assert.Equal("toggle", breakSegment.Trigger);
        Assert.Equal(breakSegment.Id, _rig.Session.OpenSegment!.Id);
    }

    [Fact]
    public async Task ToggleOffThenOn_ClosesBreak_AndReopensWork()
    {
        _rig.State.SetScreenRecording(true);
        await _rig.Session.OnRecordingToggledAsync(true);
        _rig.Now = _rig.Now.AddMinutes(3);
        await _rig.Session.OnRecordingToggledAsync(false);
        var breakId = _rig.Session.OpenSegment!.Id;

        _rig.Now = _rig.Now.AddMinutes(20); // a 20-minute break
        await _rig.Session.OnRecordingToggledAsync(true);

        var segments = _rig.Segments();
        Assert.Equal(3, segments.Count);
        var breakSegment = segments.Single(s => s.Id == breakId);
        Assert.Equal(_rig.Now.ToString("O"), breakSegment.EndedAt); // break closed at ON
        var work = segments.Where(s => s.Kind == "work" && s.EndedAt is null).ToArray();
        Assert.Single(work); // exactly one open work segment
        Assert.Equal(breakSegment.EndedAt, work[0].StartedAt); // contiguous timeline
    }

    [Fact]
    public async Task ToggleOn_Twice_IsIdempotent_OneWorkSegment()
    {
        await _rig.Session.OnRecordingToggledAsync(true);
        _rig.Now = _rig.Now.AddMinutes(5);
        await _rig.Session.OnRecordingToggledAsync(true); // retry/duplicate

        var segment = Assert.Single(_rig.Segments());
        Assert.Equal("work", segment.Kind);
        Assert.Null(segment.EndedAt); // still open, never closed by the duplicate ON
    }

    [Fact]
    public async Task ToggleOff_Twice_IsIdempotent_OneBreakSegment()
    {
        await _rig.Session.OnRecordingToggledAsync(true);
        await _rig.Session.OnRecordingToggledAsync(false);
        _rig.Now = _rig.Now.AddMinutes(5);
        await _rig.Session.OnRecordingToggledAsync(false); // retry/duplicate

        var segments = _rig.Segments();
        Assert.Equal(2, segments.Count);
        Assert.Single(segments, s => s.Kind == "break");
        Assert.Single(segments, s => s.Kind == "work" && s.EndedAt is not null);
    }

    [Fact]
    public async Task Toggle_PublishesRecordingStateEvent()
    {
        var channel = _rig.Hub.Subscribe();
        try
        {
            await _rig.Session.OnRecordingToggledAsync(true);

            Assert.True(channel.Reader.TryRead(out var frame));
            Assert.Contains("\"type\":\"recording-state\"", frame);
            Assert.Contains("\"screenRecording\":true", frame);
        }
        finally
        {
            _rig.Hub.Unsubscribe(channel);
        }
    }

    // -- dedupe (§6.1) -------------------------------------------------------------------

    [Fact]
    public async Task Observe_SameContext_ExtendsOpenEntry_NoNewEntry()
    {
        await _rig.Session.ObserveAsync(new WorklogObservation(
            "Rider", "rider", "stage0", "Eva", "pipeline", "coding", 1.0));
        var id = _rig.Session.OpenEntry!.Id;

        _rig.Now = _rig.Now.AddSeconds(60);
        await _rig.Session.ObserveAsync(new WorklogObservation(
            "Rider", "rider", "stage0", "Eva", "pipeline", "coding", 1.0));

        var entries = _rig.Entries();
        var entry = Assert.Single(entries); // NO new entry — extended in place
        Assert.Equal(id, entry.Id);
        Assert.Equal(_rig.Now.ToString("O"), entry.EndedAt); // span extended to the tick
    }

    [Fact]
    public async Task Observe_ContextChange_ClosesOpenEntry_OpensNewOne()
    {
        _rig.Now = _rig.Now.AddMinutes(-10);
        await _rig.Session.ObserveAsync(new WorklogObservation(
            "Rider", "rider", "stage0", "Eva", "pipeline", "coding", 1.0));
        var firstId = _rig.Session.OpenEntry!.Id;

        _rig.Now = _rig.Now.AddMinutes(10);
        await _rig.Session.ObserveAsync(new WorklogObservation(
            "Firefox — docs", "firefox", "stage1", null, null, "browsing", 0.7));

        var entries = _rig.Entries();
        Assert.Equal(2, entries.Count);

        var first = entries.Single(e => e.Id == firstId);
        Assert.Equal(_rig.Now.ToString("O"), first.EndedAt); // closed at the change moment
        Assert.Equal("stage0", first.Source);
        Assert.Equal("Eva", first.Project);

        var second = entries.Single(e => e.Id != firstId);
        Assert.Null(second.EndedAt); // newly open
        Assert.Equal("stage1", second.Source);
        Assert.Equal(0.7, second.Confidence);
        Assert.Equal("Firefox — docs", second.WindowTitle);
    }

    [Fact]
    public async Task Observe_PublishesWorklogUpdatedEvents()
    {
        var channel = _rig.Hub.Subscribe();
        try
        {
            await _rig.Session.ObserveAsync(new WorklogObservation(
                "Rider", "rider", "stage0", "Eva", "pipeline", "coding", 1.0));
            _rig.Now = _rig.Now.AddSeconds(60);
            await _rig.Session.ObserveAsync(new WorklogObservation(
                "Rider", "rider", "stage0", "Eva", "pipeline", "coding", 1.0));

            Assert.True(channel.Reader.TryRead(out var created));
            Assert.Contains("\"worklog-updated\"", created);
            Assert.Contains("\"created\"", created);
            Assert.True(channel.Reader.TryRead(out var extended));
            Assert.Contains("\"extended\"", extended);
        }
        finally
        {
            _rig.Hub.Unsubscribe(channel);
        }
    }

    // -- user review/edit (PATCH → EditEntryAsync; §6.7 user-owned partition; review M1) ----

    [Fact]
    public async Task EditEntry_UserFieldsChange_EvaFieldsPreserved_VaultRewritten()
    {
        // Seed: one open entry (stage1, model confidence, window context).
        await _rig.Session.ObserveAsync(new WorklogObservation(
            "Rider", "rider", "stage1", "wrong-project", "wrong-task", "coding", 0.42));
        var id = _rig.Session.OpenEntry!.Id;
        var before = Assert.Single(_rig.Entries());

        var updated = await _rig.Session.EditEntryAsync(id, new WorklogEntryPatchDto(
            Project: "Eva", Task: "Phase 4", Activity: "writing", Notes: "user corrected this"));

        Assert.NotNull(updated);
        // User-owned fields changed…
        Assert.Equal("Eva", updated!.Project);
        Assert.Equal("Phase 4", updated.Task);
        Assert.Equal("writing", updated.Activity);
        Assert.Equal("user corrected this", updated.Notes);
        // …Eva-owned fields untouched.
        Assert.Equal(id, updated.Id);
        Assert.Equal(before.StartedAt, updated.StartedAt);
        Assert.Equal("stage1", updated.Source);
        Assert.Equal(0.42, updated.Confidence);
        Assert.Equal("Rider", updated.WindowTitle);
        Assert.Equal("rider", updated.ProcessName);

        // The vault JSONL record was rewritten (durable source of truth).
        var lines = await File.ReadAllLinesAsync(_rig.WorklogFileFor(_rig.Now));
        Assert.Single(lines);
        using var doc = System.Text.Json.JsonDocument.Parse(lines[0]);
        Assert.Equal("Eva", doc.RootElement.GetProperty("project").GetString());
        Assert.Equal("stage1", doc.RootElement.GetProperty("source").GetString());
        Assert.Equal(0.42, doc.RootElement.GetProperty("confidence").GetDouble());

        // And the edit survives a cache rebuild from the vault.
        await new Eva.Backend.Services.Storage.Vault.VaultCacheBuilder(_rig.Cache, _rig.Vault)
            .RebuildFromVaultAsync();
        var rebuilt = Assert.Single(await _rig.Repository.QueryAsync(null, null, null, null));
        Assert.Equal("Eva", rebuilt.Project);
        Assert.Equal("Phase 4", rebuilt.Task);
    }

    [Fact]
    public async Task EditEntry_UnknownId_ReturnsNull()
    {
        Assert.Null(await _rig.Session.EditEntryAsync("nope", new WorklogEntryPatchDto(Project: "x")));
    }

    [Fact]
    public async Task EditEntry_InvalidActivity_Throws()
    {
        await _rig.Session.ObserveAsync(new WorklogObservation(
            "Rider", "rider", "stage0", "Eva", "t", "coding", 1.0));
        var id = _rig.Session.OpenEntry!.Id;

        await Assert.ThrowsAsync<ArgumentException>(
            () => _rig.Session.EditEntryAsync(id, new WorklogEntryPatchDto(Activity: "party-ing")));
    }

    [Fact]
    public async Task EditEntry_PublishesWorklogUpdatedEdited()
    {
        await _rig.Session.ObserveAsync(new WorklogObservation(
            "Rider", "rider", "stage0", "Eva", "t", "coding", 1.0));
        var id = _rig.Session.OpenEntry!.Id;

        var channel = _rig.Hub.Subscribe();
        try
        {
            await _rig.Session.EditEntryAsync(id, new WorklogEntryPatchDto(Notes: "n"));

            Assert.True(channel.Reader.TryRead(out var frame));
            Assert.Contains("worklog-updated", frame);
            Assert.Contains("edited", frame);
            Assert.Contains(id, frame);
        }
        finally
        {
            _rig.Hub.Unsubscribe(channel);
        }
    }

    [Fact]
    public async Task EditEntry_KeepsOpenEntryInSync_LaterExtendKeepsEdit()
    {
        await _rig.Session.ObserveAsync(new WorklogObservation(
            "Rider", "rider", "stage0", "Eva", "pipeline", "coding", 1.0));
        var id = _rig.Session.OpenEntry!.Id;

        await _rig.Session.EditEntryAsync(id, new WorklogEntryPatchDto(
            Project: "Eva-renamed", Activity: "writing"));

        // A later extension must NOT revert the user's edit.
        _rig.Now = _rig.Now.AddSeconds(60);
        await _rig.Session.ObserveAsync(new WorklogObservation(
            "Rider", "rider", "stage0", "Eva", "pipeline", "coding", 1.0));

        var entry = Assert.Single(_rig.Entries());
        Assert.Equal("Eva-renamed", entry.Project);
        Assert.Equal("writing", entry.Activity);
    }

    [Fact]
    public async Task EditEntry_OverLimitField_Throws_AtLimitPasses()
    {
        // Review m4: every span extension re-serializes + rewrites the whole daily
        // JSONL — a multi-MB user field would degrade the 60 s tick loop.
        await _rig.Session.ObserveAsync(new WorklogObservation(
            "Rider", "rider", "stage0", "Eva", "t", "coding", 1.0));
        var id = _rig.Session.OpenEntry!.Id;
        var huge = new string('x', WorklogEntryPatchDto.MaxFieldLength + 1);

        await Assert.ThrowsAsync<ArgumentException>(
            () => _rig.Session.EditEntryAsync(id, new WorklogEntryPatchDto(Project: huge)));
        await Assert.ThrowsAsync<ArgumentException>(
            () => _rig.Session.EditEntryAsync(id, new WorklogEntryPatchDto(Task: huge)));
        await Assert.ThrowsAsync<ArgumentException>(
            () => _rig.Session.EditEntryAsync(id, new WorklogEntryPatchDto(Notes: huge)));

        // Exactly at the limit is fine …
        var ok = await _rig.Session.EditEntryAsync(id, new WorklogEntryPatchDto(
            Notes: new string('y', WorklogEntryPatchDto.MaxFieldLength)));
        Assert.NotNull(ok);
        Assert.Equal(WorklogEntryPatchDto.MaxFieldLength, ok!.Notes!.Length);
    }

    [Fact]
    public async Task EditEntry_CacheRowMissing_VaultFallback_SelfHealsCache()
    {
        // Review m9: after a tolerated mirror failure (§6.7) the cache row can be gone
        // while the vault record lives on — PATCH must not 404.
        await _rig.Session.ObserveAsync(new WorklogObservation(
            "Rider", "rider", "stage0", "Eva", "t", "coding", 1.0));
        var id = _rig.Session.OpenEntry!.Id;

        await using (var conn = _rig.Cache.CreateConnection())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM worklog_entries WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync();
        }
        Assert.Null(await _rig.Repository.GetAsync(id));

        var updated = await _rig.Session.EditEntryAsync(id, new WorklogEntryPatchDto(Notes: "recovered"));

        Assert.NotNull(updated);
        Assert.Equal("recovered", updated!.Notes);
        Assert.Equal("Eva", updated.Project); // Eva-owned fields preserved through the fallback

        // …and the cache row self-healed (the fallback mirrors what it found).
        var healed = await _rig.Repository.GetAsync(id);
        Assert.NotNull(healed);
        Assert.Equal("recovered", healed!.Notes);
    }

    // -- durable-write failure ordering (review m6) ------------------------------------------

    [Fact]
    public async Task DurableWriteFailure_ToggleKeepsOpenEntry_ConvergesOnRetry()
    {
        await _rig.Session.ObserveAsync(new WorklogObservation(
            "Rider", "rider", "stage0", "Eva", "pipeline", "coding", 1.0));
        var openId = _rig.Session.OpenEntry!.Id;
        Assert.Null(Assert.Single(_rig.Entries()).EndedAt);

        // Simulate a vault-write failure on the daily-file rewrite (rig seam).
        _rig.BeforeDurableWrite = (_, _) => throw new IOException("simulated vault failure");

        // OFF → closing the open entry must fail …
        await Assert.ThrowsAsync<IOException>(() => _rig.Session.OnRecordingToggledAsync(false));

        // …and the in-memory entry stays OPEN (the old code nulled it BEFORE the
        // write — a throw left the vault record ended_at=null forever).
        Assert.NotNull(_rig.Session.OpenEntry);
        Assert.Equal(openId, _rig.Session.OpenEntry!.Id);
        Assert.Null(Assert.Single(_rig.Entries()).EndedAt); // vault still open — consistent

        // Clear the fault → the next toggle converges: the entry closes durably.
        _rig.BeforeDurableWrite = null;
        await _rig.Session.OnRecordingToggledAsync(false);

        Assert.Null(_rig.Session.OpenEntry);
        var closed = Assert.Single(_rig.Entries());
        Assert.NotNull(closed.EndedAt);
    }

    [Fact]
    public async Task DurableWriteFailure_ContextChange_KeepsOpenEntry_OpensAfterRetry()
    {
        await _rig.Session.ObserveAsync(new WorklogObservation(
            "Rider", "rider", "stage0", "Eva", "pipeline", "coding", 1.0));
        var openId = _rig.Session.OpenEntry!.Id;

        _rig.BeforeDurableWrite = (_, _) => throw new IOException("simulated vault failure");
        await Assert.ThrowsAsync<IOException>(() => _rig.Session.ObserveAsync(new WorklogObservation(
            "Firefox — docs", "firefox", "stage1", null, null, "browsing", 0.7)));

        // The close failed → the old entry is still open in memory …
        Assert.Equal(openId, _rig.Session.OpenEntry!.Id);
        // …and no half-opened new entry exists.
        Assert.Single(_rig.Entries());

        _rig.BeforeDurableWrite = null;
        await _rig.Session.ObserveAsync(new WorklogObservation(
            "Firefox — docs", "firefox", "stage1", null, null, "browsing", 0.7));

        var entries = _rig.Entries();
        Assert.Equal(2, entries.Count); // old closed durably, new open
        Assert.NotNull(entries.Single(e => e.Id == openId).EndedAt);
        Assert.NotEqual(openId, _rig.Session.OpenEntry!.Id);
    }

    [Fact]
    public async Task DurableWriteFailure_SegmentStateUnchanged_ConvergesOnRetry()
    {
        await _rig.Session.OnRecordingToggledAsync(true);
        var workSegId = _rig.Session.OpenSegment!.Id;

        _rig.BeforeDurableWrite = (_, _) => throw new IOException("simulated vault failure");
        await Assert.ThrowsAsync<IOException>(() => _rig.Session.OnRecordingToggledAsync(false));

        // The work segment stays open in memory; no break segment was created …
        Assert.NotNull(_rig.Session.OpenSegment);
        Assert.Equal(workSegId, _rig.Session.OpenSegment!.Id);
        Assert.DoesNotContain(_rig.Segments(), s => s.Kind == "break");

        _rig.BeforeDurableWrite = null;
        await _rig.Session.OnRecordingToggledAsync(false);

        // … and the retry converges: work closed, break open.
        var segments = _rig.Segments();
        Assert.Equal(2, segments.Count);
        Assert.NotNull(segments.Single(s => s.Id == workSegId).EndedAt);
        Assert.Null(segments.Single(s => s.Kind == "break").EndedAt);
        Assert.Equal("break", _rig.Session.OpenSegment!.Kind);
    }

    // -- review M1: PATCH vs tick race — barrier-interleaved, BOTH orderings ------------------

    /// <summary>The barrier's wait-handle (the write reached it) + release-handle (let it through).</summary>
    private sealed record WriteBarrier(Task Reached, TaskCompletionSource Release);

    /// <summary>
    /// Arms the rig's durable-write seam to block the NEXT rewrite on a TCS and reports
    /// when it is reached. The blocked write holds its session gate, so the other side
    /// of the race is deterministically parked on the gate — no sleeps, no luck.
    /// </summary>
    private WriteBarrier ArmWriteBarrier()
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = 0;
        _rig.BeforeDurableWrite = (_, _) =>
            Interlocked.Increment(ref armed) == 1
                ? BlockAsync(reached, release.Task)
                : Task.CompletedTask;
        return new WriteBarrier(reached.Task, release);
    }

    private static async Task BlockAsync(TaskCompletionSource reached, Task release)
    {
        reached.TrySetResult();
        await release;
    }

    [Fact]
    public async Task EditAndTick_Concurrent_PatchFirst_TheEditSurvivesTheTicksVaultWrite()
    {
        await _rig.Session.ObserveAsync(new WorklogObservation(
            "Rider", "rider", "stage0", "old-project", "pipeline", "coding", 1.0));
        var id = _rig.Session.OpenEntry!.Id;

        var barrier = ArmWriteBarrier();

        // PATCH starts: cache-read → validate → vault-write … and blocks there (the
        // barrier), holding the session gate for the whole cycle.
        var patch = _rig.Session.EditEntryAsync(id, new WorklogEntryPatchDto(Project: "edited"));
        await barrier.Reached; // PATCH is blocked on its durable write

        // A concurrent tick (same context → extend) must park on the session gate —
        // it can NOT interleave a stale vault write between the edit's read and write.
        var tick = _rig.Session.ObserveAsync(new WorklogObservation(
            "Rider", "rider", "stage0", "old-project", "pipeline", "coding", 1.0));
        Assert.False(tick.IsCompleted); // deterministic: the gate is held by the PATCH

        barrier.Release.SetResult();
        await patch;
        await tick;

        // The edit survived the tick's extension — in the cache AND the vault file.
        var row = (await _rig.Repository.QueryAsync(null, null, null, null)).Single(r => r.Id == id);
        Assert.Equal("edited", row.Project);
        Assert.NotNull(row.EndedAt); // the tick's extension landed after the edit

        var line = Assert.Single(await File.ReadAllLinesAsync(_rig.WorklogFileFor(_rig.Now)));
        using var doc = System.Text.Json.JsonDocument.Parse(line);
        Assert.Equal("edited", doc.RootElement.GetProperty("project").GetString());
        Assert.True(doc.RootElement.TryGetProperty("ended_at", out _));
    }

    [Fact]
    public async Task EditAndTick_Concurrent_TickFirst_TheEditApplies_AndEndedAtDoesNotRegress()
    {
        await _rig.Session.ObserveAsync(new WorklogObservation(
            "Rider", "rider", "stage0", "old-project", "pipeline", "coding", 1.0));
        var id = _rig.Session.OpenEntry!.Id;

        var barrier = ArmWriteBarrier();

        // The tick starts first: extend → durable write … blocks on the barrier
        // (holding the session gate). The OLD code let the PATCH read the cache
        // around that window and write the vault afterwards — regressing ended_at
        // to null (stale snapshot) and clobbering user edits.
        var tick = _rig.Session.ObserveAsync(new WorklogObservation(
            "Rider", "rider", "stage0", "old-project", "pipeline", "coding", 1.0));
        await barrier.Reached;

        var patch = _rig.Session.EditEntryAsync(id, new WorklogEntryPatchDto(Project: "edited"));
        Assert.False(patch.IsCompleted); // PATCH parks on the session gate

        barrier.Release.SetResult();
        await tick;
        await patch;

        // The edit applied AFTER the extension …
        var row = (await _rig.Repository.QueryAsync(null, null, null, null)).Single(r => r.Id == id);
        Assert.Equal("edited", row.Project);
        // …and the extended ended_at did NOT regress to null.
        Assert.NotNull(row.EndedAt);

        var line = Assert.Single(await File.ReadAllLinesAsync(_rig.WorklogFileFor(_rig.Now)));
        using var doc = System.Text.Json.JsonDocument.Parse(line);
        Assert.Equal("edited", doc.RootElement.GetProperty("project").GetString());
        Assert.True(doc.RootElement.TryGetProperty("ended_at", out _));
    }
}
