using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Eva.Backend.Services.Storage.Vault;

namespace Eva.Backend.Services.Todos;

/// <summary>§5.5: a todo is <c>open</c> or <c>done</c>.</summary>
public enum TodoStatus
{
    Open,
    Done,
}

/// <summary>§5.5/§6.7: where a todo came from.</summary>
public enum TodoSource
{
    Manual,
    Voice,
    Worklog,
    Screenshot,
    Template,
}

/// <summary>§6.8: lifecycle of a proposed action logged onto a todo.</summary>
public enum TodoActionStatus
{
    Pending,
    /// <summary>Wave 5b fix (m1): the todo's OWN request action was approved (stage 03)
    /// but the executor has not booked the outcome yet — it must NOT read as
    /// <see cref="Pending"/> (the ToDo band's "Do it" 409s on approved actions). A
    /// projection-only state: the facade maps it from the pipeline, the legacy stores
    /// never carry it (their parsers stay as they were).</summary>
    Approved,
    Executed,
    Failed,
    Rejected,
}

/// <summary>
/// Input caps (§9: local API, input limits; the TODO tab rewrites the whole durable
/// file per edit, so oversized fields would degrade the vault).
/// </summary>
public static class TodoLimits
{
    public const int MaxTitleLength = 2 * 1024;
    public const int MaxBodyLength = 8 * 1024;
    public const int MaxProjectLength = 1024;

    public const int MaxActionHandlerLength = 128;
    public const int MaxActionTitleLength = MaxTitleLength;
    public const int MaxActionBodyLength = MaxBodyLength;
    public const int MaxActionContextLength = MaxBodyLength;

    public const int MaxAttachmentKindLength = 64;
    public const int MaxAttachmentMimeTypeLength = 128;
    public const int MaxAttachmentNameLength = 256;

    /// <summary>Upper bound of logged actions per todo — keeps the durable file bounded.</summary>
    public const int MaxActionsPerTodo = 100;
}

/// <summary>
/// Wire vocabulary + lenient parsing for the enum-like string fields. Parsers throw
/// <see cref="ArgumentException"/> with a human-readable message on invalid input —
/// endpoints map that to 400.
/// </summary>
public static class TodoVocabulary
{
    public static readonly IReadOnlyList<string> Sources =
        ["manual", "voice", "worklog", "screenshot", "template"];

    public static string ToWire(TodoStatus status) =>
        status == TodoStatus.Done ? "done" : "open";

    public static string ToWire(TodoSource source) => source switch
    {
        TodoSource.Voice => "voice",
        TodoSource.Worklog => "worklog",
        TodoSource.Screenshot => "screenshot",
        TodoSource.Template => "template",
        _ => "manual",
    };

    public static string ToWire(TodoActionStatus status) => status switch
    {
        TodoActionStatus.Approved => "approved",
        TodoActionStatus.Executed => "executed",
        TodoActionStatus.Failed => "failed",
        TodoActionStatus.Rejected => "rejected",
        _ => "pending",
    };

    public static TodoStatus ParseStatus(string value) =>
        value.Trim().ToLowerInvariant() switch
        {
            "open" => TodoStatus.Open,
            "done" => TodoStatus.Done,
            _ => throw new ArgumentException("status must be 'open' or 'done'"),
        };

    public static TodoSource ParseSource(string value) =>
        value.Trim().ToLowerInvariant() switch
        {
            "manual" => TodoSource.Manual,
            "voice" => TodoSource.Voice,
            "worklog" => TodoSource.Worklog,
            "screenshot" => TodoSource.Screenshot,
            "template" => TodoSource.Template,
            _ => throw new ArgumentException(
                $"source must be one of: {string.Join(", ", Sources)}"),
        };

    public static TodoActionStatus ParseActionStatus(string value) =>
        value.Trim().ToLowerInvariant() switch
        {
            "pending" => TodoActionStatus.Pending,
            "executed" => TodoActionStatus.Executed,
            "failed" => TodoActionStatus.Failed,
            "rejected" => TodoActionStatus.Rejected,
            _ => throw new ArgumentException(
                "action status must be one of: pending, executed, failed, rejected"),
        };

