using System.Globalization;
using System.Text;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Todos;

/// <summary>
/// Durable todo persistence (§6.7/§6.8): ONE Markdown + YAML frontmatter file per todo
/// under <c>todos/</c> in the Git data vault — the vault is the source of truth, the
/// SQLite <c>todos</c>/<c>todo_actions</c> tables are the rebuildable cache.
///
/// File layout: <c>todos/&lt;yyyy-MM-dd&gt;-&lt;slug&gt;-&lt;shortid&gt;.md</c> (date = created
/// date, UTC). The full id lives in the frontmatter and is authoritative; the filename
/// is human-readable only. The slug is sanitized and collision-free (the id-suffix
/// candidate loop extends until the path is free).
///
/// Ordering and batching (binding):
/// <list type="bullet">
///   <item>Vault first, cache after: every change is written to the durable file
///     BEFORE the SQLite mirror; a cache failure never invalidates the vault (§6.7) —
///     it is logged and the cache rebuilds on the next reconciliation.</item>
///   <item>One Git commit per todo mutation is acceptable here (todos are user-paced,
///     not per-tick — §6.7 "Todos/Wiki: on save").</item>
///   <item>Every rewrite carries the file's read-time hash as <c>expectedHash</c>:
///     an external writer between read and rename surfaces as a bounded retry — never
///     a silent clobber (§6.7). Exhaustion throws instead of overwriting.</item>
///   <item>Atomic writes (temp file + rename) come from <see cref="VaultStore"/>.</item>
/// </list>
/// </summary>
public sealed class TodoVaultService
{
    /// <summary>Bounded re-read attempts when an external writer changed the file
    /// between our read and rename (§6.7 — same discipline as the worklog daily files).</summary>
    public const int MaxConflictRetries = 3;

    /// <summary>
    /// Upper bound of todo files the cache-miss fallback scans — keeps the scan
    /// bounded; a todo older/bigger than this AND lost from the cache 404s (the cache
    /// rebuild from the vault remains the recovery).
    /// </summary>
    public const int MaxVaultScanFiles = 2000;

    private const int MaxSlugLength = 48;

    private readonly VaultStore _vault;
    private readonly TodoRepository _repository;
    private readonly ILogger<TodoVaultService> _logger;

    /// <summary>
    /// Fault seam (null in production): fires after a todo file read and before the
    /// durable write of EVERY retry attempt, receiving the resolved file path —
    /// modifying the file simulates a concurrent external writer (conflict-retry path).
    /// </summary>
    private readonly Func<string, CancellationToken, Task>? _beforeDurableWrite;

    public TodoVaultService(
        VaultStore vault,
        TodoRepository repository,
        ILogger<TodoVaultService>? logger = null,
        Func<string, CancellationToken, Task>? beforeDurableWrite = null)
    {
        _vault = vault;
        _repository = repository;
        _logger = logger ?? NullLogger<TodoVaultService>.Instance;
        _beforeDurableWrite = beforeDurableWrite;
    }

    // -- file naming ---------------------------------------------------------------------

    /// <summary>
    /// Builds the collision-free vault path <c>todos/&lt;date&gt;-&lt;slug&gt;-&lt;suffix&gt;.md</c>.
    /// The suffix walks distinct id slices (8 hex chars, then 16, then the full id)
    /// until the path is free — two todos can never share a file.
    /// </summary>
    public string BuildRelativePath(string id, string title, DateTimeOffset createdAt)
    {
        var date = createdAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var slug = Slugify(title);

        var candidates = new[]
        {
            id.Length >= 8 ? id[..8] : id,
            id.Length >= 16 ? id[8..16] : id,
            id,
        };

        foreach (var suffix in candidates)
        {
            var candidate = $"todos/{date}-{slug}-{suffix}.md";
            if (!File.Exists(_vault.Resolve(candidate)))
                return candidate;
        }

        throw new VaultException(
            $"no free vault path for todo '{id}' (slug '{slug}', date {date}) — all id-suffix candidates are taken");
    }

