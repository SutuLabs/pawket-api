using chia.dotnet;
using System.Security.Cryptography;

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
        Span<byte> coinBytes = stackalloc byte[72];
        var parent = Convert.FromHexString(record.Coin.ParentCoinInfo.AsSpan(2));
        var puzzle = Convert.FromHexString(record.Coin.PuzzleHash.AsSpan(2));
        var amountBytes = Convert.FromHexString(hex);
        parent.CopyTo(coinBytes);
        puzzle.CopyTo(coinBytes[32..]);
        amountBytes.CopyTo(coinBytes[64..]);
        var legacyName = Convert.ToHexString(SHA256.HashData(coinBytes[..(64 + amountBytes.Length)]));
        return new(new LegacyCoinOutput(record.Coin.ParentCoinInfo, record.Coin.PuzzleHash,
            amount, hex, legacyName), record.ConfirmedBlockIndex,
            record.SpentBlockIndex, record.Spent, record.Coinbase, record.Timestamp,
            record.DateTimestamp);
    }
}