    /// <summary>Lenient variant for parsing durable records (false instead of throw).</summary>
    public static bool TryParseActionStatus(string? value, out TodoActionStatus status)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "pending": status = TodoActionStatus.Pending; return true;
            case "executed": status = TodoActionStatus.Executed; return true;
            case "failed": status = TodoActionStatus.Failed; return true;
            case "rejected": status = TodoActionStatus.Rejected; return true;
            default: status = TodoActionStatus.Pending; return false;
        }
    }

    /// <summary>
    /// Normalizes a due value to an ISO date (<c>yyyy-MM-dd</c>, UTC): accepts a
    /// date-only string or a full ISO-8601 timestamp. Null/empty → null (no due /
    /// clear). Invalid → <see cref="ArgumentException"/>.
    /// </summary>
    public static string? NormalizeDue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        if (DateOnly.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var timestamp))
            return timestamp.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        throw new ArgumentException("due must be an ISO-8601 date (e.g. 2026-12-25)");
    }
}

/// <summary>
/// Attachment METADATA of a todo (§5.5 "attachment (if any)", §6.1: image bytes are
/// never persisted — only kind/mime/size/name are recorded, like chat attachments).
/// </summary>
public sealed record TodoAttachment(string Kind, string? MimeType, long SizeBytes, string? Name);

/// <summary>
/// One proposed/executed action logged onto a todo (§6.8). Persisted as an entry of
/// the durable vault record's <c>actions:</c> frontmatter list; the cache mirror is
/// the <c>todo_actions</c> table. Unit 1a persists actions; Unit 1b executes them.
/// </summary>
public sealed record TodoActionRecord(
    string Id,
    string HandlerId,
    string? Title,
    string? Body,
    string? Context,
    TodoActionStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExecutedAt,
    string? OutcomeText,
    string? Error,
    string? ConversationId)
{
    public TodoActionRecord WithStatus(
        TodoActionStatus status,
        DateTimeOffset? executedAt,
        string? outcomeText,
        string? error) =>
        this with { Status = status, ExecutedAt = executedAt, OutcomeText = outcomeText, Error = error };
}

/// <summary>
/// A durable todo (§6.7: one Markdown + YAML frontmatter file per todo under
/// <c>todos/</c> in the Git vault — the vault is the source of truth).
/// </summary>
public sealed record TodoRecord(
    string Id,
    string Title,
    string? Body,
    TodoStatus Status,
    string? Due,
    TodoSource Source,
    string? Project,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    TodoAttachment? Attachment,
    IReadOnlyList<TodoActionRecord> Actions);

/// <summary>Validated input of a quick-add (POST /api/todos).</summary>
public sealed record TodoCreateInput(
    string Title,
    string? Body = null,
    TodoSource? Source = null,
    string? Project = null,
    string? Due = null,
    TodoAttachment? Attachment = null);

/// <summary>
/// Validated input of a user edit (PATCH /api/todos/{id}) — user-editable fields only
/// (§6.7 user-owned partition; id/timestamps/source/attachment are Eva-owned).
/// Field semantics: <c>null</c> = leave unchanged; <c>""</c> = clear (body/due/project).
/// </summary>
public sealed record TodoPatchInput(
    string? Title = null,
    string? Body = null,
    string? Due = null,
    TodoStatus? Status = null,
    string? Project = null);

/// <summary>
/// Input of a new proposed action (Unit 1b seam: proposals arrive here before the
/// action-handler registry executes them). <paramref name="Id"/> is optional — the
/// service generates one when absent; callers that need to know the id up front
/// (the attach endpoint returns the created action) pass it.
/// </summary>
public sealed record NewTodoAction(
    string HandlerId,
    string? Title = null,
    string? Body = null,
    string? Context = null,
    string? ConversationId = null,
    string? Id = null);

/// <summary>One action-status update inside a batched outcome write (scheduler sweep).</summary>
public sealed record ActionOutcomeUpdate(
    string ActionId,
    TodoActionStatus Status,
    string? OutcomeText,
    string? Error);

