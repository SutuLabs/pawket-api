using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace WalletServer.Helpers;

internal sealed record PoolCoin(string CoinId, string ParentCoinId, string PuzzleHash,
    string AmountHex, string[] Hints)
{
    public JsonObject Json(string[] matches)
    {
        var value = new JsonObject { ["coinId"] = CoinId, ["parentCoinId"] = ParentCoinId,
            ["puzzleHash"] = PuzzleHash, ["amountHex"] = AmountHex };
        if (matches.Length > 0) value["matchedHashes"] = new JsonArray(matches.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
        return value;
    }
}

internal sealed record PoolTransaction(string Id, PoolCoin[] Creates, PoolCoin[] Spends)
{
    public static string Hex(string value) => value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
        ? value[2..].ToLowerInvariant() : value.ToLowerInvariant();

    internal static string CoinId(string parent, string puzzle, ulong amount)
    {
        var number = amount == 0 ? [] : new BigInteger(amount).ToByteArray(isUnsigned: false, isBigEndian: true);
        var bytes = new byte[64 + number.Length];
        Convert.FromHexString(parent).CopyTo(bytes, 0);
        Convert.FromHexString(puzzle).CopyTo(bytes, 32);
        number.CopyTo(bytes, 64);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    public static PoolTransaction Parse(string id, JsonElement item)
    {
        var hints = new Dictionary<string, string[]>();
        foreach (var spend in item.GetProperty("npc_result").GetProperty("conds").GetProperty("spends").EnumerateArray())
        {
            var parent = Hex(spend.GetProperty("coin_id").GetString()!);
            foreach (var created in spend.GetProperty("create_coin").EnumerateArray())
            {
                var values = created.EnumerateArray().ToArray();
                var coinId = CoinId(parent, Hex(values[0].GetString()!), values[1].GetUInt64());
                var memo = values.Length > 2 && values[2].ValueKind == JsonValueKind.String ? Hex(values[2].GetString()!) : null;
                hints[coinId] = memo?.Length == 64 ? [memo] : [];
            }
        }
        PoolCoin Read(JsonElement coin)
        {
            var parent = Hex(coin.GetProperty("parent_coin_info").GetString()!);
            var puzzle = Hex(coin.GetProperty("puzzle_hash").GetString()!);
            var amount = coin.GetProperty("amount").GetUInt64();
            var name = CoinId(parent, puzzle, amount);
            var amountHex = amount.ToString("x", CultureInfo.InvariantCulture);
            if (amountHex.Length % 2 != 0) amountHex = "0" + amountHex;
            return new(name, parent, puzzle, amountHex, hints.GetValueOrDefault(name) ?? []);
        }
        return new(id, item.GetProperty("additions").EnumerateArray().Select(Read).ToArray(),
            item.GetProperty("removals").EnumerateArray().Select(Read).ToArray());
    }
}

internal sealed class PoolSnapshot
{
    public readonly Dictionary<string, PoolTransaction> Transactions;
    private readonly Dictionary<string, HashSet<string>> byPuzzle = [], byHint = [], byId = [];
    public PoolSnapshot(IEnumerable<PoolTransaction> transactions)
    {
        Transactions = transactions.ToDictionary(x => x.Id);
        foreach (var tx in Transactions.Values)
            foreach (var coin in tx.Creates.Concat(tx.Spends))
            {
                Index(byPuzzle, coin.PuzzleHash, tx.Id);
                Index(byId, coin.CoinId, tx.Id);
                foreach (var hint in coin.Hints) Index(byHint, hint, tx.Id);
            }
    }
    private static void Index(Dictionary<string, HashSet<string>> index, string key, string id)
    {
        if (!index.TryGetValue(key, out var values)) index[key] = values = [];
        values.Add(id);
    }
    public Dictionary<string, JsonObject> Match(CoinSubscription filter)
    {
        var ids = new HashSet<string>();
        void Include(Dictionary<string, HashSet<string>> index, string key)
        { if (index.TryGetValue(key, out var values)) ids.UnionWith(values); }
        foreach (var hash in filter.Hashes)
        {
            if (filter.MatchBy != "hint") Include(byPuzzle, hash);
            if (filter.MatchBy != "puzzleHash") Include(byHint, hash);
        }
        foreach (var id in filter.CoinIds) Include(byId, id);
        var count = 0;
        var output = new Dictionary<string, JsonObject>();
        foreach (var id in ids.Order(StringComparer.Ordinal))
        {
            var tx = Transactions[id];
            JsonArray Select(PoolCoin[] coins)
            {
                var result = new JsonArray();
                foreach (var coin in coins.DistinctBy(x => x.CoinId))
                {
                    var direct = filter.MatchBy != "hint" && filter.Hashes.Contains(coin.PuzzleHash);
                    var hinted = filter.MatchBy == "puzzleHash" ? [] : coin.Hints.Where(filter.Hashes.Contains).ToArray();
                    if (!direct && hinted.Length == 0 && !filter.CoinIds.Contains(coin.CoinId)) continue;
                    if (++count > 100) throw new PoolLimitException();
                    result.Add((JsonNode)coin.Json(hinted.Where(h => h != coin.PuzzleHash).Distinct().ToArray()));
                }
                return result;
            }
            output[id] = new JsonObject { ["txId"] = id, ["creates"] = Select(tx.Creates), ["spends"] = Select(tx.Spends) };
        }
        return output;
    }
}

internal sealed class PoolLimitException : Exception;

internal sealed record CoinSubscription(HashSet<string> Hashes, HashSet<string> CoinIds,
    string MatchBy, bool Chain, bool Pool)
{
    public static CoinSubscription Parse(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Any(x =>
            x.Name is not ("hashes" or "coinIds" or "matchBy" or "sources"))) throw new JsonException("Invalid subscription");
        HashSet<string> Read(string key, int maximum)
        {
            if (!value.TryGetProperty(key, out var array)) return [];
            if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > maximum) throw new JsonException("Invalid " + key);
            var result = new HashSet<string>();
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: 64 } text ||
                    !text.All(char.IsAsciiHexDigit) || !result.Add(text.ToLowerInvariant())) throw new JsonException("Invalid " + key);
            }
            return result;
        }
        var hashes = Read("hashes", 100); var ids = Read("coinIds", 1000);
        if (hashes.Count + ids.Count == 0) throw new JsonException("Empty subscription");
        var match = value.TryGetProperty("matchBy", out var by) ? by.GetString() : "puzzleHash";
        if (match is not ("puzzleHash" or "hint" or "both")) throw new JsonException("Invalid matchBy");
        var sources = value.TryGetProperty("sources", out var source)
            ? source.EnumerateArray().Select(x => x.GetString()).ToArray() : ["chain", "mempool"];
        if (sources.Length is < 1 or > 2 || sources.Distinct().Count() != sources.Length ||
            sources.Any(x => x is not ("chain" or "mempool"))) throw new JsonException("Invalid sources");
        return new(hashes, ids, match, sources.Contains("chain"), sources.Contains("mempool"));
    }
}

