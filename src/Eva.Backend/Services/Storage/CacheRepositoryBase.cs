using Microsoft.Data.Sqlite;

namespace Eva.Backend.Services.Storage;

/// <summary>Base for cache repositories — all operate on the rebuildable SQLite cache (§6.7).</summary>
public abstract class CacheRepositoryBase
{
    protected readonly EvaCache Cache;

    protected CacheRepositoryBase(EvaCache cache) => Cache = cache;

    protected SqliteConnection Open() => Cache.CreateConnection();
}
