namespace WalletServer.Helpers;

/// <summary>One small shared match set per recent block; no per-wallet database scan.</summary>
public sealed class ChainChangeCache(ChiaCoinStore store, ILogger<ChainChangeCache> logger)
{
    private readonly object gate = new();
    private readonly Dictionary<string, Changes> blocks = [];
    private sealed record Changes(bool All, HashSet<string> Ids, HashSet<string> Puzzles, HashSet<string> Hints);

    internal bool Matches(BlockNotice block, CoinSubscription filter)
    {
        if (block.Reorg) return true;
        Changes changes;
        lock (gate)
        {
            if (!blocks.TryGetValue(block.HeaderHash, out changes!))
            {
                changes = Read(block);
                if (blocks.Count >= 4) blocks.Remove(blocks.Keys.First());
                blocks[block.HeaderHash] = changes;
            }
        }
        return changes.All || filter.CoinIds.Overlaps(changes.Ids) ||
            filter.MatchBy != "hint" && filter.Hashes.Overlaps(changes.Puzzles) ||
            filter.MatchBy != "puzzleHash" && filter.Hashes.Overlaps(changes.Hints);
    }

    private Changes Read(BlockNotice block)
    {
        try
        {
            using var db = store.Open();
            using var tx = db.BeginTransaction(deferred: true);
            if (store.GetMainChainPoint(db, block.Height, tx)?.HeaderHash != block.HeaderHash)
                return new(true, [], [], []);
            using var command = db.CreateCommand(); command.Transaction = tx;
            command.CommandText = """
                SELECT c.coin_name,c.puzzle_hash,h.hint FROM coin_record c
                LEFT JOIN hints h ON h.coin_id=c.coin_name
                WHERE c.confirmed_index=$height OR c.spent_index=$height LIMIT 20001
                """;
            command.Parameters.AddWithValue("$height", (long)block.Height);
            using var reader = command.ExecuteReader();
            var changes = new Changes(false, [], [], []); var count = 0;
            while (reader.Read())
            {
                if (++count > 20000) return new(true, [], [], []);
                changes.Ids.Add(Convert.ToHexString(reader.GetFieldValue<byte[]>(0)).ToLowerInvariant());
                changes.Puzzles.Add(Convert.ToHexString(reader.GetFieldValue<byte[]>(1)).ToLowerInvariant());
                if (!reader.IsDBNull(2))
                {
                    var hint = reader.GetFieldValue<byte[]>(2);
                    if (hint.Length == 32) changes.Hints.Add(Convert.ToHexString(hint).ToLowerInvariant());
                }
            }
            return changes;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Coin change matching unavailable; notifying chain subscribers to reconcile");
            return new(true, [], [], []);
        }
    }
}
