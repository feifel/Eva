using System.Text.Json;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Worklog;

/// <summary>
/// Durable worklog persistence (§6.7): entries append to <c>worklog/YYYY-MM-DD.jsonl</c>
/// (UTC date of the entry's start), segments to <c>worklog/segments-YYYY-MM-DD.jsonl</c>
/// — one JSON object per line, UTF-8, ISO-8601 timestamps.
///
/// Ordering and batching (binding):
/// <list type="bullet">
///   <item>Vault first, cache after: every change is written to the durable file BEFORE
///     the SQLite mirror; a cache failure never invalidates the vault (§6.7) — it is
///     logged and the cache rebuilds on the next reconciliation.</item>
///   <item>Commits are BATCHED, never per tick: writes use <c>commit: false</c>;
///     <see cref="SyncAsync"/> (explicit sync endpoint, daily rollover, graceful
///     shutdown, startup reconciliation) flushes whatever is pending.</item>
///   <item>Atomic writes (temp file + rename) and vault-wide serialization come from
///     <see cref="VaultStore"/>; a local gate serializes the read-modify-write cycles
///     of the daily files (extend/edit = rewrite the record's line in place). Every
///     rewrite carries the file's read-time hash as <c>expectedHash</c>, so an
///     external writer between read and rename surfaces as a bounded retry — never a
///     silent clobber (§6.7).</item>
/// </list>
/// </summary>
public sealed class WorklogVaultService
{
    /// <summary>
    /// Bounded re-read attempts when an external writer changed a daily file between
    /// our read and rename (review m7): a Conflict re-runs the read-modify-write cycle,
    /// exhaustion surfaces instead of silently clobbering the external change (§6.7).
    /// </summary>
    public const int MaxConflictRetries = 3;

    /// <summary>
    /// Upper bound of daily entry files the cache-miss fallback scans, newest day
    /// first (review m9) — keeps the scan bounded; an entry older than this AND lost
    /// from the cache 404s (the cache rebuild from the vault remains the recovery).
    /// </summary>
    public const int MaxVaultScanFiles = 365;

    private readonly VaultStore _vault;
    private readonly WorklogRepository _repository;
    private readonly ILogger<WorklogVaultService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<string, CancellationToken, Task>? _beforeDurableWrite;

    public WorklogVaultService(
        VaultStore vault,
        WorklogRepository repository,
        ILogger<WorklogVaultService>? logger = null,
        Func<string, CancellationToken, Task>? beforeDurableWrite = null)
    {
        _vault = vault;
        _repository = repository;
        _logger = logger ?? NullLogger<WorklogVaultService>.Instance;
        _beforeDurableWrite = beforeDurableWrite;
    }

    /// <summary>Daily entry file path (vault-relative, UTC date of the entry start).</summary>
    public static string EntryFilePath(DateTimeOffset startedAt) =>
        $"worklog/{startedAt.UtcDateTime:yyyy-MM-dd}.jsonl";

    /// <summary>Daily segment file path (vault-relative, UTC date of the segment start).</summary>
    public static string SegmentFilePath(DateTimeOffset startedAt) =>
        $"worklog/segments-{startedAt.UtcDateTime:yyyy-MM-dd}.jsonl";

    // -- entries ----------------------------------------------------------------------

