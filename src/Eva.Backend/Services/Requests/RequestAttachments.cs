using System.Globalization;
using System.Text;
using Eva.Backend.Services.Storage.Vault;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// The result of writing one attachment (Phase 10E-b, §6.10 "Attachments"): the
/// vault-relative path of what landed (the file itself OR the skipped-placeholder
/// note), the reference a <c>request.md</c>/<c>action-NN.md</c> points at (relative
/// to the request's data folder — the folder stays self-contained), and whether the
/// write was SKIPPED (over the per-task-type size limit → placeholder instead of
/// the original bytes).
/// </summary>
public sealed record AttachmentWriteResult(
    string VaultPath,
    string Reference,
    string OriginalName,
    long SizeBytes,
    bool Skipped);

/// <summary>
/// The request attachment system (§6.10/SPECS2 §3.4.1, Phase 10E-b) — inbound files
/// written by the collector (graph adapter downloads), outbound files reserved for
/// the executor spoke (later). Binding rules implemented here:
///
/// <list type="bullet">
///   <item><b>Sanitized names, never overwrite:</b> original names are cleaned
///     (path separators/control chars/leading dots stripped, length-capped, Unicode
///     normalized) and collisions get <c>-1</c>/<c>-2</c>… suffixes — an existing
///     attachment is never replaced (§6.10: "never modified afterwards, never
///     deleted — part of the permanent audit trail").</item>
///   <item><b>Size limit per task type:</b> <c>settings.maxAttachmentMb</c> in the
///     type's config.json (default 25). Over the limit the file is NOT stored — a
///     small placeholder note (<c>&lt;name&gt;.skipped.txt</c>) records the original
///     name/size/reason instead, so the data folder stays self-contained and the
///     <c>request.md</c> reference still resolves (§15 risk 14: vault growth).</item>
///   <item><b>Relative references:</b> <see cref="AppendReferencesAsync"/> records
///     the written files under a <c>## Attachments</c> section of <c>request.md</c>
///     with paths relative to the data folder.</item>
///   <item><b>Path validation:</b> <see cref="ValidateAttachmentPath"/> is the
///     executor-side gate — every attachment path must resolve INSIDE the request's
///     own data folder (no absolute paths, no <c>..</c>, no traversal, no escape).
///     v1 has no attachment-consuming handler yet; the validator + its tests exist
///     so the executor (and any future consumer) enforces it from day one.</item>
///   <item><b>Commits:</b> writes are UNCOMMITTED (the caller batches ONE Git commit
///     per request — "requests: attachments for &lt;id&gt;", never per file); the
///     startup flush covers anything left behind.</item>
///   <item><b>Privacy:</b> attachments are vault data — committed to Git like every
///     vault record (§6.1's RAM-only rule stays scoped to screen captures and
///     microphone audio only). Attachment CONTENTS are never logged (only names and
///     sizes appear in logs/notes).</item>
/// </list>
///
/// Concurrency: attachment writes run OUTSIDE any open request-transaction gate
/// (the collector files them strictly AFTER <see cref="RequestPipelineService.CreateAsync"/>
/// returned — taking the store gate here would risk deadlock) and are serialized by
/// the collector's single-flight scan; the atomic temp+rename write and the vault's
/// own write lock make a partially-written file unobservable.
/// </summary>
public static class RequestAttachments
{
    /// <summary>The per-request subfolder (§6.10 data-folder layout).</summary>
    public const string FolderName = "attachments";

    /// <summary>Default per-task-type size limit (§6.10: "default: skip above 25 MB").</summary>
    public const int DefaultMaxAttachmentMb = 25;

    /// <summary>Sanity ceiling for a configured limit (a typo like 999999 must not
    /// silently authorize a gigabyte into the vault; out-of-range falls back to the
    /// default).</summary>
    public const int MaxAttachmentMbCeiling = 2048;

    /// <summary>Length cap of a sanitized attachment name (characters).</summary>
    public const int MaxSanitizedNameLength = 120;

    /// <summary>Placeholder-note extension for skipped (oversized) attachments.</summary>
    public const string SkippedExtension = ".skipped.txt";

    /// <summary>Upper bound of collision-suffix probes before giving up (a runaway
    /// loop guard — real collisions are single digits).</summary>
    private const int MaxCollisionSuffix = 999;

    /// <summary>Fallback base name when an original name sanitizes to nothing.</summary>
    private const string FallbackName = "attachment";

