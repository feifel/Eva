using System.Text;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Storage.Vault;

namespace Eva.Backend.Services.Skills;

/// <summary>
/// A vault skill contract (<c>skills/&lt;Name&gt;/Skill.md</c>, §6.10/SPECS2 §6.2):
/// the machine-readable frontmatter (name/purpose/whenToUse/taskTypes/implementedBy)
/// plus the Input contract / Validation rules / Safety sections. Adding a skill =
/// adding a folder — discovery needs no code registration; only the executor resolves
/// <see cref="ImplementedBy"/> against the registered action handlers (§6.8).
/// </summary>
public sealed record SkillRecord(
    string Name,
    string Purpose,
    string WhenToUse,
    IReadOnlyList<string> TaskTypes,
    string ImplementedBy,
    string InputContract,
    string ValidationRules,
    string Safety,
    string Path = "",
    string? Hash = null,
    // -- Wave 12: the machine-readable field schema (SPECS §6.10 "## Field schema").
    //    NULL = no schema (the action payload stays free-form/raw — the tolerant
    //    degrade); an EMPTY list = an explicit "no fields" schema (e.g. NoAction).
    //    Last position: existing positional constructors stay valid.
    IReadOnlyList<SkillFieldDefinition>? Fields = null)
{
    /// <summary>The <c>taskTypes</c> wildcard — a skill carrying it applies to every task type (§6.10).</summary>
    public const string AllTaskTypesMarker = "*";

    /// <summary>The built-in do-nothing skill (§6.10: "NoAction ships as a built-in skill").</summary>
    public const string NoActionName = "NoAction";

    /// <summary>
    /// The <c>implementedBy</c> sentinel of <see cref="NoActionName"/> — there is no
    /// handler to resolve (the skill's whole purpose is "do nothing"). The skills cache
    /// table requires a non-null <c>implemented_by</c>, hence the sentinel instead of an
    /// empty value.
    /// </summary>
    public const string NoActionImplementedBy = "none";

    /// <summary>
    /// True when this skill may be proposed for <paramref name="taskType"/>: the
    /// <c>taskTypes</c> list carries the wildcard, or names the task type (case-insensitive
    /// — task types are PascalCase, skill authors should not be punished for case slips).
    /// </summary>
    public bool AppliesTo(string taskType) =>
        TaskTypes.Contains(AllTaskTypesMarker, StringComparer.OrdinalIgnoreCase) ||
        TaskTypes.Contains(taskType, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True when <see cref="ImplementedBy"/> can be resolved by the executor: a registered
    /// v1 handler id (§6.8) — or the NoAction sentinel. Anything else makes the skill
    /// unresolvable and its proposals are rejected (never blindly persisted).
    /// </summary>
    public bool HasResolvableImplementation =>
        string.Equals(ImplementedBy, NoActionImplementedBy, StringComparison.OrdinalIgnoreCase) ||
        ActionHandlerIds.IsKnown(ImplementedBy);
}

/// <summary>Validates skill folder names (§6.10: <c>skills/&lt;Name&gt;/Skill.md</c>).</summary>
public static class SkillNames
{
    public const int MaxNameLength = 128;

    /// <summary>
    /// A skill name is a single path-safe folder identifier: letters, digits, <c>.</c>,
    /// <c>_</c>, <c>-</c> (the v1 set uses dotted handler ids like <c>todo.create</c>);
    /// <c>.</c> and <c>..</c> are rejected, separators/traversal can never appear.
    /// </summary>
    public static bool IsValid(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameLength)
            return false;
        if (name is "." or "..")
            return false;
        if (name != name.Trim())
            return false;
        foreach (var ch in name)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or '_' or '-'))
                return false;
        }
        return true;
    }

    public static string EnsureValid(string? name)
    {
        if (!IsValid(name))
            throw new ArgumentException(
                $"'{name}' is not a valid skill name (allowed: letters, digits, '.', '_', '-'; " +
                $"max {MaxNameLength} characters; not '.' or '..')");
        return name!;
    }
}

