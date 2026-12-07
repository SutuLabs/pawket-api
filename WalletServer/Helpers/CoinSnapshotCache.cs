using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;

namespace WalletServer.Helpers;

/// <summary>Bounded, process-local cache of immutable coin query snapshots.</summary>
public sealed class CoinSnapshotCache : IDisposable
{
    public const long CapacityBytes = 500L * 1024 * 1024;
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = CapacityBytes });
    private readonly ConcurrentDictionary<string, Lazy<CoinRecordOutput[]>> builds = new();

    public bool TryGet(string key, out CoinRecordOutput[] rows)
    {
        if (cache.TryGetValue(key, out CoinRecordOutput[]? found) && found is not null)
        {
            rows = found;
            return true;
        }
        rows = Array.Empty<CoinRecordOutput>();
        return false;
    }

    public CoinRecordOutput[] GetOrCreate(string key, Func<ChiaCoinStore.PageRow[]> build)
    {
        if (TryGet(key, out var cached)) return cached;
        var pending = builds.GetOrAdd(key, _ => new Lazy<CoinRecordOutput[]>(() =>
        {
            var rows = Array.ConvertAll(build(), CoinRecordOutput.FromPageRow);
            // Includes the derived name, coin ID, amount flags and record graph.
            var size = checked(1024L * rows.Length + key.Length * 2L + 256);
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
