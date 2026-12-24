using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace WalletServer.Helpers;

public sealed record BlockNotice(
    [property: JsonPropertyName("h")] uint Height,
    [property: JsonPropertyName("t")] int IsTransactionBlock,
    [property: JsonIgnore] string HeaderHash,
    [property: JsonIgnore] bool Reorg = false);

/// <summary>One node observer broadcasts new main-chain blocks to all SSE subscribers.</summary>
public sealed class BlockNoticeService(ChiaCoinStore store, ChiaRpcClient rpc,
    ILogger<BlockNoticeService> logger) : BackgroundService
{
    private readonly object gate = new();
    private readonly HashSet<Channel<BlockNotice>> subscribers = [];

    public ChannelReader<BlockNotice> Subscribe(out Action unsubscribe)
    {
        var channel = Channel.CreateBounded<BlockNotice>(new BoundedChannelOptions(256)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        lock (gate) subscribers.Add(channel);
        unsubscribe = () =>
        {
            lock (gate) subscribers.Remove(channel);
            channel.Writer.TryComplete();
        };
        return channel.Reader;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ChiaCoinStore.ChainPoint? observed = null;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var db = store.Open();
                    var latest = store.GetMainChainPoint(db);
                    if (latest is not null)
                    {
                        if (observed is null) observed = latest;
                        else if (latest != observed)
                        {
                            var oldStillMain = store.GetMainChainPoint(db, observed.Height)?.HeaderHash ==
                                observed.HeaderHash;
                            var start = oldStillMain && latest.Height > observed.Height
                                ? observed.Height + 1 : latest.Height;
                            // Fetch in bounded ranges so a node catching up cannot create an enormous RPC response.
                            for (var from = start; from <= latest.Height;)
                            {
                                var end = (uint)Math.Min((ulong)latest.Height + 1, (ulong)from + 100);
                                var notices = await rpc.GetBlockNotices(from, end, stoppingToken);
                                if (notices.Length != end - from ||
                                    notices[0].Height != from || notices[^1].Height != end - 1)
                                    throw new InvalidDataException("Incomplete Chia block records");
                                foreach (var notice in notices) Broadcast(notice with { Reorg = !oldStillMain });
                                if (end > latest.Height) break;
                                from = end;
                            }
                            observed = latest;
                        }
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex) { logger.LogWarning(ex, "Block notification observation failed"); }
                if (!await timer.WaitForNextTickAsync(stoppingToken)) break;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private void Broadcast(BlockNotice notice)
    {
        lock (gate)
        {
            foreach (var channel in subscribers.ToArray())
            {
                if (channel.Writer.TryWrite(notice)) continue;
                // A slow client must reconnect and reconcile its coin snapshot.
                subscribers.Remove(channel);
                channel.Writer.TryComplete();
            }
        }
    }
}
