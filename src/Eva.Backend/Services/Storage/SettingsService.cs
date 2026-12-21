using System.Text.Json;
using Eva.Backend.Services.Storage.Vault;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Storage;

/// <summary>
/// Settings persistence (§6.9 + §6.7): the `settings` table is the runtime store; a subset
/// of runtime keys is mirrored into the user config.json (the non-vault-capable keys the
/// host reads at startup, e.g. port/vaultPath). The merged settings are ALSO written
/// durably to the Git vault (`settings/settings.json`) so a cache rebuild restores them
/// (§6.7 single-source-of-truth). Secrets never live here — they belong to the platform
/// credential store (§9).
/// </summary>
public sealed class SettingsService
{
    /// <summary>Keys mirrored to the user config.json (host-level runtime config).</summary>
    public static readonly IReadOnlySet<string> ConfigFileKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "port", "vaultPath", "language", "theme", "llmProvider", "sttLanguage", "ttsVoice",
    };

    public const string VaultSettingsPath = "settings/settings.json";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly SettingsRepository _repository;
    private readonly EvaPaths _paths;
    private readonly VaultStore _vault;
    private readonly ILogger<SettingsService> _logger;

    public SettingsService(
        SettingsRepository repository,
        EvaPaths paths,
        VaultStore vault,
        ILogger<SettingsService>? logger = null)
    {
        _repository = repository;
        _paths = paths;
        _vault = vault;
        _logger = logger ?? NullLogger<SettingsService>.Instance;
    }

    /// <summary>Merged view: defaults (if provided) ← config.json ← settings table.</summary>
    public async Task<Dictionary<string, string>> GetAllAsync(
        IReadOnlyDictionary<string, string>? defaults = null, CancellationToken ct = default)
    {
        var merged = new Dictionary<string, string>(defaults ?? new Dictionary<string, string>());

        foreach (var (key, value) in TryReadUserConfig(_paths.UserConfigPath, _logger))
            merged[key] = value;

        foreach (var (key, value) in await _repository.GetAllAsync(ct))
            merged[key] = value;

        return merged;
    }

    /// <summary>Persists all keys to the settings table, mirrors config-file keys to
    /// config.json and writes the merged result durably to the vault.</summary>
    public async Task<Dictionary<string, string>> UpdateAsync(
        IReadOnlyDictionary<string, string> updates, CancellationToken ct = default)
    {
        await _repository.UpsertManyAsync(updates, ct);

        var fileKeys = updates.Where(kvp => ConfigFileKeys.Contains(kvp.Key)).ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
        if (fileKeys.Count > 0)
            WriteConfigFile(fileKeys);

        var merged = await GetAllAsync(ct: ct);

        // Durable copy in the vault — the cache is rebuildable, settings.json is not.
        try
        {
            await _vault.WriteRecordAsync(
                VaultSettingsPath,
                JsonSerializer.Serialize(merged, JsonOptions),
                "settings: update",
                ct: ct);
        }
        catch (Exception ex)
        {
            // A vault failure must not invalidate the runtime settings (§6.7).
            _logger.LogWarning(ex, "Could not persist settings to vault {Path}", VaultSettingsPath);
        }

        return merged;
    }

    /// <summary>Reads a user config.json into a string dictionary; empty when
    /// missing/invalid/unreadable (a broken user config must never brick startup or
    /// request handling — same posture as ShellConfig.Resolve).</summary>
    public static IReadOnlyDictionary<string, string> TryReadUserConfig(string path, ILogger? logger = null)
    {
        try
        {
            if (!File.Exists(path))
                return new Dictionary<string, string>();
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return new Dictionary<string, string>();
            var result = new Dictionary<string, string>();
            foreach (var prop in doc.RootElement.EnumerateObject())
                result[prop.Name] = prop.Value.ToString();
            return result;
        }
        catch (Exception ex)
        {
            // JsonException (corrupt file) AND IOException/UnauthorizedAccessException
            // (locked/ACL-denied file) — everything falls back to an empty overlay.
            logger?.LogWarning(ex, "Could not read user config {Path} — ignoring it", path);
            return new Dictionary<string, string>();
        }
    }

    private void WriteConfigFile(IReadOnlyDictionary<string, string> keys)
    {
        try
        {
            var existing = new Dictionary<string, object>();
            if (File.Exists(_paths.UserConfigPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(_paths.UserConfigPath));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    foreach (var prop in doc.RootElement.EnumerateObject())
                        existing[prop.Name] = prop.Value.Clone();
            }
            foreach (var (key, value) in keys)
                existing[key] = value;

            Directory.CreateDirectory(_paths.ConfigDir);
            var tmp = _paths.UserConfigPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(existing, JsonOptions));
            File.Move(tmp, _paths.UserConfigPath, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not write user config {Path}", _paths.UserConfigPath);
        }
    }
}
