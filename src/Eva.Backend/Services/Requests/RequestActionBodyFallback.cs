using System.Text;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.M365;
using Eva.Backend.Services.Skills;
using Eva.Backend.Services.Todos;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// Execution-time BODY fallback (§6.8/§6.10): when an approved action's payload
/// leaves a <b>body-like</b> skill field EMPTY, the sibling <c>request.md</c> of the
/// action's OWN data folder resolves the field's value at execution time — one
/// source of truth (no 64 KB duplicated per action), never stale (the read happens
/// at execution, the user's filled values always win).
///
/// <para><b>The body-like rule (schema marker, not a naming convention):</b> a skill
/// field whose <c>## Field schema</c> type is <c>textarea</c> or <c>markdown</c> —
/// the free-text MULTI-LINE types of the §6.10 field-type vocabulary. The single-line
/// <c>text</c> type is NOT body-like (titles/subjects/projects carry a short label,
/// not the request content). A skill WITHOUT a field schema has no marker — it keeps
/// its raw payload (the tolerant-parser discipline; no guessing). A field the user
/// FILLED is NEVER overwritten; the fallback fires only on missing/empty/
/// whitespace-only values.</para>
///
/// <para><b>Placement:</b> the executor's handler bridge (the synthesis point shared
/// by the 03-scanner and the direct chat/reminder execution path). The persisted
/// <c>action-NN.md</c> is NEVER rewritten — the resolution is execution-time only and
/// the <c>action.body_resolved</c> log event is the durable proof of where the
/// executed value came from. Handler validation stays authoritative: the injected
/// value is capped so it can NEVER cause a validation failure the action would not
/// have had (per-handler body caps + schema <c>maxLength</c> + an exact fit for the
/// handlers that validate the ENTIRE proposal body).</para>
/// </summary>
internal static class RequestActionBodyFallback
{
    /// <summary>True for the free-text multi-line schema types (textarea, markdown) —
    /// the body-like fields the fallback may resolve. <c>text</c> (single-line) is
    /// deliberately excluded.</summary>
    public static bool IsBodyLike(SkillFieldDefinition field) =>
        field.Type is "textarea" or "markdown";

    /// <summary>
    /// The body-size cap the §6.8 handlers enforce on the field the fallback injects
    /// (the value must survive the handler's OWN validation). The todo-domain handlers
    /// bound their body at <see cref="TodoLimits.MaxActionBodyLength"/> (8 KB);
    /// <c>jira.create_issue</c> is REMOTE-bounded — JIRA Cloud caps the description at
    /// 32,767 chars, so the cap is <see cref="JiraCreateIssueActionHandler.MaxBodyLength"/>
    /// (32,000 — the handler caps its own body at the same number, review M1);
    /// everything else rides the universal vault body cap
    /// (<see cref="RequestLimits.MaxBodyLength"/>, 64 KB — the wiki handlers bound at
    /// the same 64 KB). Keys are handler ids (§6.8), ordinal-ignoring-case via the
    /// switch's OrdinalIgnoreCase comparison.
    /// </summary>
    public static int HandlerBodyCap(string handlerId) => handlerId switch
    {
        _ when string.Equals(handlerId, ActionHandlerIds.TodoCreate, StringComparison.OrdinalIgnoreCase) =>
            TodoLimits.MaxActionBodyLength,
        _ when string.Equals(handlerId, ActionHandlerIds.TextCopy, StringComparison.OrdinalIgnoreCase) =>
            TodoLimits.MaxActionBodyLength,
        _ when string.Equals(handlerId, ActionHandlerIds.JiraCreateIssue, StringComparison.OrdinalIgnoreCase) =>
            JiraCreateIssueActionHandler.MaxBodyLength,
        _ => RequestLimits.MaxBodyLength,
    };

