using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using WalletServer.Helpers;
using Xunit;

namespace WalletBackend.MigrationTests;

public class WalletWebSocketTests
{
    private static readonly string Hash = new('a', 64);
    private static readonly string Hint = new('b', 64);
    private static readonly string CoinId = new('c', 64);
    private static CoinSubscription Filter(string by = "both") => new([Hash, Hint], [], by, true, true);

    [Fact]
    public void MempoolCountsCoinChangesAndRejectsThe101stWithoutTruncation()
    {
        PoolCoin[] Coins(int count) => Enumerable.Range(0, count)
            .Select(i => new PoolCoin(i.ToString("x64"), CoinId, Hash, "80", [Hint])).ToArray();
        var hundred = new PoolSnapshot([new("tx", Coins(100), [])]);
        Assert.Equal(100, hundred.Match(Filter())["tx"]["creates"]!.AsArray().Count);
        Assert.Throws<PoolLimitException>(() => new PoolSnapshot([new("tx", Coins(101), [])]).Match(Filter()));
        Assert.Throws<PoolLimitException>(() => new PoolSnapshot([new("tx", Coins(100), Coins(1))]).Match(Filter()));
    }

    [Fact]
    public void MempoolMatchesIdsAndHistoricalHintsAndDeduplicatesMultipleConditions()
    {
        var coin = new PoolCoin(CoinId, new string('0', 64), Hash, "80", [Hint]);
        var snapshot = new PoolSnapshot([new("tx", [coin], [coin])]);
        var result = snapshot.Match(Filter());
        Assert.Single(result["tx"]["creates"]!.AsArray());
        Assert.Equal(Hint, result["tx"]["spends"]![0]!["matchedHashes"]![0]!.GetValue<string>());
        Assert.Single(snapshot.Match(new([], [CoinId], "puzzleHash", true, true)));
        Assert.Empty(snapshot.Match(new([new string('f', 64)], [], "both", true, true)));
        var direct = snapshot.Match(Filter("puzzleHash"))["tx"]["creates"]![0]!;
        Assert.Null(direct["matchedHashes"]);
    }

    [Fact]
    public void SubscriptionRejectsDuplicatesAndUnknownFields()
    {
        using var duplicate = JsonDocument.Parse("{\"hashes\":[\"" + Hash + "\",\"" + Hash.ToUpperInvariant() + "\"]}");
        Assert.Throws<JsonException>(() => CoinSubscription.Parse(duplicate.RootElement));
        using var unknown = JsonDocument.Parse("{\"hashes\":[\"" + Hash + "\"],\"includeAnalysis\":true}");
        Assert.Throws<JsonException>(() => CoinSubscription.Parse(unknown.RootElement));
    }

