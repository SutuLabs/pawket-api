using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;

namespace WalletServer.Helpers;

/// <summary>Bounded, process-local cache of immutable coin query snapshots.</summary>
public sealed class CoinSnapshotCache : IDisposable
{
    public const long CapacityBytes = 500L * 1024 * 1024;
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = CapacityBytes });
    private readonly ConcurrentDictionary<string, Lazy<ChiaCoinStore.PageRow[]>> builds = new();

    public bool TryGet(string key, out ChiaCoinStore.PageRow[] rows)
    {
        if (cache.TryGetValue(key, out ChiaCoinStore.PageRow[]? found) && found is not null)
        {
            rows = found;
            return true;
        }
        rows = Array.Empty<ChiaCoinStore.PageRow>();
        return false;
    }

    public ChiaCoinStore.PageRow[] GetOrCreate(string key, Func<ChiaCoinStore.PageRow[]> build)
    {
        if (TryGet(key, out var cached)) return cached;
        var pending = builds.GetOrAdd(key, _ => new Lazy<ChiaCoinStore.PageRow[]>(() =>
        {
            var rows = build();
            // Conservative per-row allowance covers the CoinRecord graph and strings.
            var size = checked(512L * rows.Length + key.Length * 2L + 256);
            if (size <= CapacityBytes)
                cache.Set(key, rows, new MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10),
                    Size = size,
                });
            return rows;
        }, LazyThreadSafetyMode.ExecutionAndPublication));
        try { return pending.Value; }
        finally { builds.TryRemove(key, out _); }
    }

    public void Remove(string key) => cache.Remove(key);

    public void Dispose() => cache.Dispose();
}