    // -- naming --------------------------------------------------------------------------------------------

    /// <summary>
    /// Sanitizes an original attachment name (§6.10): Unicode-normalized (canonical
    /// composition), path separators and Windows-invalid characters replaced with
    /// dashes (never path elements), control characters stripped, leading dots
    /// (hidden files) and surrounding whitespace/dots removed, any remaining ".."
    /// run collapsed (a traversal-looking substring can never survive), length-capped
    /// with the extension preserved where present. Never returns empty — an unnameable
    /// file becomes <c>attachment</c> (collisions still get their <c>-N</c> suffix).
    /// The result is safe as a single path segment on every platform.
    /// </summary>
    public static string SanitizeName(string? originalName)
    {
        var name = (originalName ?? string.Empty).Trim();
        if (name.Length == 0)
            return FallbackName;

        // Canonical composition: the same visual name becomes the same file.
        name = name.Normalize(NormalizationForm.FormC);

        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (char.IsControl(ch) || ch is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                sb.Append('-'); // separators/invalid chars — dash, never a path element
            else
                sb.Append(ch);
        }

        var text = sb.ToString().TrimStart('.').Trim().TrimEnd('.', ' ');

        // A traversal-looking substring can NEVER survive: collapse any remaining
        // ".." runs (a hostile "../../x" becomes "-.-x" after separator replacement
        // — the name stays an unambiguous single segment under every interpretation,
        // independent of how a consumer combines it).
        while (text.Contains("..", StringComparison.Ordinal))
            text = text.Replace("..", ".", StringComparison.Ordinal);

        if (text.Length == 0)
            return FallbackName;

        if (text.Length <= MaxSanitizedNameLength)
            return text;

        // Length cap — keep a plausible extension if there is one.
        var dot = text.LastIndexOf('.');
        var extension = dot > 0 && text.Length - dot - 1 <= 16 ? text[(dot + 1)..] : null;
        var baseName = (extension is null ? text : text[..dot]).TrimEnd('.', ' ');
        if (baseName.Length == 0)
            baseName = FallbackName;

        return extension is null
            ? text[..MaxSanitizedNameLength]
            : baseName[..Math.Min(baseName.Length, MaxSanitizedNameLength - extension.Length - 1)] + "." + extension;
    }

    /// <summary>
    /// Reads the per-task-type size limit from a config's <c>settings</c>
    /// (<c>maxAttachmentMb</c>; the durable shape is a STRING — TaskTypeConfig only
    /// keeps string values). Missing/blank/non-numeric/out-of-range → the 25 MB
    /// default (§6.10).
    /// </summary>
    public static int ParseMaxAttachmentMb(IReadOnlyDictionary<string, string>? settings)
    {
        if (settings is not null &&
            settings.TryGetValue("maxAttachmentMb", out var raw) &&
            int.TryParse(raw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var mb) &&
            mb is > 0 and <= MaxAttachmentMbCeiling)
            return mb;
        return DefaultMaxAttachmentMb;
    }

    /// <summary>
    /// Resolves a collision-free file name inside <paramref name="attachmentsDir"/>:
    /// the sanitized name itself when free, else <c>&lt;base&gt;-1&lt;ext&gt;</c>,
    /// <c>&lt;base&gt;-2&lt;ext&gt;</c>… — an existing attachment is NEVER overwritten
    /// (§6.10). Throws when even 999 suffixes are taken (runaway guard).
    /// </summary>
    private static string ResolveUniqueName(string attachmentsDir, string sanitizedName)
    {
        var dot = sanitizedName.LastIndexOf('.');
        var (baseName, extension) = dot > 0
            ? (sanitizedName[..dot], sanitizedName[dot..])
            : (sanitizedName, string.Empty);
        if (baseName.Length == 0)
            baseName = FallbackName;

        if (!File.Exists(Path.Combine(attachmentsDir, sanitizedName)))
            return sanitizedName;

        for (var i = 1; i <= MaxCollisionSuffix; i++)
        {
            var candidate = $"{baseName}-{i}{extension}";
            if (!File.Exists(Path.Combine(attachmentsDir, candidate)))
                return candidate;
        }

        throw new VaultException(
            $"too many attachments named '{sanitizedName}' (> {MaxCollisionSuffix}) — refusing to overwrite");
    }

