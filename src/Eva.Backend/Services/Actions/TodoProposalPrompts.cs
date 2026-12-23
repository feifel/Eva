using Eva.Backend.Services.Todos;

namespace Eva.Backend.Services.Actions;

/// <summary>
/// The proposal prompt + strict JSON parser for <see cref="TodoProposalService"/> —
/// the same defensive-parser discipline as the §6.1 vision parser
/// (<see cref="Services.Vision.VisionResponseParser"/>): code fences are stripped,
/// EVERY deviation from the schema (non-JSON, missing keys, unknown handler id,
/// invalid dueAt, oversized context) raises <see cref="ProposalException"/> and the
/// caller falls back to the deterministic proposal — a todo NEVER ends up with zero
/// suggestions (§5.5: "every todo shows at least one AI-proposed next action").
/// </summary>
public static class TodoProposalPrompts
{
    /// <summary>
    /// Machine-readable marker on the first prompt line. <see cref="Llm.MockLlmProvider"/>
    /// dispatches on it to answer proposal requests with a deterministic, todo-aware
    /// JSON proposal (tests + demos run the whole pipeline without a model, §13) —
    /// ordinary chat turns never contain it, so chat behavior is untouched.
    /// </summary>
    public const string RequestMarker = "EVA-TODO-PROPOSAL-REQUEST";

    /// <summary>Builds the proposal request for one todo (temperature 0 on the caller side).</summary>
    public static string Build(TodoRecord todo, bool mailDraft = false, bool teamsDraft = false)
    {
        var body = string.IsNullOrWhiteSpace(todo.Body) ? "-" : todo.Body.Trim();
        var due = string.IsNullOrWhiteSpace(todo.Due) ? "-" : todo.Due;
        var project = string.IsNullOrWhiteSpace(todo.Project) ? "-" : todo.Project;

        return RequestMarker + "\n" +
               "Propose up to 3 concrete next actions for this todo. Prefer actions that move it forward.\n" +
               "\n" +
               "todo.title: " + todo.Title + "\n" +
               "todo.body: " + body + "\n" +
               "todo.due: " + due + "\n" +
               "todo.project: " + project + "\n" +
               "\n" +
               "Return ONLY a JSON object (no commentary, no code fence):\n" +
               "{\"proposals\":[{\"handler\":\"<id>\",\"title\":\"<short imperative title>\"," +
               "\"body\":\"<optional details>\",\"context\":{\"<key>\":\"<value>\"}}]}\n" +
               "\n" +
               "Handler ids and their required context:\n" +
               "- todo.create — create a todo (context: title, body, project, due — all optional)\n" +
               "- todo.schedule_reminder — REMINDER: context.dueAt is REQUIRED (ISO-8601 timestamp)\n" +
               "- wiki.create_entry — draft a wiki entry (title/body; context.tags comma-separated is optional)\n" +
               "- text.copy — copy text (context.text usually = the todo title or a summary)\n" +
               "- url.open — open a link (context.url REQUIRED, http/https only)\n" +
               (mailDraft ? "- mail.draft — save an e-mail draft, never sent (title = subject; context.to only addresses written in the todo)\n" : "") +
               (teamsDraft ? "- teams.draft — prefill a Teams chat, never sent (context.to REQUIRED, only addresses written in the todo)\n" : "") +
               "\n" +
               "Rules:\n" +
               "- context values are STRINGS only.\n" +
               "- titles are short and imperative (max 2000 characters).\n" +
               "- never propose an action that needs credentials or sends anything automatically.\n";
    }
}

/// <summary>Raised on ANY schema violation of an LLM proposal answer → deterministic fallback.</summary>
public sealed class ProposalException(string message) : Exception(message);

/// <summary>One proposed action (handler + display fields + context).</summary>
public sealed record ProposedAction(
    string HandlerId,
    string? Title,
    string? Body,
    IReadOnlyDictionary<string, string>? Context);

/// <summary>
/// Strict parser for the proposal JSON. Throws <see cref="ProposalException"/> on any
/// violation — the caller turns that into the deterministic fallback (due date →
/// <c>todo.schedule_reminder</c>, else <c>text.copy</c> of title+body).
/// </summary>
public static class TodoProposalParser
{
    public static IReadOnlyList<ProposedAction> Parse(string content)
    {
        var text = Eva.Backend.Services.Vision.VisionResponseParser.StripCodeFence(content);

        System.Text.Json.Nodes.JsonNode? root;
        try
        {
            root = System.Text.Json.Nodes.JsonNode.Parse(text);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new ProposalException($"proposal model did not return a JSON object: {Snippet(ex.Message)}");
        }

        if (root is not System.Text.Json.Nodes.JsonObject obj ||
            obj["proposals"] is not System.Text.Json.Nodes.JsonArray proposals)
            throw new ProposalException("proposal model returned a shape other than {\"proposals\": [...]}");

        if (proposals.Count == 0)
            throw new ProposalException("proposal model returned an empty proposals list");

        var result = new List<ProposedAction>();
        foreach (var node in proposals.OfType<System.Text.Json.Nodes.JsonNode>())
        {
            if (node is not System.Text.Json.Nodes.JsonObject entry)
                throw new ProposalException("a proposal entry is not a JSON object");

            result.Add(ParseEntry(entry));
            if (result.Count >= TodoProposalService.MaxProposals)
                break; // surplus entries are truncated, not an error
        }

        return result;
    }