    [Fact]
    public async Task WebSocketMultiplexesQueriesAndDistinguishesMissingSubscriptions()
    {
        using var client = new ClientWebSocket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var url = new UriBuilder(Environment.GetEnvironmentVariable("PAWKET_MIGRATION_URL") ?? "http://127.0.0.1:5058")
        { Path = "/Wallet/ws" };
        url.Scheme = url.Scheme == "https" ? "wss" : "ws";
        await client.ConnectAsync(url.Uri, timeout.Token);
        async Task Send(string json) => await client.SendAsync(Encoding.UTF8.GetBytes(json).AsMemory(), WebSocketMessageType.Text, true, timeout.Token);
        async Task<JsonDocument> Receive()
        {
            using var stream = new MemoryStream(); var bytes = new byte[8192];
            ValueWebSocketReceiveResult frame;
            do
            {
                frame = await client.ReceiveAsync(bytes.AsMemory(), timeout.Token);
                Assert.Equal(WebSocketMessageType.Text, frame.MessageType);
                stream.Write(bytes, 0, frame.Count);
            } while (!frame.EndOfMessage);
            return JsonDocument.Parse(stream.ToArray());
        }
        await Send("{\"id\":1,\"method\":\"version.get\"}");
        await Send("{\"id\":2,\"method\":\"network.get\"}");
        var ids = new HashSet<int>();
        for (var i = 0; i < 2; i++)
        {
            using var response = await Receive(); var root = response.RootElement;
            var id = root.GetProperty("id").GetInt32(); ids.Add(id);
            Assert.False(root.TryGetProperty("error", out _));
            if (id == 1) Assert.Equal(1, root.GetProperty("result").GetProperty("protocolVersion").GetInt32());
            else Assert.True(root.GetProperty("result").TryGetProperty("prefix", out _));
        }
        Assert.Equal(2, ids.Count);
        await Send("{\"id\":3,\"method\":\"coins.subscribe\",\"params\":{\"hashes\":[\"" + new string('0',64) + "\"],\"sources\":[\"chain\"]}}");
        string subscription;
        using (var response = await Receive()) subscription = response.RootElement.GetProperty("result").GetProperty("subscription").GetString()!;
        await Send("{\"id\":4,\"method\":\"subscriptions.cancel\",\"params\":{\"subscription\":\"" + subscription + "\"}}");
        while (true)
        {
            using var response = await Receive();
            if (!response.RootElement.TryGetProperty("id", out var id)) continue;
            Assert.Equal(4, id.GetInt32());
            Assert.True(response.RootElement.GetProperty("result").GetProperty("canceled").GetBoolean()); break;
        }
        await Send("{\"id\":5,\"method\":\"subscriptions.cancel\",\"params\":{\"subscription\":\"" + subscription + "\"}}");
        using (var missing = await Receive())
            Assert.Equal("subscription_not_found", missing.RootElement.GetProperty("error").GetProperty("code").GetString());
        var fixtureHash = Environment.GetEnvironmentVariable("PAWKET_POOL_HASH");
        var fixtureId = Environment.GetEnvironmentVariable("PAWKET_POOL_COIN_ID");
        var matchBy = Environment.GetEnvironmentVariable("PAWKET_POOL_MATCH_BY") ?? "both";
        var poolParams = fixtureHash is null
            ? "\"coinIds\":[\"" + (fixtureId ?? new string('0',64)) + "\"]"
            : "\"hashes\":[\"" + fixtureHash + "\"],\"matchBy\":\"" + matchBy + "\"";
        await Send("{\"id\":6,\"method\":\"coins.subscribe\",\"params\":{" + poolParams + ",\"sources\":[\"mempool\"]}}");
        using (var response = await Receive()) Assert.Equal(6, response.RootElement.GetProperty("id").GetInt32());
        using (var snapshot = await Receive())
        {
            Assert.Equal("mempool.snapshot", snapshot.RootElement.GetProperty("event").GetString());
            var items = snapshot.RootElement.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
            if (fixtureId is null) Assert.Empty(items);
            else Assert.Contains(items.SelectMany(x => x.GetProperty("creates").EnumerateArray()
                .Concat(x.GetProperty("spends").EnumerateArray())), coin => coin.GetProperty("coinId").GetString() == fixtureId);
        }
        using (var ready = await Receive()) Assert.Equal("mempool.ready", ready.RootElement.GetProperty("event").GetString());
        await Send("{\"id\":7,\"method\":\"coins.byIds\",\"params\":{\"coinIds\":[\"" + new string('0',64) + "\"]}}");
        using (var coins = await Receive())
        {
            Assert.Equal(7, coins.RootElement.GetProperty("id").GetInt32());
            var result = coins.RootElement.GetProperty("result");
            Assert.Equal(64, result.GetProperty("snapshotHeaderHash").GetString()!.Length);
            Assert.Empty(result.GetProperty("coins").EnumerateArray());
        }
        await Send("{\"id\":8,\"method\":\"offers.upload\",\"params\":{\"offer\":\"\"}}");
        using (var invalid = await Receive()) Assert.Equal("invalid_request", invalid.RootElement.GetProperty("error").GetProperty("code").GetString());
        await Send("{\"id\":9,\"method\":\"tx.push\",\"params\":{}}");
        using (var invalid = await Receive()) Assert.True(invalid.RootElement.TryGetProperty("error", out _));
        await Send("{\"id\":10,\"method\":\"unknown\"}");
        using (var invalid = await Receive()) Assert.Equal("unknown_method", invalid.RootElement.GetProperty("error").GetProperty("code").GetString());
        await client.CloseAsync(WebSocketCloseStatus.NormalClosure, "Test finished", timeout.Token);
    }
}