    /// <summary>
    /// Resolves a collision-free PLACEHOLDER name: the sanitized name with
    /// <see cref="SkippedExtension"/> held LAST — "big.bin" → "big.bin.skipped.txt",
    /// then "big-1.bin.skipped.txt", "big-2.bin.skipped.txt"… (the -N suffix lands
    /// before the name's own extension, so every skipped file stays recognizably a
    /// placeholder; the generic <see cref="ResolveUniqueName"/> would suffix before
    /// ".txt" instead). Throws when even 999 suffixes are taken (runaway guard).
    /// </summary>
    private static string ResolveUniquePlaceholder(string attachmentsDir, string sanitizedName)
    {
        var dot = sanitizedName.LastIndexOf('.');
        var (stem, extension) = dot > 0
            ? (sanitizedName[..dot], sanitizedName[dot..])
            : (sanitizedName, string.Empty);
        if (stem.Length == 0)
            stem = FallbackName;

        for (var i = 0; i <= MaxCollisionSuffix; i++)
        {
            // "big.bin" → "big.bin.skipped.txt"; collisions suffix the STEM, the
            // name's own extension and the placeholder extension stay in place:
            // "big-1.bin.skipped.txt", "big-2.bin.skipped.txt"…
            var baseName = i == 0 ? sanitizedName : $"{stem}-{i}{extension}";
            var candidate = baseName + SkippedExtension;
            if (!File.Exists(Path.Combine(attachmentsDir, candidate)))
                return candidate;
        }

        throw new VaultException(
            $"too many attachments named '{sanitizedName}' (> {MaxCollisionSuffix}) — refusing to overwrite");
    }

    // -- writes (inbound = collector, outbound = executor spoke) ---------------------------------------------

    /// <summary>
    /// INBOUND write (the collector path, §6.10): stores one attachment in the
    /// request's <c>attachments/</c> folder — UNCOMMITTED (the caller batches ONE
    /// commit per request). Over the size limit the original is NOT stored; a small
    /// placeholder note (<c>&lt;name&gt;.skipped.txt</c>) records name/size/reason
    /// instead, so the folder stays self-contained and the reference resolves.
    /// </summary>
    public static Task<AttachmentWriteResult> WriteInboundAsync(
        VaultStore vault,
        string dataPath,
        string originalName,
        ReadOnlyMemory<byte> content,
        int maxAttachmentMb = DefaultMaxAttachmentMb,
        CancellationToken ct = default) =>
        WriteAsync(vault, dataPath, originalName, content, maxAttachmentMb, inbound: true, ct);

    /// <summary>
    /// OUTBOUND write (the executor spoke for later actions, e.g. an action that
    /// produces a file): the same mechanism as <see cref="WriteInboundAsync"/> —
    /// sanitized/collision-free name, size limit, placeholder note, uncommitted
    /// (batched commit). Kept as a separate entry point so the two directions never
    /// drift apart and the executor's call site stays honest about its intent.
    /// </summary>
    public static Task<AttachmentWriteResult> WriteOutboundAsync(
        VaultStore vault,
        string dataPath,
        string originalName,
        ReadOnlyMemory<byte> content,
        int maxAttachmentMb = DefaultMaxAttachmentMb,
        CancellationToken ct = default) =>
        WriteAsync(vault, dataPath, originalName, content, maxAttachmentMb, inbound: false, ct);

