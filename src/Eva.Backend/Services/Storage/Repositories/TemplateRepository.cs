using Microsoft.Data.Sqlite;

namespace Eva.Backend.Services.Storage;

/// <summary>A prompt template (§5.3). Body supports placeholders: {text}, {screenshot}, {prompt},
/// {worklog}, {wiki_context}.</summary>
public sealed record Template(
    string Id,
    string Name,
    string Body,
    string? ContextRequirements,
    string? Target,
    int SortOrder,
    bool Enabled);

/// <summary>The eight default templates from SPECS §5.3 (all user-editable).</summary>
public static class TemplateDefaults
{
    public static IReadOnlyList<Template> All { get; } =
    [
        new("read-aloud", "Read aloud",
            "Read the following text aloud: {text}",
            "selected text / clipboard / last chat answer", "audio", 1, true),
        new("explain-context", "Explain xxx in this context",
            "Explain {xxx}, grounded in the attachment {screenshot} and recent worklog context {worklog}.",
            "attached screenshot/text + prompt", "chat", 2, true),
        new("wiki-entry", "Create a knowledge entry for LLM wiki",
            "Draft a Markdown knowledge entry from the attached context {screenshot}{text}. " +
            "Use wiki context {wiki_context} for grounding.",
            "attached context", "wiki", 3, true),
        new("todo-entry", "Add a todo list entry",
            "Extract the task from this request and create a todo with at least one suggested next action. " +
            "Request: {prompt} {text}",
            "prompt/attachment", "todo", 4, true),
        new("translate-de", "Translate this to German",
            "Translate the following into German: {text}",
            "selected text / screenshot (OCR)", "chat", 5, true),
        new("extract-text", "Extract the text from the Screenshot",
            "Extract all text from this screenshot as Markdown: {screenshot}",
            "screenshot", "chat", 6, true),
        new("fix-error", "Help me to fix this error",
            "Help me fix this error, using the worklog context {worklog}:\n{error}",
            "error text/screenshot + clipboard/worklog context", "chat", 7, true),
        new("screenshot-todo", "Add this screenshot to my Todo List",
            "Create a todo entry from this screenshot and persist it as a todo attachment: {screenshot}",
            "explicitly captured screenshot", "todo", 8, true),
    ];
}

/// <summary>Template CRUD over the cache `templates` table (§6.7). The vault/settings.json
/// seed remains the durable source; the cache is rebuildable.</summary>
public sealed class TemplateRepository : CacheRepositoryBase
{
    public TemplateRepository(EvaCache cache) : base(cache) { }

    public async Task<IReadOnlyList<Template>> GetAllAsync(bool onlyEnabled = false, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = onlyEnabled
            ? "SELECT id, name, body, context_requirements, target, sort_order, enabled FROM templates " +
              "WHERE enabled = 1 ORDER BY sort_order;"
            : "SELECT id, name, body, context_requirements, target, sort_order, enabled FROM templates ORDER BY sort_order;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<Template>();
        while (await reader.ReadAsync(ct))
        {
            result.Add(new Template(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? 0 : reader.GetInt32(5),
                !reader.IsDBNull(6) && reader.GetInt32(6) != 0));
        }
        return result;
    }

    public async Task<Template?> GetAsync(string id, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, body, context_requirements, target, sort_order, enabled " +
                          "FROM templates WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;
        return new Template(
            reader.GetString(0), reader.GetString(1), reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? 0 : reader.GetInt32(5),
            !reader.IsDBNull(6) && reader.GetInt32(6) != 0);
    }

    public async Task UpsertAsync(Template template, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO templates(id, name, body, context_requirements, target, sort_order, enabled)
            VALUES ($id, $name, $body, $ctx, $target, $sort, $enabled)
            ON CONFLICT(id) DO UPDATE SET
              name = excluded.name, body = excluded.body,
              context_requirements = excluded.context_requirements, target = excluded.target,
              sort_order = excluded.sort_order, enabled = excluded.enabled;
            """;
        cmd.Parameters.AddWithValue("$id", template.Id);
        cmd.Parameters.AddWithValue("$name", template.Name);
        cmd.Parameters.AddWithValue("$body", template.Body);
        cmd.Parameters.AddWithValue("$ctx", (object?)template.ContextRequirements ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$target", (object?)template.Target ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sort", template.SortOrder);
        cmd.Parameters.AddWithValue("$enabled", template.Enabled ? 1 : 0);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM templates WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Seeds the §5.3 defaults if the table is empty (first run / rebuild fallback).</summary>
    public async Task<int> SeedDefaultsIfEmptyAsync(CancellationToken ct = default)
    {
        var existing = await GetAllAsync(ct: ct);
        if (existing.Count > 0)
            return 0;
        foreach (var t in TemplateDefaults.All)
            await UpsertAsync(t, ct);
        return TemplateDefaults.All.Count;
    }
}