    private static ProposedAction ParseEntry(System.Text.Json.Nodes.JsonObject entry)
    {
        // -- handler (required, must be a REGISTERED v1 id) ---------------------------------
        if (entry["handler"] is not System.Text.Json.Nodes.JsonValue handlerNode ||
            !handlerNode.TryGetValue<string>(out var handlerRaw) ||
            !ActionHandlerIds.IsKnown(handlerRaw.Trim()))
            throw new ProposalException(
                $"proposal handler is missing or unknown (registered: {string.Join(", ", ActionHandlerIds.V1)})");

        // -- title (required, non-empty, capped) ----------------------------------------------
        if (entry["title"] is not System.Text.Json.Nodes.JsonValue titleNode ||
            !titleNode.TryGetValue<string>(out var titleRaw) ||
            string.IsNullOrWhiteSpace(titleRaw))
            throw new ProposalException("a proposal is missing a non-empty title");
        titleRaw = titleRaw.Trim();
        if (titleRaw.Length > TodoLimits.MaxActionTitleLength)
            throw new ProposalException("a proposal title exceeds the size limit");

        // -- body (optional, string or null, capped) ------------------------------------------
        string? body = null;
        if (entry["body"] is { } bodyNode && bodyNode is not null)
        {
            if (bodyNode is not System.Text.Json.Nodes.JsonValue bodyValue ||
                !bodyValue.TryGetValue<string>(out var bodyRaw))
                throw new ProposalException("a proposal body must be a string or null");
            body = string.IsNullOrWhiteSpace(bodyRaw) ? null : bodyRaw.Trim();
            if (body is { Length: > 4 } && body.Length > TodoLimits.MaxActionBodyLength)
                throw new ProposalException("a proposal body exceeds the size limit");
        }

        // -- context (optional object of scalar values) ---------------------------------------
        IReadOnlyDictionary<string, string>? context = null;
        if (entry["context"] is { } contextNode && contextNode is not null)
        {
            if (contextNode is not System.Text.Json.Nodes.JsonObject contextObj)
                throw new ProposalException("a proposal context must be a JSON object");

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in contextObj)
            {
                if (property.Value is null)
                    throw new ProposalException($"proposal context value '{property.Key}' is null");
                if (property.Value is not System.Text.Json.Nodes.JsonValue value)
                    throw new ProposalException(
                        $"proposal context value '{property.Key}' must be a string, number or boolean");

                values[property.Key] = value.TryGetValue<string>(out var s)
                    ? s
                    : value.TryGetValue<double>(out var d)
                        ? d.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        : value.TryGetValue<bool>(out var b)
                            ? (b ? "true" : "false")
                            : throw new ProposalException(
                                $"proposal context value '{property.Key}' must be a string, number or boolean");
            }

            var serialized = TodoActionContext.Serialize(values);
            if (serialized.Length > TodoLimits.MaxActionContextLength)
                throw new ProposalException("a proposal context exceeds the size limit");
            context = values;
        }

        // -- handler-specific required keys (validated HERE so a bad LLM answer falls back
        //    instead of attaching an action that could never fire) ---------------------------
        if (handlerRaw.Trim().Equals(ActionHandlerIds.TodoScheduleReminder, StringComparison.OrdinalIgnoreCase) &&
            (context is null || !TodoActionContext.TryGet(context, "dueAt", out var dueAtRaw) ||
             !System.DateTimeOffset.TryParse(dueAtRaw, System.Globalization.CultureInfo.InvariantCulture,
                 System.Globalization.DateTimeStyles.RoundtripKind, out _)))
            throw new ProposalException("a reminder proposal needs a valid context.dueAt (ISO-8601 timestamp)");

        if (handlerRaw.Trim().Equals(ActionHandlerIds.UrlOpen, StringComparison.OrdinalIgnoreCase) &&
            (context is null || !TodoActionContext.TryGet(context, "url", out var urlRaw) ||
             !Uri.TryCreate(urlRaw, UriKind.Absolute, out var parsed) ||
             (!parsed.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
              !parsed.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))))
            throw new ProposalException("a url.open proposal needs a valid context.url (http/https)");

        return new ProposedAction(handlerRaw.Trim(), titleRaw, body, context);
    }

    private static string Snippet(string s)
    {
        s = s.Trim();
        return s.Length <= 200 ? s : string.Concat(s.AsSpan(0, 200), "…");
    }
}
