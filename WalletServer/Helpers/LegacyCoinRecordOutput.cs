using chia.dotnet;

namespace WalletServer.Helpers;

// Preserve the JSON contract of the old /Wallet/records endpoint. The SDK's
// BigInteger and computed CoinId properties serialize differently under STJ.
public sealed record LegacyCoinOutput(string ParentCoinInfo, string PuzzleHash,
    ulong Amount, string AmountHex, string Name);

public sealed record LegacyCoinRecordOutput(LegacyCoinOutput Coin,
    uint ConfirmedBlockIndex, uint SpentBlockIndex, bool Spent, bool Coinbase,
    ulong Timestamp, DateTime DateTimestamp)
{
    public static LegacyCoinRecordOutput FromPageRow(ChiaCoinStore.PageRow row)
    {
        var record = row.Record;
        var amount = checked((ulong)record.Coin.Amount);
        var hex = amount.ToString("X", System.Globalization.CultureInfo.InvariantCulture);
        if ((hex.Length & 1) != 0) hex = "0" + hex;
        return new(new LegacyCoinOutput(record.Coin.ParentCoinInfo, record.Coin.PuzzleHash,
            amount, hex, Convert.ToHexString(row.CoinId)), record.ConfirmedBlockIndex,
            record.SpentBlockIndex, record.Spent, record.Coinbase, record.Timestamp,
            record.DateTimestamp);
    }
}
