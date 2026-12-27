namespace Eva.Web.Components.Requests;

using System.Globalization;
using System.Text;
using System.Text.Json;
using Eva.Web.Services;

// UI-state holders + shared formatting of the Wave-12 shared request workspace
// (SPECS §5.5 Tab 1 — overview-first + dynamic detail tabs). They live in component
// state (EvaShell keeps the panels mounted, so open tabs survive top-level tab
// switches within the session) — NO request content is ever written to
// localStorage (§16 Wave 12).

/// <summary>
/// One open detail tab of the shared workspace: a composite key (taskType, id) —
/// request ids are per-type-per-day sequences (§6.7), so the pair is the identity.
/// The label is the subject with an id fallback (the row label at open time,
/// refreshed from the detail). <see cref="NeedsRefresh"/> marks a background tab
/// whose SSE echo arrived while it was hidden — it re-fetches on activation.
/// </summary>
public sealed class RequestDetailTab
{
    public required string TaskType { get; init; }
    public required string Id { get; init; }

    /// <summary>The composite key — unique across task types.</summary>
    public string Key => TaskType + "|" + Id;

    public string Label { get; set; } = "";

    /// <summary>Open order — the tab strip renders them in this order.</summary>
    public DateTimeOffset OpenedAt { get; init; } = DateTimeOffset.UtcNow;

    public RequestDetailDto? Detail { get; set; }
    public bool Loading { get; set; }
    public bool Missing { get; set; }

    /// <summary>Incremented on every open/close/refresh — in-flight fetches of an
    /// EARLIER generation are discarded (the 10D-2b generation-guard pattern).</summary>
    public int Generation { get; set; }

    /// <summary>Incremented whenever the owner replaces <see cref="Detail"/> with a
    /// fetched DTO. The detail workspace is a child component receiving the SAME tab
    /// instance, so Blazor's reference parameter-equality would skip its re-render —
    /// this counter rides along as a value parameter and forces the child to pick the
    /// new detail up (wave12 harness: a removed action stayed on the Actions tab
    /// forever because the parent assigned the fresh detail but the child never
    /// re-rendered).</summary>
    public int DetailVersion { get; set; }

    /// <summary>An SSE echo for this request arrived while the tab was hidden.</summary>
    public bool NeedsRefresh { get; set; }

    /// <summary>The open detail section: metadata | request | proposal | actions |
    /// logs (exactly the five §5.5 tabs — the per-action file tabs are gone).</summary>
    public string DetailFile { get; set; } = "request";

    /// <summary>Per-action edit drafts (proposed actions only; decided actions are
    /// read-only). Lazily created per action id.</summary>
    public Dictionary<string, ActionCardState> Cards { get; } = new(StringComparer.Ordinal);

    /// <summary>ToDo extension edit state (null for every other task type — the
    /// /api/todos facade is the ToDo edit contract, Wave 12 Phase 9).</summary>
    public TodoEditState? TodoEdit { get; set; }

    // -- request-level transition state (reject two-step / busy / error) ------------------
    public bool Busy { get; set; }
    public string? Error { get; set; }
    public bool ConfirmReject { get; set; }
}

/// <summary>
/// The edit draft of ONE proposed action card (Wave 12 Phase 6). <see cref="Signature"/>
/// snapshots the server state at the last sync — an untouched card follows the server
/// across SSE refreshes, a DIRTY card keeps the user's edits (plan Phase 6).
/// </summary>
public sealed class ActionCardState
{
    /// <summary>The signature of the server action the drafts were built from
    /// (skill|summary|payload|selected). When it diverges and <see cref="Dirty"/> is
    /// false, the drafts re-sync from the server.</summary>
    public string Signature { get; set; } = "";

    /// <summary>The user typed into this card — drafts survive SSE refreshes.</summary>
    public bool Dirty { get; set; }

    /// <summary>The current skill dropdown value (may diverge from the server value
    /// before Save — the refine contract carries the skill change).</summary>
    public string Skill { get; set; } = "";

    public string Summary { get; set; } = "";

