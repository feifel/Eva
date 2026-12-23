using Microsoft.Data.Sqlite;

namespace Eva.Backend.Services.Storage;

/// <summary>Counter cache (counters table, §5.6/§6.7) — last known value + stale indicator.</summary>
public sealed class CountersRepository : CacheRepositoryBase
{
    public CountersRepository(EvaCache cache) : base(cache) { }

    public async Task UpsertAsync(string id, int? value, DateTimeOffset fetchedAt, bool stale, CancellationToken ct = default, string? source = null)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO counters(id, value, fetched_at, stale, source)
            VALUES ($id, $value, $fetched, $stale, $source)
            ON CONFLICT(id) DO UPDATE SET
              value = excluded.value, fetched_at = excluded.fetched_at, stale = excluded.stale, source = excluded.source;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$value", (object?)value ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$fetched", fetchedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$stale", stale ? 1 : 0);
        cmd.Parameters.AddWithValue("$source", (object?)source ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Counter id → the source that produced its cached value.</summary>
    public async Task<IReadOnlyDictionary<string, string>> GetSourcesAsync(CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, source FROM counters WHERE source IS NOT NULL;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new Dictionary<string, string>();
        while (await reader.ReadAsync(ct))
            result[reader.GetString(0)] = reader.GetString(1);
        return result;
    }

    public async Task<IReadOnlyDictionary<string, (int? Value, DateTimeOffset FetchedAt, bool Stale)>> GetAllAsync(CancellationToken ct = default)
    {
        await using var conn = Open();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, value, fetched_at, stale FROM counters;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new Dictionary<string, (int?, DateTimeOffset, bool)>();
        while (await reader.ReadAsync(ct))
        {
            var fetched = DateTimeOffset.TryParse(reader.GetString(2), out var dt) ? dt : DateTimeOffset.MinValue;
            result[reader.GetString(0)] = (
                reader.IsDBNull(1) ? null : reader.GetInt32(1),
                fetched,
                !reader.IsDBNull(3) && reader.GetInt32(3) != 0);
        }
        return result;
    }
}
