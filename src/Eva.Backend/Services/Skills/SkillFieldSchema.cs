using System.Globalization;
using System.Text;
using System.Text.Json;
using Eva.Backend.Services.Storage.Vault;

namespace Eva.Backend.Services.Skills;

/// <summary>
/// One machine-readable field definition of a skill's <c>## Field schema</c> section
/// (Wave 12, SPECS §6.10/§5.5): the ReviewApp renders typed action fields from it and
/// the refine/add endpoints validate against it. A skill with <c>null</c> fields has NO
/// schema — the action payload stays free-form (the tolerant-parser discipline).
/// </summary>
public sealed record SkillFieldDefinition(
    string Key,
    string Label,
    string Type,
    bool Required = false,
    int? MaxLength = null,
    string? Default = null,
    IReadOnlyList<string>? Allowed = null,
    string? Hint = null);

/// <summary>The field-type vocabulary (SPECS §6.10 "Machine-readable field schema").
/// A schema carrying an unknown type is malformed and yields NO schema.</summary>
public static class SkillFieldTypes
{
    public static readonly IReadOnlyList<string> Known =
        ["text", "textarea", "email", "url", "date", "datetime", "number", "boolean", "markdown", "json"];

    public static bool IsKnown(string? type) =>
        type is not null && Known.Contains(type, StringComparer.Ordinal);
}

/// <summary>
/// Tolerant parser/writer for the <c>## Field schema</c> body section of a
/// <c>Skill.md</c> (Wave 12, SPECS §6.10): a fenced <c>yaml</c> block containing a
/// list of flat scalar maps (<c>key</c>, <c>label</c>, <c>type</c>, <c>required</c>,
/// <c>maxLength</c>, <c>default</c>, <c>allowed</c>, <c>hint</c>). No YAML library is
/// used anywhere in the repo — this is a minimal line-based reader reusing the
/// <see cref="Frontmatter"/> quote/unquote discipline, so values round-trip exactly.
///
/// <para><b>Tolerant by contract (the 10B-m3 discipline):</b> anything untrustworthy —
/// no fenced block, a field without <c>key</c>/<c>type</c>, an unknown type, a broken
/// <c>allowed</c> list — yields <c>null</c> + a warning callback and the skill keeps
/// working with a raw payload (no schema). Unknown MAP keys are ignored (forward
/// compatibility), not fatal.</para>
/// </summary>
public static class SkillFieldSchema
{
    public const string SectionName = "Field schema";

    /// <summary>Renders the fenced YAML block for a non-empty schema (the block body
    /// WITHOUT the <c>## Field schema</c> heading — <c>SkillFiles.Serialize</c> places
    /// it). String values are double-quoted (<see cref="Frontmatter.Quote"/>), so
    /// multi-line defaults/hints survive the round-trip; <c>allowed</c> renders as an
    /// inline quoted list.</summary>
    public static string Serialize(IReadOnlyList<SkillFieldDefinition> fields)
    {
        var sb = new StringBuilder();
        sb.Append("```yaml").Append('\n');
        foreach (var field in fields)
        {
            sb.Append("- key: ").Append(Frontmatter.Quote(field.Key)).Append('\n');
            sb.Append("  label: ").Append(Frontmatter.Quote(field.Label)).Append('\n');
            sb.Append("  type: ").Append(field.Type).Append('\n');
            sb.Append("  required: ").Append(field.Required ? "true" : "false").Append('\n');
            if (field.MaxLength is { } maxLength)
                sb.Append("  maxLength: ").Append(maxLength).Append('\n');
            if (field.Default is { } defaultValue)
                sb.Append("  default: ").Append(Frontmatter.Quote(defaultValue)).Append('\n');
            if (field.Allowed is { Count: > 0 } allowed)
                sb.Append("  allowed: [")
                  .Append(string.Join(", ", allowed.Select(Frontmatter.Quote)))
                  .Append(']')
                  .Append('\n');
            if (field.Hint is { } hint)
                sb.Append("  hint: ").Append(Frontmatter.Quote(hint)).Append('\n');
        }
        sb.Append("```");
        return sb.ToString();
    }