/// <summary>
/// Serialization of the <c>actions:</c> frontmatter entry — a JSON flow sequence
/// (valid YAML, one physical line, every string escaped by System.Text.Json). The
/// durable file stays human-editable; the cache rebuild imports the same shape.
/// </summary>
public static class TodoFrontmatter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Deserializes the actions list. Tolerant by contract: a corrupt or unreadable
    /// list yields NO actions (the todo record itself still imports — the cache never
    /// sinks the durable record, §6.7). Entries missing id/handler are skipped.
    /// </summary>
    public static IReadOnlyList<TodoActionRecord> ParseActions(string json)
    {
        List<JsonTodoAction>? entries;
        try
        {
            entries = JsonSerializer.Deserialize<List<JsonTodoAction>>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return [];
        }

        if (entries is null)
            return [];

        var result = new List<TodoActionRecord>(entries.Count);
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Id) || string.IsNullOrWhiteSpace(entry.HandlerId))
                continue;
            if (!TodoVocabulary.TryParseActionStatus(entry.Status, out var status))
                continue;

            result.Add(new TodoActionRecord(
                entry.Id,
                entry.HandlerId,
                entry.Title,
                entry.Body,
                entry.Context,
                status,
                ParseTimestamp(entry.CreatedAt) ?? DateTimeOffset.MinValue,
                ParseTimestamp(entry.ExecutedAt),
                entry.OutcomeText,
                entry.Error,
                entry.ConversationId));
        }
        return result;
    }

    /// <summary>Serializes the actions list to the frontmatter value (compact JSON flow).</summary>
    public static string SerializeActions(IReadOnlyList<TodoActionRecord> actions)
    {
        if (actions.Count == 0)
            return "[]";

        var entries = actions.Select(a => new JsonTodoAction
        {
            Id = a.Id,
            HandlerId = a.HandlerId,
            Title = a.Title,
            Body = a.Body,
            Context = a.Context,
            Status = TodoVocabulary.ToWire(a.Status),
            CreatedAt = a.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
            ExecutedAt = a.ExecutedAt?.ToString("O", CultureInfo.InvariantCulture),
            OutcomeText = a.OutcomeText,
            Error = a.Error,
            ConversationId = a.ConversationId,
        });
        return JsonSerializer.Serialize(entries, JsonOptions);
    }

    private static DateTimeOffset? ParseTimestamp(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : null;

    private sealed class JsonTodoAction
    {
        public string? Id { get; set; }
        public string? HandlerId { get; set; }
        public string? Title { get; set; }
        public string? Body { get; set; }
        public string? Context { get; set; }
        public string? Status { get; set; }
        public string? CreatedAt { get; set; }
        public string? ExecutedAt { get; set; }
        public string? OutcomeText { get; set; }
        public string? Error { get; set; }
        public string? ConversationId { get; set; }
    }
}

/// <summary>
/// The <c>todos</c> config section (§6.9): confirmation phrases + reminder tick.
/// MockProvider discipline (§13): every default keeps the app fully runnable
/// without models — the confirmation phrase list and the 30 s sweep need no config.
/// <list type="bullet">
///   <item><c>todos:confirmationPhrases</c> — chat messages that confirm a pending
///     action ("ok, please do this", §5.5). Case-insensitive, punctuation-tolerant;
///     the list stays in config so §10 i18n never forks the behavior (EN + DE
///     defaults ship together).</item>
///   <item><c>todos:reminderTickSeconds</c> — reminder sweep interval; default 30 s.</item>
/// </list>
/// </summary>
public sealed record TodosOptions
{
    /// <summary>Default confirmation phrases — English first, German second (§10: EN
    /// default, DE optional; BOTH ship so a German "bitte mach das" works out of
    /// the box without a locale switch). Matching is punctuation-tolerant
    /// (<see cref="Chat.ChatConfirmation"/> normalizes), so comma variants collapse.</summary>
    public static readonly IReadOnlyList<string> DefaultConfirmationPhrases =
    [
        "ok, please do this",
        "ok, bitte mach das",
        "bitte mach das",
    ];

    public const int DefaultReminderTickSeconds = 30;

    public IReadOnlyList<string> ConfirmationPhrases { get; init; } = DefaultConfirmationPhrases;
    public int ReminderTickSeconds { get; init; } = DefaultReminderTickSeconds;