    /// <summary>Typed field drafts keyed by field key (the skill's schema fields).</summary>
    public Dictionary<string, string> Fields { get; } = new(StringComparer.Ordinal);

    /// <summary>Raw payload mode — skills WITHOUT a field schema keep the editable
    /// raw-payload textarea (the payload compatibility path).</summary>
    public bool RawPayload { get; set; }
    public string RawPayloadText { get; set; } = "";

    /// <summary>Per-markdown-field raw/rendered toggle state (keyed by field key;
    /// false/absent = raw textarea).</summary>
    public Dictionary<string, bool> MarkdownRendered { get; } = new(StringComparer.Ordinal);

    // -- mutation feedback -----------------------------------------------------------------
    /// <summary>Inline card error (400 validation / 409 conflict text from the server).</summary>
    public string? Error { get; set; }

    /// <summary>Remove confirmation armed (two-step, always — audit-preserving removal).</summary>
    public bool ConfirmRemove { get; set; }

    public bool Busy { get; set; }
}

/// <summary>
/// The ToDo extension edit form of one ToDo request (Wave 12 Phase 9 — the edit stays
/// on the /api/todos facade: PATCH semantics with empty-strings-clear, DELETE with a
/// two-step confirm). Drafts load from GET /api/todos/{id} when the form opens.
/// </summary>
public sealed class TodoEditState
{
    public bool Loaded { get; set; }
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string Due { get; set; } = "";
    public string Project { get; set; } = "";

    /// <summary>open | done (the todo status vocabulary — NOT the request status).</summary>
    public string Status { get; set; } = "open";

    public bool SavePending { get; set; }
    public bool DeletePending { get; set; }
    public string? Error { get; set; }
    public bool ConfirmDelete { get; set; }
}

/// <summary>
/// The overview page state of ONE task type: the fetched page, the page number and the
/// status the cache was fetched under (a status change invalidates the cache — the page
/// reloads). Per-task-type so subtab switches keep each type's place.
/// </summary>
public sealed class OverviewPageState
{
    public int Page { get; set; } = 1;
    public RequestPageDto? Data { get; set; }

    /// <summary>The status filter the cached <see cref="Data"/> was fetched under —
    /// divergence from the live filter triggers a reload.</summary>
    public string? LoadedStatus { get; set; }

    /// <summary>Incremented on every load start — in-flight fetches of an EARLIER
    /// generation are discarded (the 10D-2b generation-guard pattern — an overlapping
    /// filter switch / page change / SSE re-page must never land a stale page; review m1).</summary>
    public int Generation { get; set; }

    public bool Loading { get; set; }
    public bool LoadFailed { get; set; }
}

/// <summary>
/// Reads a flat-YAML action payload (<c>key: "value"</c> lines — the
/// <c>RequestActionPayload.Build</c> format) into key/value drafts so the typed fields
/// pre-fill from an existing action. Mirrors the vault <c>Frontmatter.Unquote</c>
/// discipline (double quotes, <c>\\</c>/<c>\"</c>/<c>\n</c>/<c>\r</c> escapes); unquoted
/// values pass through untouched (tolerant-parser discipline — a weird payload still
/// renders, it just may not round-trip). Unknown keys are kept (the UI only RENDERS
/// schema keys; keeping them prevents silent loss when the schema grows — the save
/// path filters to the schema, which is what the server validates against).
/// </summary>
public static class ActionPayloadFields
{
    public static IReadOnlyDictionary<string, string> Parse(string? payload)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(payload))
            return fields;

        foreach (var rawLine in payload.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("---", StringComparison.Ordinal) ||
                line.StartsWith("#", StringComparison.Ordinal))
                continue;

            var colon = line.IndexOf(':');
            if (colon <= 0)
                continue;

            var key = line[..colon].Trim();
            var value = Unquote(line[(colon + 1)..].Trim());
            if (key.Length > 0 && !fields.ContainsKey(key))
                fields[key] = value;
        }

        return fields;
    }

    /// <summary>Strips surrounding double quotes and resolves the escape pairs the
    /// writer emits (<c>\\</c>, <c>\"</c>, <c>\n</c>, <c>\r</c>); anything else passes
    /// through untouched.</summary>
    private static string Unquote(string value)
    {
        if (value.Length < 2 || value[0] != '"' || value[^1] != '"')
            return value;

        var sb = new StringBuilder(value.Length);
        for (var i = 1; i < value.Length - 1; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length - 1)
            {
                switch (value[i + 1])
                {
                    case '\\': sb.Append('\\'); i++; break;
                    case '"': sb.Append('"'); i++; break;
                    case 'n': sb.Append('\n'); i++; break;
                    case 'r': sb.Append('\r'); i++; break;
                    default: sb.Append(value[i]); break; // unknown escape — keep the backslash
                }
            }
            else
            {
                sb.Append(value[i]);
            }
        }

        return sb.ToString();
    }
}