    /// <summary>
    /// Parses the schema out of a <c>Skill.md</c> body (already frontmatter-stripped).
    /// Returns the field list, or <c>null</c> when the section is absent OR malformed
    /// (the <paramref name="error"/> then explains why — the caller logs a warning and
    /// the skill degrades to no schema). An empty-but-well-formed block yields an
    /// EMPTY list (an explicit "no fields" schema, e.g. NoAction).
    /// </summary>
    public static IReadOnlyList<SkillFieldDefinition>? TryParse(string body, out string? error)
    {
        error = null;
        var section = ExtractSection(body, SectionName);
        if (section is null)
            return null; // no schema section — NOT an error

        var block = ExtractFencedYaml(section);
        if (block is null)
        {
            error = "the '## Field schema' section carries no fenced ```yaml block";
            return null;
        }

        return ParseBlock(block, out error);
    }

    /// <summary>Parses one flat-map-per-list-item block (the fenced content). Tolerant:
    /// unknown keys ignored; missing <c>key</c>/<c>type</c> or an unknown type is
    /// fatal for the WHOLE schema (null + error) — a half-typed form is worse than none.</summary>
    private static IReadOnlyList<SkillFieldDefinition>? ParseBlock(string block, out string? error)
    {
        error = null;
        var fields = new List<SkillFieldDefinition>();
        List<Dictionary<string, string>>? items = null;
        Dictionary<string, string>? current = null;

        foreach (var rawLine in block.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Trim().Length == 0)
                continue;

            if (line.StartsWith("- ", StringComparison.Ordinal) || line == "-")
            {
                current = new Dictionary<string, string>(StringComparer.Ordinal);
                items ??= [];
                items.Add(current);
                var rest = line[2..].Trim();
                if (rest.Length > 0)
                {
                    if (!TrySplitMapEntry(rest, out var k, out var v, out var entryError))
                    {
                        error = entryError;
                        return null;
                    }
                    if (k is not null)
                        current[k] = v!;
                }
                continue;
            }

            if (current is null)
            {
                // A bare map without a leading "- " — not the list shape we wrote.
                error = "the field schema block is not a list of field maps";
                return null;
            }

            if (!TrySplitMapEntry(line.Trim(), out var key, out var value, out var contEntryError))
            {
                error = contEntryError;
                return null;
            }
            if (key is not null)
                current[key] = value!;
        }

        if (items is null)
        {
            // An EMPTY (whitespace-only) block is the explicit "no fields" schema
            // (the NoAction shape) — not an error. Anything else without a list
            // shape is malformed.
            if (block.Trim().Length == 0)
                return [];
            error = "the field schema block is not a list of field maps";
            return null;
        }

        foreach (var item in items)
        {
            if (!item.TryGetValue("key", out var key) || string.IsNullOrWhiteSpace(key))
            {
                error = "a field definition is missing its 'key'";
                return null;
            }
            if (!item.TryGetValue("type", out var type) || !SkillFieldTypes.IsKnown(type))
            {
                error = $"field '{key}' carries an unknown type '{type}' " +
                        $"(expected one of: {string.Join(", ", SkillFieldTypes.Known)})";
                return null;
            }

            bool required = false;
            if (item.TryGetValue("required", out var requiredRaw))
            {
                if (!bool.TryParse(requiredRaw.Trim(), out required))
                {
                    error = $"field '{key}' has a non-boolean 'required' value '{requiredRaw}'";
                    return null;
                }
            }

            int? maxLength = null;
            if (item.TryGetValue("maxLength", out var maxLengthRaw) && maxLengthRaw.Trim().Length > 0)
            {
                if (!int.TryParse(maxLengthRaw.Trim(), NumberStyles.None,
                        CultureInfo.InvariantCulture, out var parsedMaxLength) || parsedMaxLength <= 0)
                {
                    error = $"field '{key}' has an invalid 'maxLength' '{maxLengthRaw}'";
                    return null;
                }
                maxLength = parsedMaxLength;
            }

            string? defaultValue = null;
            if (item.TryGetValue("default", out var defaultRaw) && defaultRaw.Trim().Length > 0)
                defaultValue = defaultRaw;

            IReadOnlyList<string>? allowed = null;
            if (item.TryGetValue("allowed", out var allowedRaw) && allowedRaw.Trim().Length > 0)
            {
                if (!TryParseAllowed(allowedRaw.Trim(), out allowed, out var allowedError))
                {
                    error = allowedError;
                    return null;
                }
            }

            string? hint = null;
            if (item.TryGetValue("hint", out var hintRaw) && hintRaw.Trim().Length > 0)
                hint = hintRaw;

            var label = item.TryGetValue("label", out var labelRaw) && labelRaw.Trim().Length > 0
                ? labelRaw
                : key;

            fields.Add(new SkillFieldDefinition(key, label, type!, required, maxLength,
                defaultValue, allowed, hint));
        }

