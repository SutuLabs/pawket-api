using System.Threading.Channels;

namespace WalletServer.Helpers;

/// <summary>Notification inputs, shared by the live observer and deterministic transport tests.</summary>
internal interface IWalletNotifications
{
    PoolSnapshot? Pool { get; }
    ChannelReader<BlockNotice> SubscribeBlocks(out Action unsubscribe);
    bool Matches(BlockNotice block, CoinSubscription filter);
}

internal sealed class WalletNotifications(MempoolObserver pool, BlockNoticeService blocks,
    ChainChangeCache changes) : IWalletNotifications
{
    public PoolSnapshot? Pool => pool.Current;
    public ChannelReader<BlockNotice> SubscribeBlocks(out Action unsubscribe) => blocks.Subscribe(out unsubscribe);
    public bool Matches(BlockNotice block, CoinSubscription filter) => changes.Matches(block, filter);
}
