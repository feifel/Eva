using System.Globalization;
using System.Text;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Wiki;

/// <summary>
/// Durable wiki persistence (§5.5 tab 4 / §6.7 / §6.8): accepted entries are Markdown +
/// YAML frontmatter files under <c>wiki/</c> in the Git data vault — the vault is the
/// source of truth, the SQLite <c>wiki_entries</c> table (+ FTS) is the rebuildable
/// cache. Inbox proposals live under <c>wiki/inbox/</c> (written by the Phase-5
/// <c>wiki.create_entry</c> handler and the Phase-6 template-3 draft flow; approval
/// MOVES a proposal from inbox to accepted in ONE commit via
/// <see cref="VaultStore.MoveRecordAsync"/>).
///
/// File layout decision: <c>wiki/&lt;slug&gt;-&lt;shortid&gt;.md</c> (slug = sanitized
/// title AT CREATION TIME, shortid = id slices until the path is free). The id lives in
/// the frontmatter and is authoritative; the filename is human-readable only and is
/// NEVER renamed on later edits — ids and paths stay stable across edits. Unlike todos
/// there is no date segment: a knowledge entry is timeless, and the creation date is
/// already in the frontmatter.
///
/// Frontmatter shape (accepted entries — `status` is NEVER present; pending lives only
/// in inbox files):
/// <code>
/// id / title / tags / created_at / updated_at / source / context / [source_context]
/// </code>
///
/// Ordering and batching (binding, mirrors <c>TodoVaultService</c>):
/// <list type="bullet">
///   <item>Vault first, cache after — a cache failure never invalidates the vault
///     (§6.7); it is logged and the cache rebuilds on reconciliation.</item>
///   <item>One Git commit per user-driven mutation (wiki mutations are low-frequency —
///     §6.7 "Todos/Wiki: on save", same as template CRUD).</item>
///   <item>Every rewrite carries the file's read-time hash as <c>expectedHash</c>:
///     an external writer between read and rename surfaces as a bounded retry — never
///     a silent clobber (§6.7). Exhaustion throws.</item>
///   <item>Path-prefix verification on EVERY write: accepted files only under
///     <c>wiki/</c> (never <c>wiki/inbox/</c>); moves only out of <c>wiki/inbox/</c>.</item>
/// </list>
/// </summary>
public sealed class WikiVaultService
{
    /// <summary>Bounded re-read attempts when an external writer changed the file
    /// between our read and rename (§6.7 — same discipline as todos/worklog).</summary>
    public const int MaxConflictRetries = 3;

    /// <summary>Upper bound of accepted-entry files the cache-miss fallback scans.</summary>
    public const int MaxVaultScanFiles = 2000;

    /// <summary>The accepted-wiki directory — the ONLY location accepted files may be written to.</summary>
    public const string AcceptedDirectory = "wiki";

    /// <summary>The inbox directory — proposals only; accepted writes must never land here.</summary>
    public const string InboxDirectory = "wiki/inbox";

    private const int MaxSlugLength = 48;

    private readonly VaultStore _vault;
    private readonly WikiRepository _repository;
    private readonly ILogger<WikiVaultService> _logger;

    public WikiVaultService(
        VaultStore vault,
        WikiRepository repository,
        ILogger<WikiVaultService>? logger = null)
    {
        _vault = vault;
        _repository = repository;
        _logger = logger ?? NullLogger<WikiVaultService>.Instance;
    }

    /// <summary>The vault root (anchors vault-relative path resolution for callers).</summary>
    public string RootPath => _vault.RootPath;

    /// <summary>Resolves a vault-relative path to its absolute location (prefix-verified
    /// against vault escape — <see cref="VaultStore.Resolve"/>).</summary>
    public string Resolve(string relativePath) => _vault.Resolve(relativePath);

    /// <summary>Reads a durable record (null when the file is missing).</summary>
    public Task<string?> ReadRecordAsync(string relativePath, CancellationToken ct = default) =>
        _vault.ReadRecordAsync(relativePath, ct);