        return fields;
    }

    /// <summary>One <c>key: value</c> map entry (quoted values unescaped). Returns
    /// (null, null) for blank entries; an unquoted value containing a colon inside a
    /// quoted string is fine — only the FIRST colon splits.</summary>
    private static bool TrySplitMapEntry(string text, out string? key, out string? value, out string? error)
    {
        key = null;
        value = null;
        error = null;
        var colon = text.IndexOf(':');
        if (colon <= 0)
        {
            error = $"'{text}' is not a 'key: value' field entry";
            return false;
        }
        key = text[..colon].Trim();
        value = Frontmatter.Unquote(text[(colon + 1)..].Trim());
        return true;
    }

    /// <summary>Parses an <c>allowed</c> value: an inline bracketed list
    /// (<c>[a, "b, c"]</c>) or a plain comma-separated string. Each entry is trimmed,
    /// unquoted and de-duplicated (ordinal).</summary>
    private static bool TryParseAllowed(string raw, out IReadOnlyList<string>? allowed, out string? error)
    {
        allowed = null;
        error = null;
        var text = raw;
        if (text.StartsWith('[') && text.EndsWith(']'))
            text = text[1..^1];

        var entries = new List<string>();
        foreach (var part in SplitRespectingQuotes(text))
        {
            var entry = Frontmatter.Unquote(part.Trim());
            if (entry.Length > 0 && !entries.Contains(entry, StringComparer.Ordinal))
                entries.Add(entry);
        }
        if (entries.Count == 0)
        {
            error = $"the 'allowed' value '{raw}' carries no entries";
            return false;
        }
        allowed = entries;
        return true;
    }

    /// <summary>Splits a comma list, never inside a double-quoted run (an allowed
    /// value may legitimately contain a comma). Backslash escapes inside the quoted
    /// run are consumed verbatim — <see cref="Frontmatter.Quote"/> writes <c>\"</c>
    /// for a literal quote, and flipping the quote state on the escaped character
    /// would desync the state machine (the whole inline list would collapse into one
    /// mangled entry — review m3).</summary>
    private static IEnumerable<string> SplitRespectingQuotes(string text)
    {
        var sb = new StringBuilder();
        var inQuotes = false;
        var escaped = false;
        foreach (var ch in text)
        {
            if (escaped)
            {
                // the character right after a backslash inside a quoted run — keep
                // both verbatim; Unquote resolves the pair later.
                sb.Append('\\');
                sb.Append(ch);
                escaped = false;
                continue;
            }
            if (inQuotes && ch == '\\')
            {
                escaped = true;
                continue;
            }
            if (ch == '"')
                inQuotes = !inQuotes;
            if (ch == ',' && !inQuotes)
            {
                yield return sb.ToString();
                sb.Clear();
                continue;
            }
            sb.Append(ch);
        }
        if (escaped) sb.Append('\\'); // truncated escape at end of input — keep honest
        yield return sb.ToString();
    }

    /// <summary>Extracts the first fenced (``` … ```) block of a section body.</summary>
    private static string? ExtractFencedYaml(string section)
    {
        var lines = section.Replace("\r\n", "\n").Split('\n');
        var start = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                start = i;
                break;
            }
        }
        if (start < 0)
            return null;
        for (var i = start + 1; i < lines.Length; i++)
        {
            if (lines[i].Trim() == "```")
                return string.Join("\n", lines[(start + 1)..i]);
        }
        return null; // unterminated fence — malformed
    }

    /// <summary>Extracts a <c>## {name}</c> section (up to the next heading).</summary>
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
        return string.Join("\n", section);
    }
}

