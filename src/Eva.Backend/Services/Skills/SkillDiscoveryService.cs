using Eva.Backend.Services.Storage.Vault;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Skills;

/// <summary>
/// Skill discovery (§6.10: "the proposer scans at proposal time; the executor resolves
/// at run time. Adding a skill = adding a folder"). Scans <c>skills/*/Skill.md</c> in
/// the vault, parses each contract with <see cref="SkillFiles"/> and caches the parsed
/// records — invalidation is CONTENT-Hash-based (<see cref="RecordHashing"/>): an
/// external edit (the vault is user-accessible) changes the hash and the record is
/// re-parsed on the next discovery; a deleted skill folder drops out of the cache.
///
/// Tolerant by contract: an unparseable/hostile Skill.md is skipped with a warning and
/// never sinks the pass (the 10B-m3 lesson — the same discipline as the cache rebuild).
/// The cache-mirror of this data is the SQLite <c>skills</c> table, written by
/// <c>VaultCacheBuilder</c> from the SAME parser (one format, one source of truth).
/// </summary>
public sealed class SkillDiscoveryService
{
    private readonly VaultStore _vault;
    private readonly ILogger<SkillDiscoveryService> _logger;

    /// <summary>path → (content hash, record). The hash is the invalidation key.</summary>
    private readonly Dictionary<string, (string Hash, SkillRecord Record)> _cache = new(StringComparer.Ordinal);

    private readonly Lock _cacheLock = new();

    public SkillDiscoveryService(VaultStore vault, ILogger<SkillDiscoveryService>? logger = null)
    {
        _vault = vault;
        _logger = logger ?? NullLogger<SkillDiscoveryService>.Instance;
    }

    /// <summary>
    /// All valid skills in the vault (deterministic: sorted by folder name, ordinal).
    /// Skipped (corrupt/mismatched) files are logged, never returned.
    /// </summary>
    public async Task<IReadOnlyList<SkillRecord>> DiscoverAsync(CancellationToken ct = default)
    {
        var skills = new List<SkillRecord>();
        var skillsRoot = Path.Combine(_vault.RootPath, "skills");
        if (!Directory.Exists(skillsRoot))
            return skills;

        foreach (var skillDir in Directory.EnumerateDirectories(skillsRoot).OrderBy(d => d, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var folderName = Path.GetFileName(skillDir);
            var skillFile = Path.Combine(skillDir, "Skill.md");
            if (!File.Exists(skillFile))
                continue;

            // Size gate BEFORE the read (§8, review 10C-MINOR-1): oversized contracts
            // are skipped with a warning, never fully materialized on every scan.
            long size;
            try { size = new FileInfo(skillFile).Length; }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "skills: '{Folder}/Skill.md' stat failed — skill skipped", folderName);
                continue;
            }
            if (size > SkillFiles.MaxFileBytes)
            {
                _logger.LogWarning(
                    "skills: '{Folder}/Skill.md' is {Size} bytes (> {Max} bytes) — skill skipped",
                    folderName, size, SkillFiles.MaxFileBytes);
                continue;
            }

            string text;
            try { text = await File.ReadAllTextAsync(skillFile, ct); }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "skills: '{Folder}/Skill.md' unreadable — skill skipped", folderName);
                continue;
            }

            var relative = ToVaultRelative(skillFile);
            var record = await CachedParseAsync(relative, folderName, text, ct);
            if (record is null)
                continue; // skipped + logged inside

            skills.Add(record);
        }

        PruneCache(skills);
        return skills;
    }

    /// <summary>
    /// The skills that may be proposed for <paramref name="taskType"/>: <c>taskTypes</c>
    /// carrying the wildcard <c>[*]</c> plus the skills naming the type (§6.10).
    /// </summary>
    public async Task<IReadOnlyList<SkillRecord>> ForTaskTypeAsync(string taskType, CancellationToken ct = default)
    {
        var all = await DiscoverAsync(ct);
        return all.Where(s => s.AppliesTo(taskType)).ToList();
    }

    /// <summary>
    /// One skill by name (executor resolution / proposal validation; null when absent
    /// or unparseable).
    /// </summary>
    public async Task<SkillRecord?> FindAsync(string name, CancellationToken ct = default)
    {
        var all = await DiscoverAsync(ct);
        return all.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.Ordinal));
    }

    /// <summary>Hash-cache invalidation: re-parse only when the file content changed.</summary>
    private async Task<SkillRecord?> CachedParseAsync(
        string relativePath, string folderName, string text, CancellationToken ct)
    {
        var hash = RecordHashing.Compute(text);
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(relativePath, out var cached) && cached.Hash == hash)
                return cached.Record;
        }

        var record = SkillFiles.Parse(text, folderName, relativePath, _logger);
        if (record is null)
        {
            // Corrupt/hostile contract — skip it, never sink the pass. Drop any stale
            // cache entry so a previously valid record does not linger.
            lock (_cacheLock)
            {
                _cache.Remove(relativePath);
            }
            _logger.LogWarning(
                "skills: '{Path}' is unparseable or its frontmatter name does not match the folder — skill skipped",
                relativePath);
            return null;
        }

        // The record carries its content hash (review 10C-NIT-1): the cache hit returns
        // the SAME instance (reference stability observable), the miss a fresh one —
        // either way Hash is set and equality is meaningful.
        record = record with { Hash = hash };
        lock (_cacheLock)
        {
            _cache[relativePath] = (hash, record);
        }
        return record;
    }

    /// <summary>Drops cache entries whose files disappeared (folder deleted/renamed).</summary>
    private void PruneCache(IReadOnlyList<SkillRecord> discovered)
    {
        var live = new HashSet<string>(discovered.Select(s => s.Path), StringComparer.Ordinal);
        lock (_cacheLock)
        {
            foreach (var key in _cache.Keys.ToList())
            {
                if (!live.Contains(key))
                    _cache.Remove(key);
            }
        }
    }

    private string ToVaultRelative(string fullPath) =>
        Path.GetRelativePath(_vault.RootPath, fullPath).Replace(Path.DirectorySeparatorChar, '/');
}