/// <summary>
/// Card-draft sync discipline (plan Phase 6): "keeps edits in component state while
/// saving and restores them after SSE refresh". The signature snapshots the server
/// state the drafts were built from — an UNTOUCHED card re-syncs when the server
/// moves under it (executor result, selection changed elsewhere), a DIRTY card keeps
/// the user's edits.
/// </summary>
public static class ActionCardSync
{
    /// <summary>Fetches (or re-syncs) the draft state of one action into the tab.</summary>
    public static ActionCardState Sync(
        RequestDetailTab tab,
        RequestActionDto action,
        IReadOnlyList<SkillFieldDefinitionDto>? schema)
    {
        var signature = Signature(action);
        if (!tab.Cards.TryGetValue(action.Id, out var card))
        {
            card = new ActionCardState();
            tab.Cards[action.Id] = card;
        }

        if (card.Dirty)
            return card; // the user's edits win (plan Phase 6) — SSE refreshes never clobber them

        // Only a REAL server-side move cancels a pending remove-confirmation; an
        // unchanged re-sync (identical signature) must not silently reset the
        // two-step confirm the user just triggered (wave12 harness race).
        var moved = !string.Equals(card.Signature, signature, StringComparison.Ordinal);

        // Server moved under an untouched card — rebuild the drafts from it. The
        // view-state resets (inline error, Markdown preview toggle, pending remove
        // confirm) ride the SAME gate: an unchanged re-sync must not dismiss a
        // pending error/toggle/confirm the user just set (review NIT-2, same defect
        // class as the ConfirmRemove fix).
        card.Signature = signature;
        card.Skill = action.Skill;
        card.Summary = action.Summary ?? "";
        if (moved)
        {
            card.Error = null;
            card.ConfirmRemove = false;
        }

        var hasSchema = schema is { Count: > 0 };
        card.RawPayload = !hasSchema;
        card.RawPayloadText = action.Payload ?? "";

        card.Fields.Clear();
        if (moved)
            card.MarkdownRendered.Clear(); // preview toggle: view state, same gate as above
        if (hasSchema)
        {
            var parsed = ActionPayloadFields.Parse(action.Payload);
            foreach (var field in schema!)
            {
                var value = parsed.TryGetValue(field.Key, out var existing)
                    ? existing
                    : field.Default ?? "";
                card.Fields[field.Key] = value;
            }
        }

        return card;
    }

    /// <summary>The server-state signature of an action.</summary>
    public static string Signature(RequestActionDto action) =>
        string.Join("\u0001",
            action.Skill,
            action.Summary ?? "",
            action.Payload ?? "",
            action.Selected ? "1" : "0");

    /// <summary>Builds the refine <c>fields</c> JSON for one schema field from its
    /// string draft — the JsonElement kind matches the server's type check
    /// (number → JSON number, boolean → JSON bool, everything else → string; an
    /// unparsable number rides as a string and the server answers honestly).</summary>
    public static JsonElement FieldElement(SkillFieldDefinitionDto field, string value)
    {
        switch (field.Type)
        {
            case "number":
                return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                    ? JsonSerializer.SerializeToElement(number)
                    : JsonSerializer.SerializeToElement(value);
            case "boolean":
                return JsonSerializer.SerializeToElement(
                    string.Equals(value, "true", StringComparison.OrdinalIgnoreCase));
            default:
                return JsonSerializer.SerializeToElement(value);
        }
    }