/// <summary>
/// Resolves the EFFECTIVE field schema of a discovered skill (Wave 12): the vault
/// file's <c>## Field schema</c> when it parses, else — BY SKILL NAME — the code
/// default from <see cref="SkillDefaults"/>. Built-ins therefore stay typed even on a
/// vault whose <c>Skill.md</c> predates the schema section (existing vaults keep their
/// files; the seeder never rewrites them); user-authored skills use their file's
/// schema ONLY (a name that is not a built-in has no code fallback).
/// </summary>
public static class SkillSchemaResolver
{
    /// <summary>The effective schema (null when neither the vault file nor the code
    /// defaults carry one — the skill is then free-form/raw-payload).</summary>
    public static IReadOnlyList<SkillFieldDefinition>? Resolve(SkillRecord skill)
    {
        ArgumentNullException.ThrowIfNull(skill);
        if (skill.Fields is not null)
            return skill.Fields;
        return SkillDefaults.All
            .FirstOrDefault(d => string.Equals(d.Name, skill.Name, StringComparison.Ordinal))
            ?.Fields;
    }
}

/// <summary>
/// Server-side validation of typed action fields against a skill's field schema
/// (Wave 12, SPECS §6.10). Produces the EFFECTIVE key→string map (incoming values +
/// defaults for absent fields) that the caller serializes into the flat-YAML payload
/// via <c>RequestActionPayload.Build</c> — booleans/numbers ride their text form,
/// which is how the §6.8 handlers consume payloads.
///
/// <para><b>Failure discipline:</b> every violation is an <see cref="ArgumentException"/>
/// with a human-readable message (endpoints map it to 400). A schema-carrying skill
/// rejects UNKNOWN keys (the UI only renders schema fields — a stray key would ride
/// into the payload unvalidated); a required key must be present non-empty AFTER the
/// field default is applied when the field is absent.</para>
/// </summary>
public static class SkillFieldValidator
{
    /// <summary>Validates <paramref name="fields"/> against <paramref name="schema"/>
    /// and returns the effective values (schema order; defaults included). Throws
    /// <see cref="ArgumentException"/> on any violation.</summary>
    public static IReadOnlyDictionary<string, string> Validate(
        IReadOnlyList<SkillFieldDefinition> schema,
        IReadOnlyDictionary<string, JsonElement> fields)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(fields);

        var known = new HashSet<string>(schema.Select(f => f.Key), StringComparer.Ordinal);
        var unknown = fields.Keys.Where(k => !known.Contains(k)).Distinct(StringComparer.Ordinal).ToList();
        if (unknown.Count > 0)
            throw new ArgumentException(
                $"unknown field key(s): {string.Join(", ", unknown)} " +
                "(the skill's field schema defines: " + string.Join(", ", schema.Select(f => f.Key)) + ")");