    /// <summary>
    /// The ENTIRE-proposal-body cap of a handler — non-null ONLY for handlers that
    /// validate <c>proposal.Body</c> (the bridge feeds it the WHOLE payload) instead of
    /// the individual field. <c>teams.draft</c> checks <c>proposal.Body.Trim()</c>
    /// against <see cref="TeamsDraftActionHandler.MaxMessageLength"/> — the injected
    /// value must then EXACT-FIT the total payload, or the fallback could cause a
    /// validation failure the action would not have had. Null = per-field caps only.
    /// </summary>
    public static int? TotalPayloadCap(string handlerId) =>
        string.Equals(handlerId, ActionHandlerIds.TeamsDraft, StringComparison.OrdinalIgnoreCase)
            ? TeamsDraftActionHandler.MaxMessageLength
            : null;

    /// <summary>
    /// Caps <paramref name="value"/> at <paramref name="cap"/> characters with the
    /// explicit truncation marker INSIDE the limit (the
    /// <see cref="RequestLimits.BodyTruncationMarker"/> precedent — the collector /
    /// mail-body-formatter cap shape). The caller guarantees
    /// <c>cap &gt; marker.Length</c> (a cap too small to carry the marker honestly
    /// leaves the field empty instead).
    /// </summary>
    public static string CapWithMarker(string value, int cap, out bool truncated)
    {
        if (value.Length <= cap)
        {
            truncated = false;
            return value;
        }

        truncated = true;
        var keep = cap - RequestLimits.BodyTruncationMarker.Length;
        return string.Concat(value.AsSpan(0, keep), RequestLimits.BodyTruncationMarker);
    }

    /// <summary>
    /// Exact-fits the injected value into the TOTAL payload a whole-body handler
    /// validates (<paramref name="cap"/> characters). <c>Quote</c> is homomorphic over
    /// concatenation, so the rendered length is monotone in the value's prefix length —
    /// a binary search finds the largest prefix that fits WITH the truncation marker
    /// inside the cap. Returns false when even the marker alone does not fit — the
    /// caller then leaves the field EMPTY (the action proceeds exactly as it would
    /// have without the fallback: never a new validation failure).
    /// </summary>
    public static bool TryFitTotalPayload(
        string? originalPayload, string key, string candidate, int cap,
        out string fittedValue, out bool truncated)
    {
        fittedValue = string.Empty;
        truncated = false;
        if (candidate.Length == 0)
            return false;

        var lines = (originalPayload ?? string.Empty).Replace("\r\n", "\n").Split('\n');
        var targetIndex = -1;
        var renderedKey = key;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (line.Trim().Length == 0)
                continue;
            var colon = line.IndexOf(':');
            if (colon > 0 &&
                string.Equals(line[..colon].Trim(), key, StringComparison.OrdinalIgnoreCase))
            {
                targetIndex = i;
                renderedKey = line[..colon].Trim();
                break;
            }
        }

        // The payload WITHOUT the target line — the baseline every fit is measured on.
        var baselineParts = new List<string>(lines.Length);
        for (var i = 0; i < lines.Length; i++)
            if (i != targetIndex)
                baselineParts.Add(lines[i].TrimEnd('\r'));
        var baselineLength = baselineParts.Count == 0 ? 0 : string.Join("\n", baselineParts).Length;
        var joiner = targetIndex < 0 && baselineParts.Any(p => p.Trim().Length > 0) ? 1 : 0;

        int RenderedLength(int valueLength, bool withMarker)
        {
            // Homomorphic Quote: length of Quote(candidate[..valueLength] + marker) —
            // computed on the exact characters the payload would carry, no allocation.
            var quoted = FrontmatterQuotedLength(candidate, valueLength) +
                         (withMarker
                             ? FrontmatterQuotedLength(
                                 RequestLimits.BodyTruncationMarker,
                                 RequestLimits.BodyTruncationMarker.Length)
                             : 0);
            return baselineLength + joiner + renderedKey.Length + 2 + quoted;
        }

