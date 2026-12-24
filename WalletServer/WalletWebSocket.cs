using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using WalletServer.Controllers;
using WalletServer.Helpers;

namespace WalletServer;

internal static class WalletWebSocket
{
    private static readonly SemaphoreSlim Connections = new(64);
    private static readonly SemaphoreSlim Queries = new(Math.Max(4, Environment.ProcessorCount * 2));
    internal const int MaxMessageBytes = 16 * 1024 * 1024;

    public static async Task Handle(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
        if (!await Connections.WaitAsync(0, context.RequestAborted)) { context.Response.StatusCode = 503; return; }
        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var session = new Session(context, socket);
            await session.Run();
        }
        finally { Connections.Release(); }
    }

    private sealed class Subscription(string id, CoinSubscription? filter)
    {
        public string Id = id;
        public CoinSubscription? Filter = filter;
        public PoolSnapshot? Pool;
        public bool PoolStarted, PoolStopped;
        public Dictionary<string, JsonObject> Items = [];
        public long CreatedAt = Environment.TickCount64;
    }

    private sealed class Session(HttpContext context, WebSocket socket)
    {
        private readonly object gate = new();
        private readonly Dictionary<string, Subscription> subscriptions = [];
        private readonly HashSet<long> usedIds = [];
        private readonly ConcurrentDictionary<long, Task> work = new();
        private readonly Channel<byte[]> outgoing = Channel.CreateBounded<byte[]>(256);
        private readonly CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        private long queuedBytes;
        private int sequence;

        private void Queue(JsonObject message)
        {
            var bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
            if (bytes.Length > MaxMessageBytes || Interlocked.Add(ref queuedBytes, bytes.Length) > 32 * 1024 * 1024 ||
                !outgoing.Writer.TryWrite(bytes))
                lifetime.Cancel();
        }
        private void Result(long id, JsonNode value) => Queue(new JsonObject { ["id"] = id, ["result"] = value });
        private void Error(long? id, string code, string message) => Queue(new JsonObject
        { ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } });
        private void Event(Subscription sub, string name, JsonObject data) => Queue(new JsonObject
        { ["subscription"] = sub.Id, ["event"] = name, ["data"] = data });

        public async Task Run()
        {
            var sender = Send(); var observer = Observe();
            try { await Receive(); }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException) { }
            finally
            {
                lifetime.Cancel(); outgoing.Writer.TryComplete();
                try { await Task.WhenAll(sender, observer); } catch (Exception) { }
                // Query scopes and tokens live until their work has stopped.
                try { await Task.WhenAll(work.Values); } catch (Exception) { }
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Reconnect and resynchronize", timeout.Token); }
                    catch (Exception) { socket.Abort(); }
                }
                lifetime.Dispose();
            }
        }

        private async Task Send()
        {
            try
            {
                await foreach (var message in outgoing.Reader.ReadAllAsync(lifetime.Token))
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(15));
                    await socket.SendAsync(message.AsMemory(), WebSocketMessageType.Text, true, timeout.Token);
                    Interlocked.Add(ref queuedBytes, -message.Length);
                }
            }
            finally { lifetime.Cancel(); }
        }

        private async Task Receive()
        {
            var buffer = new byte[16384];
            while (!lifetime.IsCancellationRequested)
            {
                using var data = new MemoryStream();
                ValueWebSocketReceiveResult frame;
                do
                {
                    frame = await socket.ReceiveAsync(buffer.AsMemory(), lifetime.Token);
                    if (frame.MessageType == WebSocketMessageType.Close) return;
                    if (frame.MessageType != WebSocketMessageType.Text || data.Length + frame.Count > 4 * 1024 * 1024)
                    { lifetime.Cancel(); return; }
                    data.Write(buffer, 0, frame.Count);
                } while (!frame.EndOfMessage);
                long? id = null;
                try
                {
                    using var document = JsonDocument.Parse(data.ToArray());
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object ||
                        !root.TryGetProperty("id", out var number) || !number.TryGetInt64(out var requestId) || requestId < 0)
                        throw new JsonException("A nonnegative integer id is required");
                    id = requestId;
                    if (usedIds.Count >= 65536) { lifetime.Cancel(); return; }
                    if (!usedIds.Add(requestId)) { Error(id, "invalid_request", "Request id has already been used"); continue; }
                    if (root.EnumerateObject().Any(x => x.Name is not ("id" or "method" or "params")) ||
                        !root.TryGetProperty("method", out var methodValue) || methodValue.ValueKind != JsonValueKind.String)
                        throw new JsonException("Invalid request envelope");
                    var method = methodValue.GetString()!;
                    var args = root.TryGetProperty("params", out var parameters) ? parameters.Clone() : default;
                    if (method is "coins.subscribe" or "blocks.subscribe" or "subscriptions.cancel")
                        Control(requestId, method, args);
                    else
                    {
                        if (work.Count >= 4 || !await Queries.WaitAsync(0, lifetime.Token))
                        { Error(id, "busy", "Too many concurrent requests"); continue; }
                        // Start outside the receive loop: synchronous SQLite work must not block ping/cancel/receive.
                        var task = Task.Run(async () =>
                        {
                            try { await Query(requestId, method, args); }
                            finally { Queries.Release(); }
                        });
                        work[requestId] = task;
                        _ = task.ContinueWith(completed => work.TryRemove(requestId, out var ignored),
                            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    }
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
                { Error(id, "invalid_request", ex.Message); }
            }
        }

        private void Control(long id, string method, JsonElement args)
        {
            lock (gate)
            {
                if (method == "subscriptions.cancel")
                {
                    if (args.ValueKind != JsonValueKind.Object || args.EnumerateObject().Count() != 1 ||
                        !args.TryGetProperty("subscription", out var key) || key.ValueKind != JsonValueKind.String)
                        throw new JsonException("Invalid subscription cancellation");
                    var name = key.GetString()!;
                    if (!subscriptions.Remove(name)) { Error(id, "subscription_not_found", "Subscription does not exist on this connection."); return; }
                    Result(id, new JsonObject { ["subscription"] = name, ["canceled"] = true });
                    return;
                }
                if (subscriptions.Count >= 16) { Error(id, "busy", "Subscription limit reached"); return; }
                var filter = method == "coins.subscribe" ? CoinSubscription.Parse(args) : null;
                if (filter is null && args.ValueKind != JsonValueKind.Undefined &&
                    (args.ValueKind != JsonValueKind.Object || args.EnumerateObject().Any())) throw new JsonException("No parameters expected");
                var sub = new Subscription("s" + ++sequence, filter);
                subscriptions.Add(sub.Id, sub);
                Result(id, new JsonObject { ["subscription"] = sub.Id });
            }
        }

        private async Task Query(long id, string method, JsonElement args)
        {
            try
            {
                using var scope = context.RequestServices.CreateScope();
                // Existing handlers retain their HTTP semantics; each request gets isolated response headers.
                var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider, RequestAborted = lifetime.Token };
                http.Connection.RemoteIpAddress = context.Connection.RemoteIpAddress;
                foreach (var header in context.Request.Headers) http.Request.Headers[header.Key] = header.Value;
                var wallet = scope.ServiceProvider.GetRequiredService<WalletController>(); wallet.HttpContext = http;
                var misc = scope.ServiceProvider.GetRequiredService<MiscController>(); misc.HttpContext = http;
                ApiResponse response;
                switch (method)
                {
                    case "coins.byHashes": response = await wallet.GetCoinsByHashes(args.Deserialize(AotJsonContext.Default.CoinsByHashesRequest)!); break;
                    case "coins.byIds": response = await wallet.GetCoinsByIds(args.Deserialize(AotJsonContext.Default.CoinsByIdsRequest)!); break;
                    case "tx.push": response = await wallet.PushTx(args.Deserialize(AotJsonContext.Default.PushTxRequest)!); break;
                    case "offers.upload": response = await wallet.UploadOffer(args.Deserialize(AotJsonContext.Default.UploadOfferRequest)!); break;
                    case "prices.get": response = misc.GetPrice(); break;
                    case "network.get": response = await wallet.GetNetworkInfo(); break;
                    case "version.get":
                        Result(id, new JsonObject { ["apiVersion"] = (string?)misc.GetVersion().Value, ["protocolVersion"] = 1 }); return;
                    default: Error(id, "unknown_method", "Unknown method"); return;
                }
                JsonNode? value = response.Value switch
                {
                    null => null,
                    string text => JsonValue.Create(text),
                    var obj => JsonNode.Parse(JsonSerializer.Serialize(obj,
                        AotJsonContext.Default.GetTypeInfo(obj.GetType()) ?? throw new InvalidOperationException("Unregistered response type"))),
                };
                if (response.StatusCode is >= 200 and < 300)
                {
                    value ??= new JsonObject { ["uploaded"] = true };
                    if (Encoding.UTF8.GetByteCount(value.ToJsonString()) > MaxMessageBytes - 128)
                    { Error(id, "response_too_large", "Reduce the query page length or coin ID count"); return; }
                    Result(id, value);
                }
                else
                {
                    var code = value is JsonObject error && error["code"] is JsonValue c ? c.GetValue<string>() :
                        response.StatusCode == 502 ? "upstream_error" : "invalid_request";
                    var failure = new JsonObject { ["code"] = code, ["message"] = value is JsonValue ? value.GetValue<string>() : "Request failed" };
                    if (value is JsonObject details)
                        foreach (var pair in details.Where(x => x.Key != "code")) failure[pair.Key] = pair.Value?.DeepClone();
                    Queue(new JsonObject { ["id"] = id, ["error"] = failure });
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException)
            { Error(id, "invalid_request", "Invalid method parameters"); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception ex)
            {
                context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("WalletWebSocket")
                    .LogWarning(ex, "WebSocket method {Method} failed", method);
                Error(id, "upstream_error", "Request could not be completed");
            }
        }

        private async Task Observe()
        {
            var observer = context.RequestServices.GetRequiredService<MempoolObserver>();
            var chainChanges = context.RequestServices.GetRequiredService<ChainChangeCache>();
            var blocks = context.RequestServices.GetRequiredService<BlockNoticeService>().Subscribe(out var unsubscribe);
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            try
            {
                do
                {
                    lock (gate)
                    {
                        while (blocks.TryRead(out var block))
                            foreach (var sub in subscriptions.Values)
                                if (sub.Filter is null) Event(sub, "block", new JsonObject { ["h"] = block.Height, ["t"] = block.IsTransactionBlock });
                                else if (sub.Filter.Chain && chainChanges.Matches(block, sub.Filter))
                                    Event(sub, "chain.changed", new JsonObject { ["h"] = block.Height });
                        var snapshot = observer.Current;
                        foreach (var sub in subscriptions.Values.Where(x => x.Filter?.Pool == true && !x.PoolStopped))
                        {
                            if (snapshot is null)
                            {
                                if (sub.PoolStarted || Environment.TickCount64 - sub.CreatedAt > 15000)
                                {
                                    Event(sub, "mempool.error", new JsonObject { ["code"] = "mempool_unavailable" });
                                    sub.PoolStopped = true; sub.Items.Clear(); sub.Pool = null;
                                }
                                continue;
                            }
                            if (ReferenceEquals(snapshot, sub.Pool)) continue;
                            Dictionary<string, JsonObject> matched;
                            try { matched = snapshot.Match(sub.Filter!); }
                            catch (PoolLimitException)
                            {
                                Event(sub, "mempool.error", new JsonObject { ["code"] = "mempool_limit_exceeded", ["limit"] = 100 });
                                sub.PoolStopped = true; sub.Items.Clear(); sub.Pool = null; continue;
                            }
                            if (!sub.PoolStarted)
                            {
                                Event(sub, "mempool.snapshot", new JsonObject { ["items"] = new JsonArray(matched.Values.Select(x => (JsonNode?)x.DeepClone()).ToArray()) });
                                Event(sub, "mempool.ready", new JsonObject());
                                sub.PoolStarted = true;
                            }
                            else
                            {
                                var removed = sub.Items.Keys.Except(matched.Keys).ToArray();
                                if (removed.Length > 0) Event(sub, "mempool.removed", new JsonObject { ["txIds"] = new JsonArray(removed.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()) });
                                foreach (var item in matched.Where(x => !sub.Items.TryGetValue(x.Key, out var old) || !JsonNode.DeepEquals(old, x.Value)))
                                    Event(sub, "mempool.added", (JsonObject)item.Value.DeepClone());
                            }
                            sub.Items = matched; sub.Pool = snapshot;
                        }
                    }
                    if (blocks.Completion.IsCompleted) { lifetime.Cancel(); return; }
                } while (await timer.WaitForNextTickAsync(lifetime.Token));
            }
            finally { unsubscribe(); lifetime.Cancel(); }
        }
    }
}
