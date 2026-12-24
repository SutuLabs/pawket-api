using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Data.Sqlite;
using WalletServer;
using WalletServer.Helpers;
using Xunit;

namespace WalletBackend.MigrationTests;

[Collection("Wallet WebSocket")]
public class WebSocketCoinCoverageTests
{
    private const string WalletHash = "0eb720d9195ffe59684b62b12d54791be7ad3bb6207f5eb92e0e1b40ecbc1155";
    private static Uri Api => new((Environment.GetEnvironmentVariable("PAWKET_MIGRATION_URL") ?? "http://127.0.0.1:5058").TrimEnd('/') + "/");
    private static JsonObject Fixture(string name) => JsonNode.Parse(File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "fixtures", name)))!.AsObject();
    private static JsonArray Array(params string[] values) => new(values.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
    private static void EqualJson(JsonNode? expected, JsonNode? actual) => Assert.True(JsonNode.DeepEquals(expected, actual),
        "Expected: " + expected?.ToJsonString() + "\nActual: " + actual?.ToJsonString());

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ByHashesReturnsFullNonemptyRecordsAndContinuesAtTheSameSnapshot(int pageLength)
    {
        await using var ws = await SocketClient.Connect(Api);
        using var http = new HttpClient { BaseAddress = Api, Timeout = TimeSpan.FromSeconds(90) };
        var args = new JsonObject { ["hashes"] = Array(WalletHash), ["pageLength"] = pageLength };
        var first = await ws.Call("coins.byHashes", args);
        var coins = first["coins"]!.AsArray();
        Assert.Equal(pageLength, coins.Count);
        Assert.True(first["snapshotHeight"]!.GetValue<uint>() > 0);
        var ids = coins.Select(x => x!["coinId"]!.GetValue<string>()).ToArray();
        using var expectedResponse = await http.PostAsJsonAsync("Wallet/coins/by-ids", new
        {
            coinIds = ids, snapshotHeight = first["snapshotHeight"]!.GetValue<uint>(),
            snapshotHeaderHash = first["snapshotHeaderHash"]!.GetValue<string>(),
        });
        expectedResponse.EnsureSuccessStatusCode();
        var expected = JsonNode.Parse(await expectedResponse.Content.ReadAsStringAsync())!;
        EqualJson(expected["coins"], coins); // Every coin field, including any puzzle/solution, must agree.
        EqualJson(expected["snapshotHeight"], first["snapshotHeight"]);
        EqualJson(expected["snapshotHeaderHash"], first["snapshotHeaderHash"]);
        args["cursor"] = first["nextCursor"]!.GetValue<string>();
        var second = await ws.Call("coins.byHashes", args);
        using var continuationRequest = new HttpRequestMessage(HttpMethod.Post, new Uri(Api, "Wallet/coins/by-hashes"))
        { Content = new StringContent(args.ToJsonString(), Encoding.UTF8, "application/json") };
        using var continuationResponse = await http.SendAsync(continuationRequest);
        continuationResponse.EnsureSuccessStatusCode();
        EqualJson(JsonNode.Parse(await continuationResponse.Content.ReadAsStringAsync()), second);
        Assert.Equal(pageLength, second["coins"]!.AsArray().Count);
        EqualJson(first["snapshotHeight"], second["snapshotHeight"]);
        EqualJson(first["snapshotHeaderHash"], second["snapshotHeaderHash"]);
        Assert.Empty(ids.Intersect(second["coins"]!.AsArray().Select(x => x!["coinId"]!.GetValue<string>())));
    }

    [Fact]
    public async Task ByIdsReturnsTheCompleteKnownSpentCoinIncludingPuzzleAndSolution()
    {
        var expected = Fixture("websocket-spent-coin.json");
        var id = expected["coinId"]!.GetValue<string>();
        await using var ws = await SocketClient.Connect(Api);
        var result = await ws.Call("coins.byIds", new JsonObject { ["coinIds"] = Array(id, id) });
        Assert.True(result["snapshotHeight"]!.GetValue<uint>() >= expected["spentBlockIndex"]!.GetValue<uint>());
        Assert.Matches("^[0-9a-f]{64}$", result["snapshotHeaderHash"]!.GetValue<string>());
        EqualJson(expected, Assert.Single(result["coins"]!.AsArray()));
        Assert.False(string.IsNullOrEmpty(result["coins"]![0]!["puzzleReveal"]!.GetValue<string>()));
        Assert.False(string.IsNullOrEmpty(result["coins"]![0]!["solution"]!.GetValue<string>()));
        Assert.Null(result["nextCursor"]);
        // A specified snapshot must return the same complete response, not merely a successful status.
        var pinned = await ws.Call("coins.byIds", new JsonObject
        {
            ["coinIds"] = Array(id), ["snapshotHeight"] = result["snapshotHeight"]!.DeepClone(),
            ["snapshotHeaderHash"] = result["snapshotHeaderHash"]!.DeepClone(),
        });
        EqualJson(result, pinned);
    }

    [Theory]
    [InlineData("puzzleHash")]
    [InlineData("hint")]
    [InlineData("both")]
    [InlineData("coinId")]
    public async Task SubscribeStreamsCompleteRealCoinSnapshotDeltasAndReconnects(string mode)
    {
        await using var server = await NotificationServer.Start();
        var (filter, expected) = server.Expectation(mode);
        server.Source.Publish(new PoolSnapshot([server.Transaction]));
        await using (var ws = await SocketClient.Connect(server.Address))
        {
            var response = await ws.Call("coins.subscribe", filter);
            var sub = response["subscription"]!.GetValue<string>();
            EqualJson(new JsonObject { ["subscription"] = sub }, response);
            var snapshot = await ws.Event("mempool.snapshot", sub);
            EqualJson(new JsonObject { ["items"] = new JsonArray(expected.DeepClone()) }, snapshot);
            Assert.NotEmpty(expected["creates"]!.AsArray().Concat(expected["spends"]!.AsArray()));
            EqualJson(new JsonObject(), await ws.Event("mempool.ready", sub));

            server.Source.Block(new BlockNotice(20, 1, "0x" + new string('0', 64)));
            EqualJson(new JsonObject { ["h"] = 20 }, await ws.Event("chain.changed", sub));

            server.Source.Publish(new PoolSnapshot([]));
            EqualJson(new JsonObject { ["txIds"] = Array(server.Transaction.Id) }, await ws.Event("mempool.removed", sub));
            server.Source.Publish(new PoolSnapshot([server.Transaction]));
            EqualJson(expected, await ws.Event("mempool.added", sub));
        }
        // Reconnect receives a complete, nonempty replacement snapshot, without relying on event replay.
        await using (var ws = await SocketClient.Connect(server.Address))
        {
            var response = await ws.Call("coins.subscribe", filter);
            var sub = response["subscription"]!.GetValue<string>();
            EqualJson(new JsonObject { ["items"] = new JsonArray(expected.DeepClone()) }, await ws.Event("mempool.snapshot", sub));
            EqualJson(new JsonObject(), await ws.Event("mempool.ready", sub));
        }
    }

    [Fact]
    public async Task SubscribeAccepts100NonemptyChangesAndRejects101OnTheWire()
    {
        await using var server = await NotificationServer.Start();
        var prototype = server.Transaction.Creates[0];
        PoolTransaction Large(int count) => new(server.Transaction.Id,
            Enumerable.Range(0, count).Select(i => prototype with { CoinId = i.ToString("x64") }).ToArray(), []);
        server.Source.Publish(new PoolSnapshot([Large(100)]));
        await using var ws = await SocketClient.Connect(server.Address);
        var response = await ws.Call("coins.subscribe", new JsonObject
        { ["hashes"] = Array(prototype.PuzzleHash), ["sources"] = Array("mempool") });
        var sub = response["subscription"]!.GetValue<string>();
        var snapshot = await ws.Event("mempool.snapshot", sub);
        var creates = Assert.Single(snapshot["items"]!.AsArray())!["creates"]!.AsArray();
        Assert.Equal(100, creates.Count);
        for (var i = 0; i < 100; i++) EqualJson((prototype with { CoinId = i.ToString("x64") }).Json([]), creates[i]);
        await ws.Event("mempool.ready", sub);
        server.Source.Publish(new PoolSnapshot([Large(101)]));
        EqualJson(new JsonObject { ["code"] = "mempool_limit_exceeded", ["limit"] = 100 }, await ws.Event("mempool.error", sub));
    }

    private sealed class SocketClient : IAsyncDisposable
    {
        private readonly ClientWebSocket socket = new();
        private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(100));
        private int id;
        public static async Task<SocketClient> Connect(Uri address)
        {
            var client = new SocketClient();
            var uri = new UriBuilder(address) { Scheme = address.Scheme == "https" ? "wss" : "ws", Path = "/Wallet/ws" };
            await client.socket.ConnectAsync(uri.Uri, client.timeout.Token);
            return client;
        }
        private async Task<JsonObject> Receive()
        {
            using var bytes = new MemoryStream(); var buffer = new byte[16384]; ValueWebSocketReceiveResult frame;
            do
            {
                frame = await socket.ReceiveAsync(buffer.AsMemory(), timeout.Token);
                Assert.Equal(WebSocketMessageType.Text, frame.MessageType); bytes.Write(buffer, 0, frame.Count);
            } while (!frame.EndOfMessage);
            return JsonNode.Parse(bytes.ToArray())!.AsObject();
        }
        public async Task<JsonObject> Call(string method, JsonObject args)
        {
            var request = new JsonObject { ["id"] = ++id, ["method"] = method, ["params"] = args.DeepClone() };
            await socket.SendAsync(Encoding.UTF8.GetBytes(request.ToJsonString()).AsMemory(), WebSocketMessageType.Text, true, timeout.Token);
            var reply = await Receive();
            Assert.Equal(id, reply["id"]!.GetValue<int>());
            Assert.Null(reply["error"]); // Empty/error/busy is not accepted as a positive result.
            Assert.Equal(2, reply.Count);
            return reply["result"]!.AsObject();
        }
        public async Task<JsonObject> Event(string name, string subscription)
        {
            var message = await Receive();
            Assert.Equal(name, message["event"]!.GetValue<string>());
            Assert.Equal(subscription, message["subscription"]!.GetValue<string>());
            Assert.Equal(3, message.Count);
            Assert.Null(message["error"]);
            return message["data"]!.AsObject();
        }
        public async ValueTask DisposeAsync()
        {
            if (socket.State == WebSocketState.Open)
            {
                using var close = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Test completed", close.Token); }
                catch (Exception) { socket.Abort(); }
            }
            socket.Dispose(); timeout.Dispose();
        }
    }

    private sealed class RecordedNotifications(ChainChangeCache chain) : IWalletNotifications
    {
        private PoolSnapshot? pool;
        private readonly object gate = new();
        private readonly HashSet<Channel<BlockNotice>> listeners = [];
        public PoolSnapshot? Pool => Volatile.Read(ref pool);
        public void Publish(PoolSnapshot value) => Volatile.Write(ref pool, value);
        public bool Matches(BlockNotice block, CoinSubscription filter) => chain.Matches(block, filter);
        public ChannelReader<BlockNotice> SubscribeBlocks(out Action unsubscribe)
        {
            var channel = Channel.CreateUnbounded<BlockNotice>();
            lock (gate) listeners.Add(channel);
            unsubscribe = () => { lock (gate) listeners.Remove(channel); channel.Writer.TryComplete(); };
            return channel.Reader;
        }
        public void Block(BlockNotice notice)
        { lock (gate) foreach (var channel in listeners) Assert.True(channel.Writer.TryWrite(notice)); }
    }

    private sealed class NotificationServer : IAsyncDisposable
    {
        private readonly WebApplication app;
        private readonly string directory;
        private readonly JsonObject fixture;
        public readonly RecordedNotifications Source;
        public readonly PoolTransaction Transaction;
        public Uri Address => new(app.Urls.Single());
        private NotificationServer(WebApplication app, string directory, JsonObject fixture, RecordedNotifications source, PoolTransaction transaction)
        { this.app = app; this.directory = directory; this.fixture = fixture; Source = source; Transaction = transaction; }
        public static async Task<NotificationServer> Start()
        {
            var fixture = Fixture("websocket-mempool.json");
            using var recorded = JsonDocument.Parse(fixture["item"]!.ToJsonString());
            var tx = PoolTransaction.Parse(fixture["txId"]!.GetValue<string>(), recorded.RootElement);
            var directory = Path.Combine(Path.GetTempPath(), "pawket-ws-recorded-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory); var path = Path.Combine(directory, "chia.sqlite");
            using (var db = new SqliteConnection("Data Source=" + path))
            {
                db.Open(); using var create = db.CreateCommand();
                create.CommandText = """
                    CREATE TABLE database_version(version INTEGER); INSERT INTO database_version VALUES(2);
                    CREATE TABLE coin_record(coin_name BLOB,coin_parent BLOB,puzzle_hash BLOB,amount BLOB,
                        confirmed_index INTEGER,spent_index INTEGER,coinbase INTEGER,timestamp INTEGER);
                    CREATE TABLE hints(coin_id BLOB,hint BLOB);
                    CREATE TABLE full_blocks(header_hash BLOB,height INTEGER,in_main_chain INTEGER);
                    INSERT INTO full_blocks VALUES(zeroblob(32),20,1);
                    """; create.ExecuteNonQuery();
                foreach (var coin in tx.Creates.Concat(tx.Spends))
                {
                    using var insert = db.CreateCommand();
                    insert.CommandText = "INSERT INTO coin_record VALUES($id,zeroblob(32),$puzzle,zeroblob(8),20,0,0,1)";
                    insert.Parameters.AddWithValue("$id", Convert.FromHexString(coin.CoinId));
                    insert.Parameters.AddWithValue("$puzzle", Convert.FromHexString(coin.PuzzleHash)); insert.ExecuteNonQuery();
                    foreach (var hint in coin.Hints)
                    {
                        using var hintInsert = db.CreateCommand(); hintInsert.CommandText = "INSERT INTO hints VALUES($id,$hint)";
                        hintInsert.Parameters.AddWithValue("$id", Convert.FromHexString(coin.CoinId));
                        hintInsert.Parameters.AddWithValue("$hint", Convert.FromHexString(hint)); hintInsert.ExecuteNonQuery();
                    }
                }
            }
            var store = new ChiaCoinStore(Options.Create(new AppSettings { ChiaDbPath = path }));
            var source = new RecordedNotifications(new ChainChangeCache(store, NullLogger<ChainChangeCache>.Instance));
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
            builder.Services.AddSingleton<IWalletNotifications>(source);
            var app = builder.Build(); app.UseWebSockets(); app.MapGet("/Wallet/ws", WalletWebSocket.Handle);
            await app.StartAsync();
            return new(app, directory, fixture, source, tx);
        }
        public (JsonObject Filter, JsonObject Expected) Expectation(string mode)
        {
            var create = fixture["expectedCreates"]![0]!.DeepClone().AsObject();
            var spend = fixture["expectedSpends"]![0]!.DeepClone().AsObject();
            var puzzle = create["puzzleHash"]!.GetValue<string>();
            var hint = Transaction.Creates[0].Hints.Single();
            var filter = new JsonObject { ["sources"] = Array("chain", "mempool") };
            if (mode == "coinId") filter["coinIds"] = Array(spend["coinId"]!.GetValue<string>());
            else
            {
                filter["matchBy"] = mode;
                filter["hashes"] = mode == "hint" ? Array(hint) : mode == "both" ? Array(puzzle, hint) : Array(puzzle);
            }
            if (mode is "hint" or "both") create["matchedHashes"] = Array(hint);
            return (filter, new JsonObject
            {
                ["txId"] = Transaction.Id,
                ["creates"] = mode == "coinId" ? new JsonArray() : new JsonArray(create),
                ["spends"] = mode == "hint" ? new JsonArray() : new JsonArray(spend),
            });
        }
        public async ValueTask DisposeAsync()
        {
            await app.StopAsync(); await app.DisposeAsync();
            Directory.Delete(directory, true);
        }
    }
}