public sealed class MempoolObserver(ChiaRpcClient rpc, ChiaCoinStore store,
    ILogger<MempoolObserver> logger) : BackgroundService
{
    internal PoolSnapshot? Current => Volatile.Read(ref current);
    private PoolSnapshot? current;
    internal static void Reconcile(HashSet<string> requested, HashSet<string> present,
        Dictionary<string, PoolTransaction> loaded)
    {
        if (requested.Intersect(present).Any(x => !loaded.ContainsKey(x)))
            throw new InvalidDataException("A still-present mempool transaction could not be read");
        foreach (var old in loaded.Keys.Where(x => !present.Contains(x)).ToArray()) loaded.Remove(old);
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var cache = new Dictionary<string, PoolTransaction>();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            do
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(15));
                    var ids = (await rpc.GetMempoolIds(timeout.Token)).ToHashSet();
                    if (ids.Count > 10000) throw new InvalidDataException("Mempool transaction limit exceeded");
                    foreach (var old in cache.Keys.Where(x => !ids.Contains(x)).ToArray()) cache.Remove(old);
                    // One observer, at most four concurrent upstream details calls.
                    var added = new System.Collections.Concurrent.ConcurrentBag<PoolTransaction>();
                    var loadedCoins = cache.Values.Sum(x => (long)x.Creates.Length + x.Spends.Length);
                    await Parallel.ForEachAsync(ids.Where(x => !cache.ContainsKey(x)),
                        new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = timeout.Token }, async (id, token) =>
                        {
                            try
                            {
                                var item = await rpc.GetMempoolTransaction(id, token);
                                if (Interlocked.Add(ref loadedCoins, item.Creates.Length + item.Spends.Length) > 200000)
                                    throw new InvalidDataException("Mempool coin limit exceeded");
                                added.Add(item);
                            }
                            catch (ChiaRpcException) { /* Reconcile membership below before accepting an incomplete view. */ }
                        });
                    foreach (var tx in added) cache[tx.Id] = tx;
                    var now = (await rpc.GetMempoolIds(timeout.Token)).ToHashSet();
                    // Newly arrived IDs belong to the next observation batch. They are not a failed
                    // detail fetch from this batch, and normal pool churn must not invalidate subscribers.
                    Reconcile(ids, now, cache);
                    var coinCount = cache.Values.Sum(x => (long)x.Creates.Length + x.Spends.Length);
                    if (coinCount > 200000) throw new InvalidDataException("Mempool coin limit exceeded");
                    if (Current is not null && Current.Transactions.Keys.ToHashSet().SetEquals(cache.Keys)) continue;
                    using var db = store.Open();
                    using var txRead = db.BeginTransaction(deferred: true);
                    var creates = cache.Values.SelectMany(x => x.Creates).DistinctBy(x => x.CoinId).ToDictionary(x => x.CoinId);
                    var historical = new Dictionary<string, string[]>();
                    PoolCoin Enrich(PoolCoin coin)
                    {
                        if (creates.TryGetValue(coin.CoinId, out var created)) return coin with { Hints = created.Hints };
                        if (!historical.TryGetValue(coin.CoinId, out var hints))
                        {
                            using var command = db.CreateCommand(); command.Transaction = txRead;
                            command.CommandText = "SELECT hint FROM hints WHERE coin_id=$id";
                            command.Parameters.AddWithValue("$id", Convert.FromHexString(coin.CoinId));
                            using var reader = command.ExecuteReader();
                            var values = new List<string>();
                            while (reader.Read())
                            {
                                var bytes = reader.GetFieldValue<byte[]>(0);
                                if (bytes.Length == 32) values.Add(Convert.ToHexString(bytes).ToLowerInvariant());
                            }
                            historical[coin.CoinId] = hints = values.ToArray();
                        }
                        return coin with { Hints = hints };
                    }
                    var snapshot = new PoolSnapshot(cache.Values.Select(x => x with { Spends = x.Spends.Select(Enrich).ToArray() }));
                    txRead.Commit();
                    Volatile.Write(ref current, snapshot);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    Volatile.Write(ref current, null);
                    logger.LogWarning(ex, "Mempool observation unavailable");
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { Volatile.Write(ref current, null); }
    }
}