    /// <summary>Appends a new entry line to its daily file, then mirrors it to the cache.
    /// <paramref name="commit"/> flags a BATCH BOUNDARY (shutdown, explicit sync): the
    /// normal path commits nothing (§6.7 — the daily rollover/sync/shutdown flush commits
    /// the tree), a boundary write commits immediately.</summary>
    public async Task AppendEntryAsync(
        WorklogEntryRecord entry, bool commit = false, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var serialized = JsonSerializer.Serialize(entry, WorklogJson.Options);
            await RewriteDailyFileAsync(entry.VaultRelativePath, lines => lines.Add(serialized), commit, ct);
            await MirrorEntryAsync(entry, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Rewrites an entry's line in place (span extension, close, user edit). When the
    /// id is missing from the file (external removal) the line is appended instead —
    /// self-healing, the vault stays the complete record set.
    /// </summary>
    public async Task UpdateEntryAsync(WorklogEntryRecord entry, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var serialized = JsonSerializer.Serialize(entry, WorklogJson.Options);
            await RewriteDailyFileAsync(entry.VaultRelativePath, lines =>
            {
                if (!ReplaceLineById(lines, entry.Id, serialized))
                {
                    _logger.LogWarning(
                        "worklog entry {Id} not found in the daily file — appending (self-heal)", entry.Id);
                    lines.Add(serialized);
                }
            }, commit: false, ct);
            await MirrorEntryAsync(entry, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    // -- segments ---------------------------------------------------------------------

    public async Task AppendSegmentAsync(WorklogSegmentRecord segment, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var serialized = JsonSerializer.Serialize(segment, WorklogJson.Options);
            await RewriteDailyFileAsync(segment.VaultRelativePath, lines => lines.Add(serialized), commit: false, ct);
            await MirrorSegmentAsync(segment, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpdateSegmentAsync(WorklogSegmentRecord segment, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var serialized = JsonSerializer.Serialize(segment, WorklogJson.Options);
            await RewriteDailyFileAsync(segment.VaultRelativePath, lines =>
            {
                if (!ReplaceLineById(lines, segment.Id, serialized))
                {
                    _logger.LogWarning(
                        "segment {Id} not found in the daily file — appending (self-heal)", segment.Id);
                    lines.Add(serialized);
                }
            }, commit: false, ct);
            await MirrorSegmentAsync(segment, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    // -- cache-miss fallback (review m9) ------------------------------------------------

    /// <summary>
    /// Vault fallback for a cache miss (§6.7: the cache is rebuildable — a tolerated
    /// mirror failure must not make a real entry 404): scans the daily entry files
    /// newest-day-first, bounded to <see cref="MaxVaultScanFiles"/> files, for the id
    /// and SELF-HEALS the cache row when found (best-effort — a mirror failure is
    /// logged, the vault stays authoritative). Null when no scanned file holds the id.
    /// </summary>
    public async Task<WorklogEntryRecord?> FindEntryInVaultAsync(string id, CancellationToken ct = default)
    {
        var dir = Path.Combine(_vault.RootPath, "worklog");
        if (!Directory.Exists(dir))
            return null;

        var needle = $"\"id\":\"{id}\"";
        // File names are date-stamped (worklog/YYYY-MM-DD.jsonl) — reverse ordinal
        // order scans the newest day first; the Take() bounds the scan.
        var files = Directory.EnumerateFiles(dir, "*.jsonl", SearchOption.TopDirectoryOnly)
            .Where(f => !Path.GetFileName(f).StartsWith("segments-", StringComparison.Ordinal))
            .OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal)
            .Take(MaxVaultScanFiles);

        foreach (var file in files)
        {
            string[] lines;
            try
            {
                lines = await File.ReadAllLinesAsync(file, ct);
            }
            catch (IOException)
            {
                continue; // an unreadable day — keep scanning
            }

            foreach (var line in lines)
            {
                // Fast substring prefilter first, then a real parse so a coincidental
                // substring can never heal the wrong record.
                if (!line.Contains(needle, StringComparison.Ordinal))
                    continue;
                var parsed = WorklogJson.ParseEntry(line);
                if (parsed is not null && string.Equals(parsed.Id, id, StringComparison.Ordinal))
                {
                    await MirrorEntryAsync(parsed, ct); // self-heal the cache row
                    return parsed;
                }
            }
        }

        return null;
    }

    // -- batched commits (§6.7) ---------------------------------------------------------

    /// <summary>
    /// Explicit batched vault commit — the <c>POST /api/worklog/sync</c> endpoint and
    /// the graceful-shutdown flush call this. Commits ALL pending durable changes
    /// (the worklog is the main producer, but conversations/todos share the tree);
    /// returns the new commit id, or null when the tree was already clean.
    /// </summary>
    public Task<string?> SyncAsync(CancellationToken ct = default) =>
        _vault.CommitPendingAsync("sync: commit pending durable changes", ct);

    // -- helpers -----------------------------------------------------------------------

    /// <summary>
    /// Read-modify-write of a daily file WITH external-change detection (review m7,
    /// §6.7): reads the lines and the file's current content hash, applies
    /// <paramref name="modify"/>, then writes with <c>expectedHash</c>. When an
    /// external writer touched the file between read and rename the write reports
    /// <see cref="VaultWriteStatus.Conflict"/> — the cycle re-runs (bounded by
    /// <see cref="MaxConflictRetries"/>); exhaustion throws rather than silently
    /// clobbering the external change.
    ///
    /// The optional <c>beforeDurableWrite</c> seam (null in production) fires after the
    /// read and before the write of EVERY attempt, receiving the resolved daily-file
    /// path: throwing simulates a vault-write failure (review m6), modifying the file
    /// simulates a concurrent external writer (review m7's conflict-retry path).
    /// </summary>
    private async Task RewriteDailyFileAsync(
        string relativePath, Action<List<string>> modify, bool commit, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var (lines, expectedHash) = await ReadLinesWithHashAsync(relativePath, ct);
            modify(lines);

            if (_beforeDurableWrite is not null)
                await _beforeDurableWrite(_vault.Resolve(relativePath), ct);

            var content = lines.Count == 0 ? string.Empty : string.Join('\n', lines) + "\n";
            // commit=false — the Git commit is deferred to a batch boundary (§6.7);
            // boundary writes (shutdown, explicit sync) commit immediately.
            var result = await _vault.WriteRecordAsync(
                relativePath, content, "worklog: pending changes",
                expectedHash: expectedHash, commit: commit, ct: ct);

            if (result.Status != VaultWriteStatus.Conflict)
                return; // Written / Unchanged — the durable file holds our record.

            if (attempt >= MaxConflictRetries)
                throw new VaultException(
                    $"worklog file '{relativePath}' changed externally {attempt}x during rewrite — " +
                    "refusing to clobber the external change (retry the operation)");

            _logger.LogWarning(
                "worklog file {Path} changed externally mid-rewrite — re-reading (attempt {Attempt}/{Max})",
                relativePath, attempt, MaxConflictRetries);
        }
    }

    /// <summary>
    /// Reads a daily file's non-empty lines PLUS the content hash of the whole file
    /// (null when absent) — the hash is what <see cref="RewriteDailyFileAsync"/> hands
    /// to <see cref="VaultStore.WriteRecordAsync"/> as the conflict check.
    /// </summary>
    private async Task<(List<string> Lines, string? Hash)> ReadLinesWithHashAsync(
        string relativePath, CancellationToken ct)
    {
        var full = _vault.Resolve(relativePath);
        if (!File.Exists(full))
            return ([], null);

        var text = await File.ReadAllTextAsync(full, ct);
        var lines = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!string.IsNullOrWhiteSpace(line))
                lines.Add(line);
        }
        return (lines, RecordHashing.Compute(text));
    }

    /// <summary>
    /// Replaces the first line whose JSON <c>id</c> matches. Fast substring prefilter,
    /// then a real parse so a coincidental substring can never clobber the wrong record.
    /// </summary>
    private static bool ReplaceLineById(List<string> lines, string id, string serialized)
    {
        var needle = $"\"id\":\"{id}\"";
        for (var i = 0; i < lines.Count; i++)
        {
            if (!lines[i].Contains(needle, StringComparison.Ordinal))
                continue;
            var parsed = WorklogJson.ParseEntry(lines[i]);
            if (parsed is null)
            {
                var segmentLine = WorklogJson.ParseSegment(lines[i]);
                if (segmentLine is null || !string.Equals(segmentLine.Id, id, StringComparison.Ordinal))
                    continue;
            }
            else if (!string.Equals(parsed.Id, id, StringComparison.Ordinal))
            {
                continue;
            }

            lines[i] = serialized;
            return true;
        }
        return false;
    }

    /// <summary>Cache mirror AFTER the durable write — failure never invalidates the vault (§6.7).</summary>
    private async Task MirrorEntryAsync(WorklogEntryRecord entry, CancellationToken ct)
    {
        try
        {
            await _repository.UpsertEntryAsync(entry.ToRow(), ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "cache mirror failed for worklog entry {Id} — vault stays authoritative, cache rebuilds on reconciliation",
                entry.Id);
        }
    }

    private async Task MirrorSegmentAsync(WorklogSegmentRecord segment, CancellationToken ct)
    {
        try
        {
            await _repository.UpsertSegmentAsync(new SegmentRow(
                segment.Id, segment.Kind, segment.StartedAt.ToString("O"),
                segment.EndedAt?.ToString("O"), segment.Trigger), ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "cache mirror failed for segment {Id} — vault stays authoritative, cache rebuilds on reconciliation",
                segment.Id);
        }
    }
}
