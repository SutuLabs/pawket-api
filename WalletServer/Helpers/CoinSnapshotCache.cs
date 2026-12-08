using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;

namespace WalletServer.Helpers;

/// <summary>Bounded, process-local cache of immutable coin query snapshots.</summary>
public sealed class CoinSnapshotCache : IDisposable
{
    public const long CapacityBytes = 500L * 1024 * 1024;
    private static readonly TimeSpan ChainValidationLifetime = TimeSpan.FromSeconds(1);
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = CapacityBytes });
    private readonly ConcurrentDictionary<string, Lazy<CoinRecordOutput[]>> builds = new();

    public bool TryGet(string key, out CoinRecordOutput[] rows)
    {
        if (cache.TryGetValue(key, out Snapshot? found) && found is not null)
        {
            rows = found.Rows;
            return true;
        }
        rows = Array.Empty<CoinRecordOutput>();
        return false;
    }

    // The chain point belongs to the cached result, not to the current request's peak.
    // A short validation lease bounds how long a reorganization can remain unseen.
    public bool TryGetRecentlyValidated(string key, out CoinRecordOutput[] rows)
    {
        if (cache.TryGetValue(key, out Snapshot? found) && found is not null
            && Environment.TickCount64 < Volatile.Read(ref found.ValidatedUntil))
        {
            rows = found.Rows;
            return true;
        }
        rows = Array.Empty<CoinRecordOutput>();
        return false;
    }

    public void MarkValidated(string key)
    {
        if (cache.TryGetValue(key, out Snapshot? found) && found is not null)
            Volatile.Write(ref found.ValidatedUntil,
                Environment.TickCount64 + (long)ChainValidationLifetime.TotalMilliseconds);
    }

    public bool TryGetValidationGate(string key, out object gate)
    {
        if (cache.TryGetValue(key, out Snapshot? found) && found is not null)
        {
            gate = found.ValidationGate;
            return true;
        }
        gate = new object();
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
                cache.Set(key, new Snapshot(rows), new MemoryCacheEntryOptions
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

    private sealed class Snapshot(CoinRecordOutput[] rows)
    {
        public CoinRecordOutput[] Rows { get; } = rows;
        public long ValidatedUntil;
        public object ValidationGate { get; } = new();
    }
}
