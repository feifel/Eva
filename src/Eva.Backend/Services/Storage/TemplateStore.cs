using System.Text.Json;
using Eva.Backend.Services.Storage.Vault;

namespace Eva.Backend.Services.Storage;

/// <summary>
/// Template CRUD with durable vault persistence (§5.3 + §6.7).
///
/// Vault layout decision: ONE JSON FILE PER TEMPLATE at `templates/&lt;id&gt;.json`
/// (same one-file-per-record rationale as §6.7's wiki/todos: bounded user edits and
/// Git conflicts). The SQLite `templates` table remains the rebuildable cache; the
/// vault file is the durable source and `VaultCacheBuilder` imports it on rebuild.
/// Saving = commit (§6.8 pattern used for todos/wiki).
/// </summary>
public sealed class TemplateStore
{
    private static readonly JsonSerializerOptions VaultJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly TemplateRepository _repository;
    private readonly VaultStore _vault;

    public TemplateStore(TemplateRepository repository, VaultStore vault)
    {
        _repository = repository;
        _vault = vault;
    }

    public static string VaultPath(string id) => $"templates/{id}.json";

    // -- cache reads (state endpoint, lists) -----------------------------------------

    public Task<IReadOnlyList<Template>> GetAllAsync(bool onlyEnabled = false, CancellationToken ct = default) =>
        _repository.GetAllAsync(onlyEnabled, ct);

    public Task<Template?> GetAsync(string id, CancellationToken ct = default) =>
        _repository.GetAsync(id, ct);

    // -- durable writes ----------------------------------------------------------------

    public async Task<Template> CreateAsync(Template template, CancellationToken ct = default)
    {
        await _repository.UpsertAsync(template, ct);
        await WriteToVaultAsync(template, $"templates: create {template.Id}", ct);
        return template;
    }

    public async Task UpdateAsync(Template template, CancellationToken ct = default)
    {
        await _repository.UpsertAsync(template, ct);
        await WriteToVaultAsync(template, $"templates: update {template.Id}", ct);
    }

    public async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        await _repository.DeleteAsync(id, ct);
        try
        {
            await _vault.DeleteRecordAsync(VaultPath(id), $"templates: delete {id}", ct);
        }
        catch (VaultException)
        {
            // No vault file (e.g. record predates this layout) — cache delete suffices.
        }
    }

    /// <summary>
    /// Seeds the §5.3 defaults into vault AND cache when neither has templates.
    /// Returns the number seeded (0 when templates already exist anywhere).
    /// </summary>
    public async Task<int> SeedDefaultsAsync(CancellationToken ct = default)
    {
        var existing = await _repository.GetAllAsync(ct: ct);
        if (existing.Count > 0)
            return 0;
        if (HasVaultTemplates())
            return 0; // vault is the source; the rebuild import will fill the cache

        foreach (var template in TemplateDefaults.All)
        {
            await WriteToVaultAsync(template, $"templates: seed default '{template.Id}'", ct);
            await _repository.UpsertAsync(template, ct);
        }
        return TemplateDefaults.All.Count;
    }

    public bool HasVaultTemplates()
    {
        var dir = Path.Combine(_vault.RootPath, "templates");
        return Directory.Exists(dir) &&
               Directory.EnumerateFiles(dir, "*.json", SearchOption.AllDirectories).Any();
    }

    /// <summary>Imports all vault template files into the cache (rebuild path).</summary>
    public async Task<int> ImportFromVaultAsync(CancellationToken ct = default)
    {
        var dir = Path.Combine(_vault.RootPath, "templates");
        if (!Directory.Exists(dir))
            return 0;

        var count = 0;
        foreach (var file in Directory.EnumerateFiles(dir, "*.json", SearchOption.AllDirectories))
        {
            Template? template;
            try
            {
                template = JsonSerializer.Deserialize<Template>(await File.ReadAllTextAsync(file, ct), VaultJson);
            }
            catch (JsonException)
            {
                continue;
            }
            if (template is null)
                continue;
            await _repository.UpsertAsync(template, ct);
            count++;
        }
        return count;
    }

    private async Task WriteToVaultAsync(Template template, string commitMessage, CancellationToken ct)
    {
        await _vault.WriteRecordAsync(
            VaultPath(template.Id),
            JsonSerializer.Serialize(template, VaultJson),
            commitMessage,
            ct: ct);
    }
}
