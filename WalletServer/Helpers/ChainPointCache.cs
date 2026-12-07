using Microsoft.Data.Sqlite;

namespace WalletServer.Helpers;

/// <summary>Shares a short-lived peak selection while validating it against each read view.</summary>
public sealed class ChainPointCache
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan AheadRefreshInterval = TimeSpan.FromMilliseconds(100);
    private readonly object gate = new();
    private ChiaCoinStore.ChainPoint? latest;
    private DateTime expiresAt;
    private DateTime nextAheadRefreshAt;

    public ChiaCoinStore.ChainPoint? GetLatest(ChiaCoinStore store, SqliteConnection db,
        SqliteTransaction transaction, uint? requestedHeight = null)
    {
        lock (gate)
        {
            var now = DateTime.UtcNow;
            if (latest is not null && now < expiresAt)
            {
                var current = store.GetMainChainPoint(db, latest.Height, transaction);
                if (current?.HeaderHash == latest.HeaderHash)
                {
                    if (requestedHeight is null || requestedHeight <= latest.Height
                        || now < nextAheadRefreshAt)
                        return latest;
                    latest = store.GetMainChainPoint(db, transaction: transaction);
                    nextAheadRefreshAt = now + AheadRefreshInterval;
                    expiresAt = now + Lifetime;
                    return latest;
                }
            }
            latest = store.GetMainChainPoint(db, transaction: transaction);
            expiresAt = now + Lifetime;
            nextAheadRefreshAt = now + AheadRefreshInterval;
            return latest;
        }
    }
}