        var effective = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in schema)
        {
            string? value = null;
            var hasElement = fields.TryGetValue(field.Key, out var element) &&
                             element.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
            // Wave 12 (review M1, defense-in-depth): an empty/whitespace-only string
            // for a NON-text field means "no value" — the UI sends "" for untouched
            // optional fields (number/date/datetime/json/email/url). Treat it as
            // absent instead of failing the type check. Text types keep "" as a
            // legitimate value (Build drops blanks anyway).
            var blankNonText = hasElement &&
                               element.ValueKind == JsonValueKind.String &&
                               string.IsNullOrWhiteSpace(element.GetString()) &&
                               field.Type is not ("text" or "textarea" or "markdown");
            if (hasElement && !blankNonText)
            {
                value = ValidateOne(field, element);
            }
            if (value is null && field.Default is { Length: > 0 } defaultValue)
            {
                value = defaultValue;
            }

            if (string.IsNullOrWhiteSpace(value))
            {
                if (field.Required)
                    throw new ArgumentException($"field '{field.Key}' is required");
                continue; // absent + not required → skipped (Build drops blanks anyway)
            }

            if (field.MaxLength is { } maxLength && value.Length > maxLength)
                throw new ArgumentException(
                    $"field '{field.Key}' exceeds its maximum length of {maxLength} characters");
            if (field.Allowed is { Count: > 0 } allowed &&
                !allowed.Contains(value, StringComparer.Ordinal))
                throw new ArgumentException(
                    $"field '{field.Key}' value '{value}' is not allowed " +
                    $"(expected one of: {string.Join(", ", allowed)})");

            effective[field.Key] = value;
        }

        return effective;
    }

    /// <summary>One field's type check + stringification (the flat-YAML text form the
    /// handlers read back).</summary>
    private static string ValidateOne(SkillFieldDefinition field, JsonElement element)
    {
        switch (field.Type)
        {
            case "number":
                if (element.ValueKind != JsonValueKind.Number ||
                    !element.TryGetDouble(out _))
                    throw new ArgumentException($"field '{field.Key}' must be a number");
                return element.GetRawText();

            case "boolean":
                if (element.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    return element.GetBoolean() ? "true" : "false";
                if (element.ValueKind == JsonValueKind.String &&
                    bool.TryParse(element.GetString(), out var parsedBoolean))
                    return parsedBoolean ? "true" : "false";
                throw new ArgumentException($"field '{field.Key}' must be a boolean (true/false)");

            case "json":
                if (element.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    // Re-serialize compactly so the payload carries valid JSON text.
                    return element.GetRawText();
                }
                if (element.ValueKind == JsonValueKind.String)
                {
                    try { using var _ = JsonDocument.Parse(element.GetString()!); }
                    catch (JsonException)
                    {
                        throw new ArgumentException($"field '{field.Key}' is not valid JSON");
                    }
                    return element.GetString()!;
                }
                throw new ArgumentException($"field '{field.Key}' must be a JSON object, array or JSON text");

            case "date":
            case "datetime":
                if (element.ValueKind != JsonValueKind.String)
                    throw new ArgumentException($"field '{field.Key}' must be a string ({field.Type})");
                var raw = element.GetString()!.Trim();
                if (raw.Length == 0 ||
                    !DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out _))
                    throw new ArgumentException(
                        $"field '{field.Key}' must be an ISO-8601 {field.Type} value");
                return raw;

            case "email":
                if (element.ValueKind != JsonValueKind.String)
                    throw new ArgumentException($"field '{field.Key}' must be a string (email)");
                var email = element.GetString()!.Trim();
                // Light format check (§9 discipline stays local — no DNS, no syntax monster):
                // exactly one @, non-empty local part, a dot in a non-empty domain, no spaces.
                if (email.Length == 0 || email.Count(ch => ch == '@') != 1 || email.Contains(' ') ||
                    !IsValidEmailDomain(email[(email.IndexOf('@') + 1)..]))
                    throw new ArgumentException($"field '{field.Key}' is not a valid e-mail address");
                return email;

            case "url":
                if (element.ValueKind != JsonValueKind.String)
                    throw new ArgumentException($"field '{field.Key}' must be a string (url)");
                var url = element.GetString()!.Trim();
                if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                    !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException(
                        $"field '{field.Key}' must be an http(s) URL (matching the url.open skill contract)");
                if (Uri.TryCreate(url, UriKind.Absolute, out var parsedUri) &&
                    string.IsNullOrEmpty(parsedUri.Host))
                    throw new ArgumentException($"field '{field.Key}' is not a valid URL");
                return url;

            default: // text / textarea / markdown
                if (element.ValueKind != JsonValueKind.String)
                    throw new ArgumentException($"field '{field.Key}' must be a string ({field.Type})");
                return element.GetString()!;
        }
    }

    private static bool IsValidEmailDomain(string domain) =>
        domain.Length >= 3 && domain.Contains('.') &&
        !domain.StartsWith('.') && !domain.EndsWith('.') && !domain.Contains(" ");

    /// <summary>Free-form passthrough (a skill WITHOUT a schema — compatibility mode):
    /// every incoming JSON scalar rides its text form, objects/arrays their raw JSON.
    /// Unknown keys are accepted here (there is no schema to validate against).</summary>
    public static IReadOnlyDictionary<string, string> StringifyFreeForm(
        IReadOnlyDictionary<string, JsonElement> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, element) in fields)
        {
            if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                continue;
            result[key] = element.ValueKind == JsonValueKind.String
                ? element.GetString()!
                : element.GetRawText();
        }
        return result;
    }
}