/// <summary>
/// <c>Skill.md</c> serialization/parsing (§6.10/SPECS2 §6.2). Tolerant by contract —
/// the vault may be edited externally and a corrupt Skill.md must never abort a rebuild
/// or a proposal pass (the 10B-m3 lesson): <see cref="Parse"/> returns null on anything
/// untrustworthy and the caller skips the file (logged).
/// </summary>
public static class SkillFiles
{
    /// <summary>
    /// Upper bound for one Skill.md (BYTES on disk). Oversized files are skipped by
    /// discovery with a warning (review 10C-MINOR-1 — §8 bounded I/O: a hostile or
    /// runaway contract must never be fully read into memory on every scan; a UTF-8
    /// file at the byte bound is at most this many chars).
    /// </summary>
    public const int MaxFileBytes = 64 * 1024;

    /// <summary>
    /// Renders a <c>Skill.md</c>: YAML frontmatter (name/purpose/whenToUse/taskTypes/
    /// implementedBy) + the three body sections. Frontmatter values are double-quoted
    /// (<see cref="Frontmatter.Quote"/>) so arbitrary text round-trips on one line.
    /// </summary>
    public static string Serialize(SkillRecord skill)
    {
        var sb = new StringBuilder();
        sb.Append("---\n");
        sb.Append("name: ").Append(skill.Name).Append('\n');
        sb.Append("purpose: ").Append(Frontmatter.Quote(skill.Purpose)).Append('\n');
        sb.Append("whenToUse: ").Append(Frontmatter.Quote(skill.WhenToUse)).Append('\n');
        sb.Append("taskTypes: ").Append(FormatTaskTypes(skill.TaskTypes)).Append('\n');
        sb.Append("implementedBy: ").Append(Frontmatter.Quote(skill.ImplementedBy)).Append('\n');
        sb.Append("---\n");
        sb.Append('\n').Append("# Skill: ").Append(skill.Name).Append('\n');
        sb.Append('\n').Append("## Input contract").Append('\n');
        sb.Append(OrPlaceholder(skill.InputContract)).Append('\n');
        sb.Append('\n').Append("## Validation rules").Append('\n');
        sb.Append(OrPlaceholder(skill.ValidationRules)).Append('\n');
        sb.Append('\n').Append("## Safety").Append('\n');
        sb.Append(OrPlaceholder(skill.Safety)).Append('\n');
        // Wave 12: the machine-readable field schema (SPECS §6.10) — written only when
        // the skill carries one (null = no schema; an empty list is also "none" here:
        // an empty form adds nothing a typed UI could render).
        if (skill.Fields is { Count: > 0 } fields)
        {
            sb.Append('\n').Append("## ").Append(SkillFieldSchema.SectionName).Append('\n');
            sb.Append('\n').Append(SkillFieldSchema.Serialize(fields)).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>
    /// Parses a durable <c>Skill.md</c>. <paramref name="folderName"/> is the canonical
    /// identity (skill = folder, §6.10); a frontmatter <c>name</c> that disagrees with
    /// the folder, a missing/unresolvable <c>implementedBy</c>, an invalid name or an
    /// unparseable document returns null — the caller skips the file, never throws.
    /// Accepts the snake_case aliases <c>task_types</c>/<c>implemented_by</c> (the cache
    /// rebuild has always tolerated them).
    /// <paramref name="logger"/> receives the WARNING when a <c>## Field schema</c>
    /// section exists but is malformed (Wave 12 — the schema then degrades to NONE and
    /// the skill keeps working with a raw payload; the skill itself still parses).
    /// </summary>
    public static SkillRecord? Parse(
        string content, string folderName, string vaultRelativePath,
        Microsoft.Extensions.Logging.ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(content) || !SkillNames.IsValid(folderName))
            return null;

        var (fields, body) = Frontmatter.Parse(content);

        // Identity: the folder is canonical; a frontmatter name must agree with it.
        var name = Frontmatter.Get(fields, "name") ?? folderName;
        if (!string.Equals(name, folderName, StringComparison.Ordinal))
            return null;

        var implementedBy = Frontmatter.Get(fields, "implementedBy", "implemented_by");
        if (string.IsNullOrWhiteSpace(implementedBy))
            return null; // the skills cache requires implemented_by NOT NULL (§6.7)

        // Wave 12: the machine-readable field schema — TOLERANT (the 10B-m3
        // discipline): a malformed section logs a warning and yields NO schema (the
        // skill still works with a raw payload); an absent section yields null too
        // (the caller resolves the code defaults for built-ins by name).
        var fieldSchema = SkillFieldSchema.TryParse(body, out var schemaProblem);
        if (fieldSchema is null && schemaProblem is not null)
            logger?.LogWarning(
                "skills: '{Path}' has a malformed '{Section}' section ({Error}) — " +
                "the skill works without a typed schema",
                vaultRelativePath, SkillFieldSchema.SectionName, schemaProblem);

        return new SkillRecord(
            folderName,
            Frontmatter.Get(fields, "purpose") ?? string.Empty,
            Frontmatter.Get(fields, "whenToUse", "when_to_use") ?? string.Empty,
            ParseTaskTypes(Frontmatter.Get(fields, "taskTypes", "task_types")),
            implementedBy.Trim(),
            ExtractSection(body, "Input contract") ?? string.Empty,
            ExtractSection(body, "Validation rules") ?? string.Empty,
            ExtractSection(body, "Safety") ?? string.Empty,
            vaultRelativePath,
            Fields: fieldSchema);
    }

    /// <summary>Renders the <c>taskTypes</c> frontmatter value: <c>[*]</c> or <c>[A, B]</c>.</summary>
    public static string FormatTaskTypes(IReadOnlyList<string> taskTypes)
    {
        if (taskTypes.Count == 0)
            return "[]";
        if (taskTypes.Contains(SkillRecord.AllTaskTypesMarker, StringComparer.OrdinalIgnoreCase))
            return "[*]";
        return "[" + string.Join(", ", taskTypes) + "]";
    }

    /// <summary>
    /// Parses a <c>taskTypes</c> frontmatter value (<c>[*]</c>, <c>[Mails, Todos]</c>;
    /// a bare <c>Mails</c> or comma list is also accepted). Entries are trimmed, empty
    /// entries dropped; the result is empty when nothing usable remains.
    /// </summary>
    public static IReadOnlyList<string> ParseTaskTypes(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        var text = raw.Trim();
        if (text.StartsWith('[') && text.EndsWith(']'))
            text = text[1..^1];

        var result = new List<string>();
        foreach (var part in text.Split(','))
        {
            var entry = part.Trim();
            if (entry.Length > 0 && !result.Contains(entry, StringComparer.OrdinalIgnoreCase))
                result.Add(entry);
        }
        return result;
    }

    private static string OrPlaceholder(string text) =>
        string.IsNullOrWhiteSpace(text) ? "_(none)_" : text.Trim();

    /// <summary>Extracts a <c>## {name}</c> section (up to the next <c>## </c> heading).</summary>
    private static string? ExtractSection(string body, string name)
    {
        var lines = body.Replace("\r\n", "\n").Split('\n');
        var header = "## " + name;
        var found = false;
        var section = new List<string>();
        foreach (var line in lines)
        {
            if (!found)
            {
                if (line.Trim().Equals(header, StringComparison.Ordinal))
                    found = true;
                continue;
            }
            if (line.StartsWith("## ", StringComparison.Ordinal) ||
                line.StartsWith("# ", StringComparison.Ordinal))
                break;
            section.Add(line);
        }
        if (!found)
            return null;

        var text = string.Join("\n", section).Trim();
        return text.Length == 0 ? null : text;
    }
}
