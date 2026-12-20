using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Eva.Backend.Services.Storage.Vault;

/// <summary>Per-record source hashes for stale/external-change detection (§6.7 cache artifact).</summary>
public interface IRecordHashStore
{
    Task<string?> GetAsync(string path, CancellationToken ct = default);
    Task SetAsync(string path, string hash, CancellationToken ct = default);
    Task DeleteAsync(string path, CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, string>> GetAllAsync(CancellationToken ct = default);
}

public static class RecordHashing
{
    public static string Compute(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
}

/// <summary>Backed by the cache `record_hashes` table (rebuilt together with the cache).</summary>
public sealed class SqliteRecordHashStore(EvaCache cache) : IRecordHashStore
{
    public async Task<string?> GetAsync(string path, CancellationToken ct = default)
    {
        await using var conn = cache.CreateConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT hash FROM record_hashes WHERE path = $path;";
        cmd.Parameters.AddWithValue("$path", path);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    public async Task SetAsync(string path, string hash, CancellationToken ct = default)
    {
        await using var conn = cache.CreateConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO record_hashes(path, hash, updated_at) VALUES ($path, $hash, $now)
            ON CONFLICT(path) DO UPDATE SET hash = excluded.hash, updated_at = excluded.updated_at;
            """;
        cmd.Parameters.AddWithValue("$path", path);
        cmd.Parameters.AddWithValue("$hash", hash);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task DeleteAsync(string path, CancellationToken ct = default)
    {
        await using var conn = cache.CreateConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM record_hashes WHERE path = $path;";
        cmd.Parameters.AddWithValue("$path", path);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyDictionary<string, string>> GetAllAsync(CancellationToken ct = default)
    {
        await using var conn = cache.CreateConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT path, hash FROM record_hashes;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new Dictionary<string, string>();
        while (await reader.ReadAsync(ct))
            result[reader.GetString(0)] = reader.GetString(1);
        return result;
    }
}

/// <summary>For unit tests / standalone vault usage without a cache DB.</summary>
public sealed class InMemoryRecordHashStore : IRecordHashStore
{
    private readonly Dictionary<string, string> _hashes = new();

    public Task<string?> GetAsync(string path, CancellationToken ct = default) =>
        Task.FromResult(_hashes.GetValueOrDefault(path));

    public Task SetAsync(string path, string hash, CancellationToken ct = default)
    {
        _hashes[path] = hash;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string path, CancellationToken ct = default)
    {
        _hashes.Remove(path);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<string, string>> GetAllAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(_hashes));
}