    // -- path safety (prefix verification, §9) ------------------------------------------------

    /// <summary>
    /// Verifies an ACCEPTED-file write path: must be inside <c>wiki/</c> and OUTSIDE
    /// <c>wiki/inbox/</c>. Every accepted write goes through this — a bug or hostile
    /// input can never drop an accepted entry into the inbox (or anywhere else).
    /// </summary>
    public static string EnsureAcceptedPath(string relativePath)
    {
        // Inbox exclusion ignores case: NTFS would map "wiki/Inbox/x" into the inbox.
        if (!IsPlainRelativePath(relativePath) ||
            !relativePath.StartsWith(AcceptedDirectory + "/", StringComparison.Ordinal) ||
            relativePath.StartsWith(InboxDirectory + "/", StringComparison.OrdinalIgnoreCase))
        {
            throw new VaultException(
                $"accepted wiki write path '{relativePath}' is outside '{AcceptedDirectory}/' or inside '{InboxDirectory}/' — refusing");
        }
        return relativePath;
    }

    /// <summary>Verifies an INBOX write/move path: must be inside <c>wiki/inbox/</c>.</summary>
    public static string EnsureInboxPath(string relativePath)
    {
        if (!IsPlainRelativePath(relativePath) ||
            !relativePath.StartsWith(InboxDirectory + "/", StringComparison.Ordinal))
        {
            throw new VaultException(
                $"inbox wiki path '{relativePath}' is outside '{InboxDirectory}/' — refusing");
        }
        return relativePath;
    }

    /// <summary>Forward-slash segments only: no traversal, backslashes (a separator on
    /// Windows), drive letters or NTFS stream names, and no trailing dot/space (Windows
    /// strips them, aliasing another name).</summary>
    private static bool IsPlainRelativePath(string relativePath) =>
        relativePath.IndexOfAny(['\\', ':']) < 0 &&
        relativePath.Split('/').All(s => s.Length > 0 && s[^1] is not ('.' or ' '));

    // -- file naming -----------------------------------------------------------------------------