    private static async Task<AttachmentWriteResult> WriteAsync(
        VaultStore vault,
        string dataPath,
        string originalName,
        ReadOnlyMemory<byte> content,
        int maxAttachmentMb,
        bool inbound,
        CancellationToken ct)
    {
        if (!RequestVaultStore.IsCanonicalDataPath(dataPath))
            throw new VaultException(
                $"data path '{dataPath}' is not a canonical requests/<Type>/Data/… folder — " +
                "refusing to write an attachment");
        if (maxAttachmentMb <= 0 || maxAttachmentMb > MaxAttachmentMbCeiling)
            maxAttachmentMb = DefaultMaxAttachmentMb;

        var attachmentsRelative = $"{dataPath}/{FolderName}";
        var attachmentsDir = vault.Resolve(attachmentsRelative);
        Directory.CreateDirectory(attachmentsDir);

        var sanitizedName = SanitizeName(originalName);
        var limitBytes = (long)maxAttachmentMb * 1024 * 1024;

        if (content.Length > limitBytes)
        {
            // Over the limit (§15 risk 14): placeholder note instead of the file —
            // small text, records name/size/reason, never the CONTENTS.
            var placeholderName = ResolveUniquePlaceholder(attachmentsDir, sanitizedName);
            var note = RenderSkippedNote(originalName, content.Length, maxAttachmentMb, dataPath);
            await vault.WriteRecordAsync(
                $"{attachmentsRelative}/{placeholderName}", note,
                commitMessage: string.Empty, expectedHash: null, commit: false, ct: ct);
            return new AttachmentWriteResult(
                $"{attachmentsRelative}/{placeholderName}",
                $"{FolderName}/{placeholderName}",
                originalName,
                content.Length,
                Skipped: true);
        }

        var name = ResolveUniqueName(attachmentsDir, sanitizedName);
        await vault.WriteRecordBinaryAsync(
            $"{attachmentsRelative}/{name}", content,
            commitMessage: string.Empty, commit: false, ct: ct);
        return new AttachmentWriteResult(
            $"{attachmentsRelative}/{name}",
            $"{FolderName}/{name}",
            originalName,
            content.Length,
            Skipped: false);
    }

    /// <summary>
    /// Renders the placeholder note for a skipped attachment — original name, size
    /// and the reason ONLY (never the file's contents: §6.1 privacy line is about
    /// captures, but a 30 MB binary must never ride a log line or a note either).
    /// </summary>
    private static string RenderSkippedNote(string originalName, long sizeBytes, int limitMb, string dataPath)
    {
        var mb = sizeBytes / 1024.0 / 1024.0;
        var sb = new StringBuilder();
        sb.Append("Eva request attachment — SKIPPED (size limit)\n");
        sb.Append('\n');
        sb.Append("Original name : ").Append(SanitizeName(originalName)).Append('\n');
        sb.Append("Original size : ").Append(sizeBytes).Append(" bytes (")
          .Append(mb.ToString("0.00", CultureInfo.InvariantCulture)).Append(" MiB)\n");
        sb.Append("Limit         : ").Append(limitMb).Append(" MiB\n");
        // The config lives at requests/<Type>/config.json — the task type is the
        // data path's second segment (validated canonical shape before we get here).
        sb.Append("Config        : requests/").Append(dataPath.Split('/')[1])
          .Append("/config.json → settings.maxAttachmentMb\n");
        sb.Append("Stored        : no — the original was NOT written to the vault\n");
        sb.Append('\n');
        sb.Append("Why: attachments are committed to the Eva vault's Git history (§15 risk 14); ");
        sb.Append("the per-task-type size limit keeps the vault bounded. Raise ");
        sb.Append("settings.maxAttachmentMb in the task type's config.json to accept larger attachments.");
        return sb.ToString();
    }

    // -- references in request.md ------------------------------------------------------------------------------