    /// <summary>The field types where an EMPTY string is a legitimate value — the
    /// server keeps "" for them (<c>text</c>/<c>textarea</c>/<c>markdown</c>); every
    /// other type treats blank as "no value" (<c>SkillFieldValidator</c>).</summary>
    public static bool IsTextLikeType(string type) =>
        type is "text" or "textarea" or "markdown";

    /// <summary>Builds the refine/add <c>fields</c> dictionary from the typed field
    /// drafts + the skill's schema — the single wire-shape decision of the client
    /// (review M1). Schema fields with an EMPTY (whitespace-only) draft are SKIPPED
    /// when their type is NOT text/textarea/markdown: absent = no value, which the
    /// server validator accepts and resolves via the schema default — shipping ""
    /// (or an explicit <c>false</c> for an untouched boolean) would fail the server
    /// type check with a 400. Text types keep "" as a legitimate value. Non-empty
    /// drafts serialize through <see cref="FieldElement"/>.</summary>
    public static Dictionary<string, JsonElement> BuildFields(
        IReadOnlyList<SkillFieldDefinitionDto> schema,
        IReadOnlyDictionary<string, string> drafts)
    {
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in schema)
        {
            drafts.TryGetValue(field.Key, out var value);
            if (string.IsNullOrWhiteSpace(value) && !IsTextLikeType(field.Type))
                continue; // empty optional non-text field — absent = no value
            fields[field.Key] = FieldElement(field, value ?? "");
        }
        return fields;
    }
}

/// <summary>
/// Shared wire-value formatting of the request workspace (labels, stage vocabulary,
/// timestamps, source-reference display) — used by the overview rows and the detail
/// workspace alike so every surface renders the §6.10 vocabulary identically.
/// </summary>
public static class RequestViewFormat
{
    /// <summary>Request wire status → localized label (§6.10 vocabulary).</summary>
    public static string StatusLabel(string status) => status switch
    {
        "requested" => Strings.Get("request.statusRequested"),
        "proposed" => Strings.Get("request.statusProposed"),
        "approved" => Strings.Get("request.statusApproved"),
        "completed" => Strings.Get("request.statusCompleted"),
        "failed" => Strings.Get("request.statusFailed"),
        "rejected" => Strings.Get("request.statusRejected"),
        _ => status, // unknown wire value — show it verbatim rather than blank
    };

    /// <summary>Action status chip label — shares the request vocabulary except
    /// `executed` (actions have no `requested`/`completed` state).</summary>
    public static string ActionStatusLabel(string status) => status switch
    {
        "proposed" => Strings.Get("request.statusProposed"),
        "approved" => Strings.Get("request.statusApproved"),
        "executed" => Strings.Get("request.actionExecuted"),
        "failed" => Strings.Get("request.statusFailed"),
        "rejected" => Strings.Get("request.statusRejected"),
        _ => status,
    };

    /// <summary>The §6.10 folder stage a status maps to: 01 queue (requested),
    /// 02 review (proposed), 03 executing (approved), terminal (completed/rejected);
    /// failed keeps its review-stage position (it waits for the manual retry).</summary>
    public static string StageOf(string status) => status switch
    {
        "requested" => "queue",
        "proposed" => "review",
        "approved" => "executing",
        "failed" => "review",
        "completed" or "rejected" => "terminal",
        _ => "queue",
    };

    /// <summary>Stage badge glyph: the §6.10 folder number the status maps to.
    /// Terminal splits by outcome (ui-review SHOULD-1): completed renders a neutral ✓
    /// (archive/done), rejected keeps the red ✗.</summary>
    public static string StageGlyph(string status) => status switch
    {
        "completed" => "✓",
        _ => StageOf(status) switch
        {
            "queue" => "01",
            "review" => "02",
            "executing" => "03",
            "terminal" => "✗",
            _ => "•",
        },
    };