        // 1. The full candidate (un-truncated) already fits — no marker needed.
        if (RenderedLength(candidate.Length, withMarker: false) <= cap)
        {
            fittedValue = candidate;
            return true;
        }

        // 2. Largest prefix that fits WITH the marker inside the cap.
        var lo = 0;
        var hi = candidate.Length;
        var best = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (RenderedLength(mid, withMarker: true) <= cap)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (best < 0)
            return false; // even the marker alone does not fit — leave the field empty

        fittedValue = candidate[..best] + RequestLimits.BodyTruncationMarker;
        truncated = best < candidate.Length;
        return true;
    }

    /// <summary>The length <see cref="Services.Storage.Vault.Frontmatter.Quote"/> would
    /// produce for <paramref name="text"/>[..length] — the escaped scalar incl. the two
    /// surrounding quotes, without allocating the string. <paramref name="text"/> must
    /// hold at least <paramref name="length"/> characters.</summary>
    private static int FrontmatterQuotedLength(string text, int length)
    {
        var total = 2; // the surrounding quotes
        for (var i = 0; i < length && i < text.Length; i++)
        {
            switch (text[i])
            {
                case '\\':
                case '"':
                case '\n':
                case '\r':
                    total += 2;
                    break;
                default:
                    total += 1;
                    break;
            }
        }

        return total;
    }

    /// <summary>
    /// How many payload lines carry <paramref name="key"/> — the SAME case-insensitive
    /// key match <see cref="Inject"/> uses. The bridge's tolerant parse resolves
    /// duplicate keys LAST-wins, so injecting the FIRST match would be silently
    /// ineffective (and would log a false <c>action.body_resolved</c> audit event):
    /// a field whose key appears more than once is skipped — malformed payload →
    /// honest empty (review m1 of the body-fallback round).
    /// </summary>
    public static int CountKeyLines(string? payload, string key)
    {
        var count = 0;
        foreach (var line in (payload ?? string.Empty).Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            if (trimmed.Trim().Length == 0)
                continue;
            var colon = trimmed.IndexOf(':');
            if (colon > 0 &&
                string.Equals(trimmed[..colon].Trim(), key, StringComparison.OrdinalIgnoreCase))
                count++;
        }
        return count;
    }

    /// <summary>
    /// Injects the resolved values into the flat-YAML payload with LINE-LEVEL surgery:
    /// every non-target line rides LINE-IDENTICAL (the 10D-2a-2 escape mechanism —
    /// <see cref="RequestActionPayload.Line"/> keeps multi-line values on one physical
    /// line via <see cref="Services.Storage.Vault.Frontmatter.Quote"/>). The surgery
    /// CRLF-normalizes the payload to LF (a CRLF-carrying vault file would otherwise
    /// come back half-normalized); the tolerant parse normalizes identically, so parsed
    /// values never change — and when NOTHING fires the ORIGINAL record is returned
    /// untouched. A target line present in the payload is replaced in place; a missing
    /// one is appended. Returns the new payload (never null — at least one injection
    /// happened; duplicate-key payloads are filtered by the caller via
    /// <see cref="CountKeyLines"/>).
    /// </summary>
    public static string Inject(string? payload, IReadOnlyList<(string Key, string Value)> injections)
    {
        var lines = ((payload ?? string.Empty).Replace("\r\n", "\n")).Split('\n').ToList();
        foreach (var (key, value) in injections)
        {
            var rendered = RequestActionPayload.Line(key, value);
            var index = -1;
            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i].TrimEnd('\r');
                if (line.Trim().Length == 0)
                    continue;
                var colon = line.IndexOf(':');
                if (colon > 0 &&
                    string.Equals(line[..colon].Trim(), key, StringComparison.OrdinalIgnoreCase))
                {
                    index = i;
                    break;
                }
            }

            if (index >= 0)
                lines[index] = rendered;
            else
                lines.Add(rendered);
        }

        return string.Join("\n", lines);
    }
}
