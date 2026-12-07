using Microsoft.Data.Sqlite;

namespace WalletServer.Helpers;

/// <summary>Shares a short-lived peak selection while validating it against each read view.</summary>
public sealed class ChainPointCache
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(1);
    private readonly object gate = new();
    private ChiaCoinStore.ChainPoint? latest;
    private DateTime expiresAt;

    public ChiaCoinStore.ChainPoint? GetLatest(ChiaCoinStore store, SqliteConnection db,
        SqliteTransaction transaction)
    {
        lock (gate)
        {
            if (latest is not null && DateTime.UtcNow < expiresAt)
            {
                var current = store.GetMainChainPoint(db, latest.Height, transaction);
                if (current?.HeaderHash == latest.HeaderHash) return latest;
            }
            latest = store.GetMainChainPoint(db, transaction: transaction);
            expiresAt = DateTime.UtcNow + Lifetime;
            return latest;
        }
    }
}