    /// <summary>
    /// Builds the collision-free vault path <c>wiki/&lt;slug&gt;-&lt;suffix&gt;.md</c>
    /// (slug = sanitized title at creation time; suffix walks distinct id slices until
    /// the path is free — two entries can never share a file).
    /// </summary>
    public string BuildRelativePath(string id, string title)
    {
        // Path safety (§9, review M2): the id slice ends up in a vault path and an id
        // can originate from an externally edited inbox file — reject anything outside
        // [A-Za-z0-9_-] instead of building traversal-capable candidates.
        foreach (var ch in id)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch != '_' && ch != '-')
                throw new VaultException(
                    $"wiki entry id '{(id.Length <= 48 ? id : id[..48] + "…")}' is not path-safe " +
                    "(allowed: letters, digits, '_', '-')");
        }

        var slug = Slugify(title);

        var candidates = new[]
        {
            id.Length >= 8 ? id[..8] : id,
            id.Length >= 16 ? id[8..16] : id,
            id,
        };

        foreach (var suffix in candidates)
        {
            var candidate = $"{AcceptedDirectory}/{slug}-{suffix}.md";
            if (!File.Exists(_vault.Resolve(candidate)))
                return candidate;
        }

        throw new VaultException(
            $"no free vault path for wiki entry '{id}' (slug '{slug}') — all id-suffix candidates are taken");
    }

    /// <summary>Sanitizes a title into a filename slug (lowercase ASCII alphanumerics,
    /// dashes as separators, capped; empty → "wiki").</summary>
    public static string Slugify(string title)
    {
        var sb = new StringBuilder(title.Length);
        var pendingDash = false;
        foreach (var ch in title)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                pendingDash = false;
            }
            else if (!pendingDash && sb.Length > 0)
            {
                sb.Append('-');
                pendingDash = true;
            }
        }

        var slug = sb.ToString().Trim('-');
        if (slug.Length > MaxSlugLength)
            slug = slug[..MaxSlugLength].Trim('-');
        return slug.Length == 0 ? "wiki" : slug;
    }

    // -- serialization ---------------------------------------------------------------------------

    /// <summary>
    /// Renders the durable accepted-entry file: YAML frontmatter (flat scalars; the
    /// tags list is a YAML flow sequence, quoted values escaped by
    /// <see cref="Frontmatter.Quote"/>) + Markdown body. Emission order is fixed so
    /// rewrites produce minimal, reviewable diffs. `status` is NEVER emitted — pending
    /// lives only in inbox files (§6.7).
    /// </summary>
    public static string Serialize(WikiEntry entry)
    {
        var sb = new StringBuilder();
        sb.Append("---\n");
        sb.Append("id: ").Append(entry.Id).Append('\n');
        sb.Append("title: ").Append(Frontmatter.Quote(entry.Title)).Append('\n');
        sb.Append("tags: ").Append(WikiVocabulary.ToFrontmatter(entry.Tags)).Append('\n');
        sb.Append("created_at: ").Append(entry.CreatedAt.ToString("O", CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("updated_at: ").Append(entry.UpdatedAt.ToString("O", CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("source: ").Append(WikiVocabulary.ToWire(entry.Source)).Append('\n');
        sb.Append("context: ").Append(entry.Context ? "true" : "false").Append('\n');
        if (!string.IsNullOrWhiteSpace(entry.SourceContext))
            sb.Append("source_context: ").Append(Frontmatter.Quote(entry.SourceContext)).Append('\n');
        sb.Append("---\n");
        if (!string.IsNullOrWhiteSpace(entry.Body))
            sb.Append('\n').Append(entry.Body.Trim()).Append('\n');
        return sb.ToString();
    }

    /// <summary>
    /// Parses a durable accepted-entry file. Tolerant by contract (the vault may be
    /// edited externally): missing/unknown values fall back to safe defaults — a
    /// hand-edited file without frontmatter still loads (id/title fall back to the
    /// filename stem, unknown source → manual, unknown context → off).
    /// </summary>
    public static WikiEntry Parse(string content, string fallbackId)
    {
        var (fields, body) = Frontmatter.Parse(content);

        var id = Frontmatter.Get(fields, "id") ?? fallbackId;
        var title = Frontmatter.Get(fields, "title") ?? fallbackId;

        WikiSource source;
        try { source = WikiVocabulary.ParseSource(Frontmatter.Get(fields, "source")); }
        catch (ArgumentException) { source = WikiSource.Manual; }

        var createdAt = ParseTimestamp(Frontmatter.Get(fields, "created_at", "created"))
                        ?? DateTimeOffset.MinValue;
        var updatedAt = ParseTimestamp(Frontmatter.Get(fields, "updated_at", "updated")) ?? createdAt;

        return new WikiEntry(
            id,
            title,
            string.IsNullOrWhiteSpace(body) ? null : body,
            WikiVocabulary.ParseTags(Frontmatter.Get(fields, "tags")),
            source,
            IsTruthy(Frontmatter.Get(fields, "context")),
            createdAt,
            updatedAt,
            SourceContext: Frontmatter.Get(fields, "source_context"),
            Hash: null);
    }

    private static bool IsTruthy(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        (value.Trim() is "true" or "1" || bool.TryParse(value.Trim(), out var parsed) && parsed);

    private static DateTimeOffset? ParseTimestamp(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : null;

    // -- durable writes -----------------------------------------------------------------------------

    /// <summary>
    /// Creates the durable accepted file (one commit — wiki mutations commit per
    /// mutation, §6.7) and mirrors the cache. Returns the vault-relative path.
    /// </summary>
    public async Task<string> CreateAsync(WikiEntry entry, CancellationToken ct = default)
    {
        var relativePath = EnsureAcceptedPath(BuildRelativePath(entry.Id, entry.Title));

        // Collision guard for the (near-impossible) case that an external writer took
        // the path between BuildRelativePath and the write — never overwrite a file
        // we do not own.
        if (File.Exists(_vault.Resolve(relativePath)))
            throw new VaultException($"vault path '{relativePath}' already exists — refusing to overwrite");

        await _vault.WriteRecordAsync(
            relativePath, Serialize(entry), $"wiki: create {entry.Id}",
            expectedHash: null, commit: true, ct: ct);

        await MirrorAsync(entry, relativePath, ct);
        return relativePath;
    }

    /// <summary>
    /// Read-modify-write of one accepted file WITH external-change detection (§6.7):
    /// reads the file and its content hash, applies <paramref name="mutate"/>, then
    /// writes with <c>expectedHash</c>. An external writer between read and rename
    /// reports <see cref="VaultWriteStatus.Conflict"/> — the cycle re-runs (bounded by
    /// <see cref="MaxConflictRetries"/>); exhaustion throws rather than clobbering.
    /// The mutate callback re-runs on every attempt against the FRESH record.
    /// </summary>
    public async Task<WikiEntry> UpdateAsync(
        string relativePath,
        Func<WikiEntry, WikiEntry> mutate,
        string commitMessage,
        CancellationToken ct = default)
    {
        EnsureAcceptedPath(relativePath);

        for (var attempt = 1; ; attempt++)
        {
            var full = _vault.Resolve(relativePath);
            if (!File.Exists(full))
                throw new VaultException(
                    $"wiki file '{relativePath}' is missing — refusing to recreate a record that was removed externally");

            var text = await File.ReadAllTextAsync(full, ct);
            var expectedHash = RecordHashing.Compute(text);
            var entry = Parse(text, Path.GetFileNameWithoutExtension(relativePath));
            var updated = mutate(entry);

            var result = await _vault.WriteRecordAsync(
                relativePath, Serialize(updated), commitMessage,
                expectedHash: expectedHash, commit: true, ct: ct);

            if (result.Status != VaultWriteStatus.Conflict)
            {
                updated = updated with { Hash = result.CurrentHash };
                await MirrorAsync(updated, relativePath, ct);
                return updated;
            }

            if (attempt >= MaxConflictRetries)
                throw new VaultException(
                    $"wiki entry '{relativePath}' changed externally {attempt}x during rewrite — " +
                    "refusing to clobber the external change (retry the operation)");

            _logger.LogWarning(
                "wiki file {Path} changed externally mid-rewrite — re-reading (attempt {Attempt}/{Max})",
                relativePath, attempt, MaxConflictRetries);
        }
    }

    /// <summary>
    /// Moves an inbox proposal to the accepted wiki in ONE Git commit (§6.7: "approving
    /// … commits the move"): writes the accepted file, deletes the inbox file, single
    /// commit, then mirrors BOTH cache sides (entry upsert + inbox row removal).
    /// <paramref name="expectedInboxHash"/> detects an external inbox edit between the
    /// review read and the move (→ <see cref="VaultWriteStatus.Conflict"/>).
    /// </summary>
    public async Task<VaultWriteResult> MoveFromInboxAsync(
        string inboxPath,
        WikiEntry entry,
        string commitMessage,
        string? expectedInboxHash = null,
        CancellationToken ct = default)
    {
        EnsureInboxPath(inboxPath);
        EnsureAcceptedPath(BuildRelativePath(entry.Id, entry.Title));

        var targetPath = BuildRelativePath(entry.Id, entry.Title);
        var result = await _vault.MoveRecordAsync(
            inboxPath, targetPath, Serialize(entry), commitMessage, expectedInboxHash, ct);

        if (result.Status == VaultWriteStatus.Written)
        {
            entry = entry with { Hash = result.CurrentHash };
            try
            {
                await _repository.UpsertAsync(ToRow(entry, targetPath), ct);
                await _repository.DeleteInboxAsync(entry.Id, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "cache mirror failed after wiki move {Id} — vault stays authoritative, cache rebuilds on reconciliation",
                    entry.Id);
            }
        }

        return result with { Path = targetPath };
    }

    /// <summary>
    /// Deletes the durable accepted file (committed) and then the cache row.
    /// Vault-first ordering (§6.7): a vault failure leaves the cache row in place
    /// (consistent state); a cache failure never resurrects the record.
    /// </summary>
    /// <returns>True when the durable file was removed.</returns>
    public async Task<bool> DeleteAsync(string relativePath, string entryId, CancellationToken ct = default)
    {
        EnsureAcceptedPath(relativePath);

        var deleted = await _vault.DeleteRecordAsync(
            relativePath, $"wiki: delete {entryId}", ct);

        try
        {
            await _repository.DeleteAsync(entryId, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "cache delete failed for wiki entry {Id} — vault stays authoritative, the stale row drops on rebuild",
                entryId);
        }

        return deleted;
    }

    /// <summary>
    /// Writes an inbox proposal file (one commit) — prefix-verified to
    /// <c>wiki/inbox/</c>. Producer side of the template-3 draft flow and any future
    /// inbox writer; the cache mirror is the caller's job (WikiService owns the
    /// event/mirror discipline).
    /// </summary>
    public async Task WriteInboxRecordAsync(
        string relativePath, string content, string commitMessage, CancellationToken ct = default)
    {
        EnsureInboxPath(relativePath);
        await _vault.WriteRecordAsync(
            relativePath, content, commitMessage, expectedHash: null, commit: true, ct: ct);
    }

    /// <summary>
    /// Deletes an inbox proposal file (committed) — the DISCARD side of the review
    /// gate. Returns whether the durable file was removed.
    /// </summary>
    public async Task<bool> DeleteInboxFileAsync(string relativePath, string proposalId, CancellationToken ct = default)
    {
        EnsureInboxPath(relativePath);
        return await _vault.DeleteRecordAsync(relativePath, $"wiki: discard {proposalId}", ct);
    }

    /// <summary>Current durable-file content hash (the optimistic-concurrency token);
    /// null when the file is missing.</summary>
    public Task<string?> CurrentHashAsync(string relativePath, CancellationToken ct = default) =>
        _vault.CurrentHashAsync(relativePath, ct);

    // -- lookup ---------------------------------------------------------------------------------------

    /// <summary>
    /// Resolves the vault-relative path of an accepted entry: the cache row's
    /// <c>path</c> when the durable file is there, otherwise the bounded vault scan
    /// (which self-heals the cache row). Null when the entry exists nowhere.
    /// </summary>
    public async Task<string?> FindPathAsync(string id, CancellationToken ct = default)
    {
        var row = await _repository.GetAsync(id, ct);
        if (row?.VaultPath is { Length: > 0 } path && File.Exists(_vault.Resolve(path)))
            return path;

        var found = await FindInVaultAsync(id, ct);
        return found?.RelativePath;
    }

    /// <summary>Resolves the vault-relative path of an inbox proposal (cache-first,
    /// then the bounded inbox scan with self-heal). Null when it exists nowhere.</summary>
    public async Task<string?> FindInboxPathAsync(string id, CancellationToken ct = default)
    {
        var row = await _repository.GetInboxAsync(id, ct);
        if (row?.VaultPath is { Length: > 0 } path && File.Exists(_vault.Resolve(path)))
            return path;

        var found = await FindInboxInVaultAsync(id, ct);
        return found?.RelativePath;
    }

    // -- cache-miss fallback ----------------------------------------------------------------------------

    /// <summary>
    /// Vault fallback for an accepted-entry cache miss (§6.7): scans <c>wiki/</c>
    /// (bounded to <see cref="MaxVaultScanFiles"/> files, top level — the same scope
    /// VaultCacheBuilder imports) for the id and SELF-HEALS the cache row when found.
    /// </summary>
    public async Task<(WikiEntry Entry, string RelativePath)?> FindInVaultAsync(
        string id, CancellationToken ct = default)
    {
        var dir = Path.Combine(_vault.RootPath, AcceptedDirectory);
        if (!Directory.Exists(dir))
            return null;

        var needle = $"id: {id}";
        foreach (var file in Directory.EnumerateFiles(dir, "*.md", SearchOption.TopDirectoryOnly)
                     .Take(MaxVaultScanFiles))
        {
            string text;
            try
            {
                text = await File.ReadAllTextAsync(file, ct);
            }
            catch (IOException)
            {
                continue; // an unreadable file — keep scanning
            }

            // Fast substring prefilter first, then a real parse so a coincidental
            // substring can never heal the wrong record.
            if (!text.Contains(needle, StringComparison.Ordinal))
                continue;

            var entry = Parse(text, Path.GetFileNameWithoutExtension(file));
            if (!string.Equals(entry.Id, id, StringComparison.Ordinal))
                continue;

            var relative = ToVaultRelative(file);
            _logger.LogInformation("wiki entry {Id} found in the vault (cache miss) — cache row self-healed", id);
            await MirrorAsync(entry, relative, ct);
            return (entry, relative);
        }

        return null;
    }

    /// <summary>Vault fallback for an inbox-proposal cache miss (same discipline as
    /// <see cref="FindInVaultAsync"/>, scoped to <c>wiki/inbox/</c>).</summary>
    public async Task<(WikiInboxProposal Proposal, string RelativePath)?> FindInboxInVaultAsync(
        string id, CancellationToken ct = default)
    {
        var dir = Path.Combine(_vault.RootPath, InboxDirectory);
        if (!Directory.Exists(dir))
            return null;

        var needle = $"id: {id}";
        foreach (var file in Directory.EnumerateFiles(dir, "*.md", SearchOption.AllDirectories)
                     .Take(MaxVaultScanFiles))
        {
            string text;
            try
            {
                text = await File.ReadAllTextAsync(file, ct);
            }
            catch (IOException)
            {
                continue;
            }

            if (!text.Contains(needle, StringComparison.Ordinal))
                continue;

            var proposal = Services.Wiki.WikiInboxFile.Parse(text, Path.GetFileNameWithoutExtension(file));
            if (!string.Equals(proposal.Id, id, StringComparison.Ordinal))
                continue;

            var relative = ToVaultRelative(file);
            _logger.LogInformation("wiki inbox proposal {Id} found in the vault (cache miss) — cache row self-healed", id);
            try
            {
                await _repository.UpsertInboxAsync(ToInboxRow(proposal, relative), ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "inbox cache self-heal mirror failed for {Id}", id);
            }
            return (proposal, relative);
        }

        return null;
    }

    // -- helpers ------------------------------------------------------------------------------------------

    /// <summary>Cache mirror AFTER the durable write — failure never invalidates the vault (§6.7).</summary>
    private async Task MirrorAsync(WikiEntry entry, string relativePath, CancellationToken ct)
    {
        try
        {
            await _repository.UpsertAsync(ToRow(entry, relativePath), ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "cache mirror failed for wiki entry {Id} — vault stays authoritative, cache rebuilds on reconciliation",
                entry.Id);
        }
    }

    private WikiEntryRow ToRow(WikiEntry entry, string relativePath) => new(
        entry.Id,
        entry.Title,
        relativePath,
        WikiVocabulary.ToFrontmatter(entry.Tags),
        entry.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
        entry.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
        entry.Body,
        entry.Context,
        WikiVocabulary.ToWire(entry.Source),
        entry.SourceContext);

    private WikiInboxRow ToInboxRow(WikiInboxProposal proposal, string relativePath) => new(
        proposal.Id,
        proposal.Title,
        relativePath,
        proposal.Source,
        proposal.SourceContext,
        proposal.Confidence,
        proposal.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
        proposal.UpdatedAt.ToString("O", CultureInfo.InvariantCulture));

    private string ToVaultRelative(string fullPath) =>
        Path.GetRelativePath(_vault.RootPath, fullPath).Replace(Path.DirectorySeparatorChar, '/');
}