    /// <summary>CSS tone class of the stage badge, mirroring the glyph split:
    /// completed → the neutral archive "done" tone, rejected → the danger-red
    /// "terminal" tone (ui-review SHOULD-1).</summary>
    public static string StageTone(string status) => status switch
    {
        "completed" => "done",
        _ => StageOf(status),
    };

    public static string StageTooltip(string status) =>
        $"{StageOf(status) switch { "queue" => Strings.Get("request.stageQueue"), "review" => Strings.Get("request.stageReview"), "executing" => Strings.Get("request.stageExecuting"), "terminal" => Strings.Get("request.stageTerminal"), _ => Strings.Get("request.stageAll") }} · {StatusLabel(status)}";

    /// <summary>Priority label: title-case of the wire value ("normal" → "Normal").</summary>
    public static string PriorityLabel(string? priority) =>
        string.IsNullOrEmpty(priority)
            ? priority ?? string.Empty
            : char.ToUpperInvariant(priority[0]) + priority[1..];

    /// <summary>Reference display: strips the source-kind prefix when the kind badge
    /// already states it, then snippets — the duplicated prefix just ate display
    /// width. The title attribute keeps the full raw value.</summary>
    public static string SourceRefDisplay(string? sourceKind, string? sourceReference)
    {
        var reference = sourceReference ?? string.Empty;
        var kind = sourceKind;
        if (!string.IsNullOrWhiteSpace(kind) &&
            reference.StartsWith(kind + ":", StringComparison.Ordinal))
        {
            reference = reference[(kind.Length + 1)..];
        }
        // A bare 32-hex externalId (manual intake, graph message ids, …) is display
        // noise at full length — show the first 8 chars; the title tooltip (bound to
        // the full SourceReference on the span) carries the complete value (NIT-4).
        if (IsHexId(reference))
            return reference[..8] + "…";
        // "todo:<32hex>"-style references — a prefix INSIDE the reference (manual todos
        // whose kind badge says something else) — carry the same noise: ellipsize the
        // hex tail the same way, keeping the prefix readable (ui-review NIT-1).
        var colon = reference.IndexOf(':');
        if (colon > 0 && colon < reference.Length - 1 && IsHexId(reference[(colon + 1)..]))
            return reference[..(colon + 1)] + reference[(colon + 1)..(colon + 9)] + "…";
        return Snippet(reference, 40);
    }

    private static bool IsHexId(string value) =>
        value.Length == 32 && value.All(char.IsAsciiHexDigit);

    /// <summary>Formats an ISO-8601 wire timestamp; the raw value renders verbatim
    /// when it does not parse.</summary>
    public static string FormatInstant(string? instant) =>
        DateTimeOffset.TryParse(instant, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
            ? value.ToLocalTime().ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture)
            : instant ?? "";

    public static DateTimeOffset ParseInstant(string? instant) =>
        DateTimeOffset.TryParse(instant, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
            ? value
            : DateTimeOffset.MinValue;

    public static string Snippet(string text, int max)
    {
        var trimmed = text.Replace('\n', ' ').Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..(max - 1)] + "…";
    }

    /// <summary>The ToDo due badge text "d MMM" (current culture); null when unset.</summary>
    public static string? FormatDue(string? due) =>
        DateTimeOffset.TryParse(due, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
            ? value.ToString("d MMM", CultureInfo.CurrentCulture)
            : string.IsNullOrEmpty(due) ? null : due;

    /// <summary>Overdue = not done AND the due calendar day (UTC — the server
    /// normalizes to a UTC date) is in the past (Phase-5 m9 discipline).</summary>
    public static bool IsOverdue(string? due, bool done) =>
        !done &&
        DateTimeOffset.TryParse(due, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value) &&
        value.UtcDateTime.Date < DateTime.UtcNow.Date;

    /// <summary>File-size display (B/KB/MB) — attachment cards.</summary>
    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => FormattableString.Invariant($"{bytes / 1024.0:0.#} KB"),
        _ => FormattableString.Invariant($"{bytes / (1024.0 * 1024.0):0.#} MB"),
    };
}