    /// <summary>Sanitizes a title into a filename slug: lowercase ASCII alphanumerics,
    /// dashes as separators, trimmed, capped; empty → "todo".</summary>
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
        return slug.Length == 0 ? "todo" : slug;
    }

    // -- serialization -------------------------------------------------------------------

    /// <summary>
    /// Renders the durable file: YAML frontmatter (flat scalars; quoted values are
    /// escaped by <see cref="Frontmatter.Quote"/>) + Markdown body. The actions list
    /// is a JSON flow sequence (valid YAML, one physical line). Emission order is
    /// fixed so rewrites produce minimal, reviewable diffs.
    /// </summary>
    public static string Serialize(TodoRecord record)
    {
        var sb = new StringBuilder();
        sb.Append("---\n");
        sb.Append("id: ").Append(record.Id).Append('\n');
        sb.Append("title: ").Append(Frontmatter.Quote(record.Title)).Append('\n');
        sb.Append("status: ").Append(TodoVocabulary.ToWire(record.Status)).Append('\n');
        if (record.Due is not null)
            sb.Append("due: ").Append(record.Due).Append('\n');
        sb.Append("source: ").Append(TodoVocabulary.ToWire(record.Source)).Append('\n');
        if (record.Project is not null)
            sb.Append("project: ").Append(Frontmatter.Quote(record.Project)).Append('\n');
        sb.Append("created_at: ").Append(record.CreatedAt.ToString("O", CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("updated_at: ").Append(record.UpdatedAt.ToString("O", CultureInfo.InvariantCulture)).Append('\n');

        if (record.Attachment is { } attachment)
        {
            sb.Append("attachment_kind: ").Append(Frontmatter.Quote(attachment.Kind)).Append('\n');
            if (attachment.MimeType is not null)
                sb.Append("attachment_mime_type: ").Append(Frontmatter.Quote(attachment.MimeType)).Append('\n');
            sb.Append("attachment_size_bytes: ").Append(attachment.SizeBytes.ToString(CultureInfo.InvariantCulture)).Append('\n');
            if (attachment.Name is not null)
                sb.Append("attachment_name: ").Append(Frontmatter.Quote(attachment.Name)).Append('\n');
        }

        if (record.Actions.Count > 0)
            sb.Append("actions: ").Append(TodoFrontmatter.SerializeActions(record.Actions)).Append('\n');

        sb.Append("---\n");
        if (!string.IsNullOrWhiteSpace(record.Body))
            sb.Append('\n').Append(record.Body.Trim()).Append('\n');
        return sb.ToString();
    }

    /// <summary>
    /// Parses a durable todo file. Tolerant by contract (the vault may be edited
    /// externally): missing/unknown values fall back to safe defaults instead of
    /// sinking the record — <paramref name="fallbackId"/> (the filename stem) covers a
    /// missing frontmatter id, unknown status/source default to open/manual.
    /// </summary>
    public static TodoRecord Parse(string content, string fallbackId)
    {
        var (fields, body) = Frontmatter.Parse(content);

        var id = Frontmatter.Get(fields, "id") ?? fallbackId;
        var title = Frontmatter.Get(fields, "title") ?? fallbackId;

        TodoStatus status;
        try { status = TodoVocabulary.ParseStatus(Frontmatter.Get(fields, "status") ?? "open"); }
        catch (ArgumentException) { status = TodoStatus.Open; }

        TodoSource source;
        try { source = TodoVocabulary.ParseSource(Frontmatter.Get(fields, "source") ?? "manual"); }
        catch (ArgumentException) { source = TodoSource.Manual; }

        var createdAt = ParseTimestamp(Frontmatter.Get(fields, "created_at", "created"))
                        ?? ParseFilenameDate(fallbackId)
                        ?? DateTimeOffset.MinValue;
        var updatedAt = ParseTimestamp(Frontmatter.Get(fields, "updated_at", "updated")) ?? createdAt;

        TodoAttachment? attachment = null;
        var attachmentKind = Frontmatter.Get(fields, "attachment_kind");
        if (attachmentKind is not null)
        {
            attachment = new TodoAttachment(
                attachmentKind,
                Frontmatter.Get(fields, "attachment_mime_type"),
                long.TryParse(Frontmatter.Get(fields, "attachment_size_bytes"),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) ? size : 0,
                Frontmatter.Get(fields, "attachment_name"));
        }

        var actions = Frontmatter.Get(fields, "actions") is { } actionsJson
            ? TodoFrontmatter.ParseActions(actionsJson)
            : [];

        return new TodoRecord(
            id,
            title,
            string.IsNullOrWhiteSpace(body) ? null : body,
            status,
            Frontmatter.Get(fields, "due"),
            source,
            Frontmatter.Get(fields, "project"),
            createdAt,
            updatedAt,
            attachment,
            actions);
    }

    private static DateTimeOffset? ParseTimestamp(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : null;

    private static DateTimeOffset? ParseFilenameDate(string fallbackId)
    {
        // Todos are named <yyyy-MM-dd>-… — recover the created date from the stem.
        return fallbackId.Length >= 10 &&
               DateOnly.TryParseExact(fallbackId[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture,
                   DateTimeStyles.None, out var date)
            ? new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)
            : null;
    }

    // -- durable writes --------------------------------------------------------------------

    /// <summary>
    /// Creates the durable file (one commit — todos commit per mutation, §6.7) and
    /// mirrors the cache. Returns the vault-relative path.
    /// </summary>
    public async Task<string> CreateAsync(TodoRecord record, CancellationToken ct = default)
    {
        var relativePath = BuildRelativePath(record.Id, record.Title, record.CreatedAt);

        // Collision guard for the (near-impossible) case that an external writer took
        // the path between BuildRelativePath and the write — never overwrite a file we
        // do not own.
        if (File.Exists(_vault.Resolve(relativePath)))
            throw new VaultException($"vault path '{relativePath}' already exists — refusing to overwrite");

        await _vault.WriteRecordAsync(
            relativePath, Serialize(record), $"todos: create {record.Id}",
            expectedHash: null, commit: true, ct: ct);

        await MirrorAsync(record, relativePath, ct);
        return relativePath;
    }

    /// <summary>
    /// Read-modify-write of one todo file WITH external-change detection (§6.7): reads
    /// the file and its content hash, applies <paramref name="mutate"/>, then writes
    /// with <c>expectedHash</c>. An external writer between read and rename reports
    /// <see cref="VaultWriteStatus.Conflict"/> — the cycle re-runs (bounded by
    /// <see cref="MaxConflictRetries"/>); exhaustion throws rather than silently
    /// clobbering. The mutate callback therefore re-runs on every attempt against the
    /// FRESH record, so an external edit is picked up and preserved.
    /// </summary>
    public async Task<TodoRecord> UpdateAsync(
        string relativePath,
        Func<TodoRecord, TodoRecord> mutate,
        string commitMessage,
        CancellationToken ct = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            var full = _vault.Resolve(relativePath);
            if (!File.Exists(full))
                throw new VaultException(
                    $"todo file '{relativePath}' is missing — refusing to recreate a record that was removed externally");

            var text = await File.ReadAllTextAsync(full, ct);
            var expectedHash = RecordHashing.Compute(text);
            var record = Parse(text, Path.GetFileNameWithoutExtension(relativePath));
            var updated = mutate(record);

            if (_beforeDurableWrite is not null)
                await _beforeDurableWrite(full, ct);

            var result = await _vault.WriteRecordAsync(
                relativePath, Serialize(updated), commitMessage,
                expectedHash: expectedHash, commit: true, ct: ct);

            if (result.Status != VaultWriteStatus.Conflict)
            {
                await MirrorAsync(updated, relativePath, ct);
                return updated;
            }

            if (attempt >= MaxConflictRetries)
                throw new VaultException(
                    $"todo '{relativePath}' changed externally {attempt}x during rewrite — " +
                    "refusing to clobber the external change (retry the operation)");

            _logger.LogWarning(
                "todo file {Path} changed externally mid-rewrite — re-reading (attempt {Attempt}/{Max})",
                relativePath, attempt, MaxConflictRetries);
        }
    }

    /// <summary>
    /// Deletes the durable file (committed) and then the cache rows (children first).
    /// Vault-first ordering (§6.7): a vault failure leaves the cache row in place
    /// (consistent state); a cache failure never resurrects the record — it is logged
    /// and the next rebuild drops the stale row.
    /// </summary>
    /// <returns>True when the durable file was removed.</returns>
    public async Task<bool> DeleteAsync(string relativePath, string todoId, CancellationToken ct = default)
    {
        var deleted = await _vault.DeleteRecordAsync(
            relativePath, $"todos: delete {todoId}", ct);

        try
        {
            await _repository.DeleteAsync(todoId, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "cache delete failed for todo {Id} — vault stays authoritative, the stale row drops on rebuild",
                todoId);
        }

        return deleted;
    }

    // -- lookup ---------------------------------------------------------------------------------

    /// <summary>
    /// Resolves the vault-relative path of a todo: the cache row's <c>vault_path</c>
    /// when the durable file is there, otherwise the bounded vault scan (which
    /// self-heals the cache row). Null when the todo exists nowhere.
    /// </summary>
    public async Task<string?> FindPathAsync(string id, CancellationToken ct = default)
    {
        var row = await _repository.GetAsync(id, ct);
        if (row?.VaultPath is { Length: > 0 } path && File.Exists(_vault.Resolve(path)))
            return path;

        var found = await FindInVaultAsync(id, ct);
        return found?.RelativePath;
    }

    // -- cache-miss fallback ----------------------------------------------------------------

    /// <summary>
    /// Vault fallback for a cache miss (§6.7: the cache is rebuildable — a tolerated
    /// mirror failure must not make a real todo 404): scans <c>todos/</c> (bounded to
    /// <see cref="MaxVaultScanFiles"/> files) for the id and SELF-HEALS the cache row
    /// when found. Null when no scanned file holds the id.
    /// </summary>
    public async Task<(TodoRecord Record, string RelativePath)?> FindInVaultAsync(
        string id, CancellationToken ct = default)
    {
        var dir = Path.Combine(_vault.RootPath, "todos");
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
                continue; // an unreadable file — keep scanning
            }

            // Fast substring prefilter first, then a real parse so a coincidental
            // substring can never heal the wrong record.
            if (!text.Contains(needle, StringComparison.Ordinal))
                continue;

            var record = Parse(text, Path.GetFileNameWithoutExtension(file));
            if (!string.Equals(record.Id, id, StringComparison.Ordinal))
                continue;

            var relative = Path.GetRelativePath(_vault.RootPath, file)
                .Replace(Path.DirectorySeparatorChar, '/');
            _logger.LogInformation("todo {Id} found in the vault (cache miss) — cache row self-healed", id);
            await MirrorAsync(record, relative, ct);
            return (record, relative);
        }

        return null;
    }

    // -- helpers ----------------------------------------------------------------------------

    /// <summary>Cache mirror AFTER the durable write — failure never invalidates the vault (§6.7).</summary>
    private async Task MirrorAsync(TodoRecord record, string relativePath, CancellationToken ct)
    {
        try
        {
            await _repository.UpsertAsync(ToRow(record, relativePath), ct);
            await _repository.UpsertActionsAsync(
                record.Id,
                record.Actions.Select(a => ToActionRow(record.Id, a)).ToList(),
                ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "cache mirror failed for todo {Id} — vault stays authoritative, cache rebuilds on reconciliation",
                record.Id);
        }
    }

    private static TodoRow ToRow(TodoRecord record, string relativePath) => new(
        record.Id,
        record.Title,
        record.Body,
        TodoVocabulary.ToWire(record.Status),
        record.Due,
        record.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
        record.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
        TodoVocabulary.ToWire(record.Source),
        record.Project,
        relativePath,
        null, // attachment_path — reserved for future explicit file attachments
        record.Attachment?.Kind,
        record.Attachment?.MimeType,
        record.Attachment?.SizeBytes,
        record.Attachment?.Name,
        null); // wiki_path — Phase 6 (todo → wiki promotion)

    private static TodoActionRow ToActionRow(string todoId, TodoActionRecord action) => new(
        action.Id,
        todoId,
        action.HandlerId,
        action.Title,
        action.Body,
        action.Context,
        TodoVocabulary.ToWire(action.Status),
        action.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
        action.ExecutedAt?.ToString("O", CultureInfo.InvariantCulture),
        action.OutcomeText,
        action.Error,
        action.ConversationId);
}