    public static TodosOptions Bind(Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        var options = new TodosOptions();
        var section = configuration.GetSection("todos");

        var phrases = section.GetSection("confirmationPhrases").GetChildren()
            .Select(c => c.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v!.Trim())
            .ToList();
        if (phrases.Count > 0)
            options = options with { ConfirmationPhrases = phrases };

        if (int.TryParse(section["reminderTickSeconds"], out var tick) && tick is > 0 and <= 3600)
            options = options with { ReminderTickSeconds = tick };

        return options;
    }
}

/// <summary>
/// The action <c>context</c> payload: a FLAT JSON object with scalar (string/number/
/// boolean) values, stored as canonical JSON text inside the durable record. Handlers
/// read only the keys they know (<c>dueAt</c>, <c>url</c>, <c>text</c>, <c>todoId</c>,
/// …); the shape is validated at attach time (the API rejects non-objects, null and
/// nested values with 400) and parsed tolerantly at execution time (a corrupt context
/// degrades to "no keys" — the handler reports the missing key as a failed outcome,
/// never an exception).
/// </summary>
public static class TodoActionContext
{
    /// <summary>
    /// Normalizes attach-time input: a JSON object with scalar values → canonical
    /// JSON text; <c>null</c>/empty → null. Throws <see cref="ArgumentException"/>
    /// on non-objects, null values and nested objects/arrays (endpoints map to 400).
    /// </summary>
    public static string? Normalize(System.Text.Json.JsonElement? element)
    {
        if (element is null)
            return null;
        if (element.Value.ValueKind != System.Text.Json.JsonValueKind.Object)
            throw new ArgumentException("context must be a JSON object of scalar values");

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in element.Value.EnumerateObject())
        {
            values[property.Name] = property.Value.ValueKind switch
            {
                System.Text.Json.JsonValueKind.String => property.Value.GetString() ?? string.Empty,
                System.Text.Json.JsonValueKind.Number or
                System.Text.Json.JsonValueKind.True or
                System.Text.Json.JsonValueKind.False => property.Value.GetRawText(),
                _ => throw new ArgumentException(
                    $"context value '{property.Name}' must be a string, number or boolean — null and nested structures are not allowed"),
            };
        }

        return System.Text.Json.JsonSerializer.Serialize(values);
    }

    /// <summary>Tolerant parse of a stored context (corrupt/unparseable → empty).</summary>
    public static IReadOnlyDictionary<string, string> Parse(string? context)
    {
        if (string.IsNullOrWhiteSpace(context))
            return Empty;

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(context);
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
                return Empty;

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                values[property.Name] = property.Value.ValueKind switch
                {
                    System.Text.Json.JsonValueKind.String => property.Value.GetString() ?? string.Empty,
                    System.Text.Json.JsonValueKind.Number or
                    System.Text.Json.JsonValueKind.True or
                    System.Text.Json.JsonValueKind.False => property.Value.GetRawText(),
                    _ => string.Empty, // nested junk — present but unusable
                };
            }
            return values;
        }
        catch (System.Text.Json.JsonException)
        {
            return Empty;
        }
    }

    public static bool TryGet(IReadOnlyDictionary<string, string> context, string key, out string value)
    {
        if (context.TryGetValue(key, out var found) && !string.IsNullOrWhiteSpace(found))
        {
            value = found.Trim();
            return true;
        }
        value = string.Empty;
        return false;
    }

    /// <summary>
    /// Parses the reminder <c>dueAt</c> key as an ISO-8601 timestamp. False when the
    /// key is absent or unparseable (the caller treats that as "not schedulable").
    /// </summary>
    public static bool TryGetDueAt(string? context, out DateTimeOffset dueAt) =>
        TryGetDueAt(Parse(context), out dueAt);

    /// <summary>Dictionary variant — handlers work on the already-parsed context.</summary>
    public static bool TryGetDueAt(IReadOnlyDictionary<string, string> context, out DateTimeOffset dueAt)
    {
        dueAt = default;
        if (!TryGet(context, "dueAt", out var raw))
            return false;

        return DateTimeOffset.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out dueAt);
    }

    /// <summary>Canonical JSON text of a context dictionary (proposal service attach path).</summary>
    public static string Serialize(IReadOnlyDictionary<string, string> values) =>
        System.Text.Json.JsonSerializer.Serialize(values);

    private static readonly IReadOnlyDictionary<string, string> Empty =
        new Dictionary<string, string>(StringComparer.Ordinal);
}