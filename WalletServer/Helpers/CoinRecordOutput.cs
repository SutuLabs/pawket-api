using chia.dotnet;

namespace WalletServer.Helpers;

// Keep the existing CoinRecord JSON shape while computing its derived values once per cached row.
public sealed record CoinAmountOutput(bool IsEven, bool IsOne, bool IsPowerOfTwo, bool IsZero, int Sign);

public sealed record CoinOutput(string ParentCoinInfo, string PuzzleHash, CoinAmountOutput Amount,
    string AmountHex, string Name, byte[] CoinId);

public sealed record CoinRecordOutput(CoinOutput Coin, uint ConfirmedBlockIndex, uint SpentBlockIndex,
    bool Spent, bool Coinbase, ulong Timestamp, DateTime DateTimestamp)
{
    public static CoinRecordOutput FromPageRow(ChiaCoinStore.PageRow row)
    {
        var record = row.Record;
        var coin = record.Coin;
        var amount = coin.Amount;
        var outputCoin = new CoinOutput(coin.ParentCoinInfo, coin.PuzzleHash,
            new CoinAmountOutput(amount.IsEven, amount.IsOne, amount.IsPowerOfTwo, amount.IsZero, amount.Sign),
            coin.AmountHex, Convert.ToHexString(row.CoinId), row.CoinId);
        return new CoinRecordOutput(outputCoin, record.ConfirmedBlockIndex, record.SpentBlockIndex,
            record.Spent, record.Coinbase, record.Timestamp, record.DateTimestamp);
    }
}