    /// <summary>
    /// Renders the <c>## Attachments</c> section for <c>request.md</c> (§6.10:
    /// "referenced from request.md/action-NN.md with relative paths so the folder is
    /// self-contained"). Skipped attachments are labeled as such (the reference
    /// points at the placeholder note, which exists on disk).
    /// </summary>
    public static string RenderReferenceSection(IReadOnlyList<AttachmentWriteResult> results)
    {
        var sb = new StringBuilder();
        sb.Append('\n').Append("## Attachments").Append('\n').Append('\n');
        foreach (var result in results)
        {
            sb.Append("- ").Append(result.Skipped ? "SKIPPED" : "file").Append(": ")
              .Append(SanitizeName(result.OriginalName))
              .Append(" — ").Append(result.Reference);
            if (result.Skipped)
                sb.Append(" (").Append(result.SizeBytes).Append(" bytes exceed the limit — placeholder note, ")
                  .Append("the original was not stored)");
            sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>
    /// Appends the <c>## Attachments</c> section (see
    /// <see cref="RenderReferenceSection"/>) to the request's <c>request.md</c> —
    /// conflict-checked against the file's read-time hash, UNCOMMITTED (the caller's
    /// batched attachment commit carries it). Returns false on an external change
    /// between read and write (the files are already on disk — the folder stays
    /// self-contained; the reference update is best-effort and logged by the caller).
    /// </summary>
    public static async Task<bool> AppendReferencesAsync(
        VaultStore vault,
        string dataPath,
        IReadOnlyList<AttachmentWriteResult> results,
        CancellationToken ct = default)
    {
        if (!RequestVaultStore.IsCanonicalDataPath(dataPath))
            throw new VaultException($"data path '{dataPath}' is not a canonical request data folder");

        var relative = $"{dataPath}/request.md";
        var existing = await vault.ReadRecordAsync(relative, ct);
        if (existing is null)
            return false; // no request.md — nothing to reference into (never create one here)

        var section = RenderReferenceSection(results);
        if (ContainsAttachmentHeading(existing))
            return false; // already referenced (a re-run must not duplicate the section)

        var result = await vault.WriteRecordAsync(
            relative, existing.TrimEnd('\n') + "\n" + section,
            commitMessage: string.Empty,
            expectedHash: RecordHashing.Compute(existing), commit: false, ct: ct);
        return result.Status != VaultWriteStatus.Conflict;
    }

    /// <summary>
    /// True when <paramref name="text"/> carries the <c>## Attachments</c> heading as
    /// its OWN LINE (review 10E-NIT-1). The old whole-text <c>Contains</c> was
    /// attacker-controllable through the message body: <c>request.md</c> embeds the
    /// body, so a body mentioning <c>## Attachments</c> mid-line (e.g. "see
    /// ## Attachments below") would suppress the REAL reference section. Line-
    /// anchoring shrinks the collision to a body that contains the heading as a
    /// COMPLETE line — documented residual risk: the heading name is §6.10-mandated
    /// and cannot be renamed, and the consequence stays bounded (the attachment
    /// FILES are already on disk, the folder stays self-contained — only the
    /// request.md reference section is missing, the same best-effort semantics as an
    /// external-change conflict).
    /// </summary>
    private static bool ContainsAttachmentHeading(string text)
    {
        foreach (var line in text.Split('\n'))
            if (line.TrimEnd('\r') == "## Attachments")
                return true;
        return false;
    }

    // -- path validation (the executor-side gate, §6.10) ------------------------------------------------------

    /// <summary>
    /// Validates an attachment reference before the executor (or any consumer) uses
    /// it (§6.10: "The executor validates every attachment path before use: it must
    /// resolve inside the request's own data folder (no traversal, no absolute paths,
    /// no <c>..</c>)"). Returns the normalized vault-relative path
    /// (<c>requests/&lt;Type&gt;/Data/…/attachments/&lt;name&gt;</c>); throws
    /// <see cref="VaultException"/> on anything that could escape the data folder:
    /// rooted paths, backslashes, drive colons, <c>.</c>/<c>..</c> segments, paths
    /// outside <c>attachments/</c>, or a resolved target outside the data folder
    /// (case-insensitive containment on Windows, like every other vault path guard).
    /// v1 ships no attachment-consuming handler — the validator exists so the
    /// executor's first consumer wires it in from day one (tests cover the shapes).
    /// </summary>
    public static string ValidateAttachmentPath(VaultStore vault, string dataPath, string relativePath)
    {
        if (!RequestVaultStore.IsCanonicalDataPath(dataPath))
            throw new VaultException(
                $"data path '{dataPath}' is not a canonical requests/<Type>/Data/… folder");

        if (string.IsNullOrWhiteSpace(relativePath) ||
            relativePath.StartsWith('/') || relativePath.StartsWith('\\') ||
            relativePath.Contains('\\') || relativePath.Contains(':') ||
            Path.IsPathRooted(relativePath))
            throw new VaultException(
                $"attachment path '{relativePath}' is not a relative forward-slash path");

        if (relativePath.Split('/').Any(segment => segment is "." or ".."))
            throw new VaultException(
                $"attachment path '{relativePath}' contains a traversal segment — refusing");

        if (!relativePath.StartsWith(FolderName + "/", StringComparison.Ordinal))
            throw new VaultException(
                $"attachment path '{relativePath}' is not inside the '{FolderName}/' subfolder");

        var dataDir = vault.Resolve(dataPath);
        var separator = Path.DirectorySeparatorChar;
        var resolved = Path.GetFullPath(
            Path.Combine(dataDir, relativePath.Replace('/', separator)));

        var prefix = dataDir.EndsWith(separator) ? dataDir : dataDir + separator;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!resolved.StartsWith(prefix, comparison))
            throw new VaultException(
                $"attachment path '{relativePath}' resolves outside the request's data folder — refusing");

        return Path.GetRelativePath(vault.RootPath, resolved)
            .Replace(separator, '/');
    }
}
