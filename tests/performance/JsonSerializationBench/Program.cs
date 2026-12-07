using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using chia.dotnet;

if (args.Length != 1)
{
    Console.Error.WriteLine("Usage: JsonSerializationBench <saved Wallet/coins response.json>");
    return 2;
}

using var document = JsonDocument.Parse(File.ReadAllBytes(args[0]));
var root = document.RootElement;
var group = root.GetProperty("coins")[0];
var records = group.GetProperty("records").EnumerateArray().Select(item =>
{
    var coin = item.GetProperty("coin");
    return new CoinRecord
    {
        Coin = new Coin
        {
            ParentCoinInfo = coin.GetProperty("parentCoinInfo").GetString()!,
            PuzzleHash = coin.GetProperty("puzzleHash").GetString()!,
            Amount = new BigInteger(Convert.FromHexString(coin.GetProperty("amountHex").GetString()!),
                isUnsigned: true, isBigEndian: true),
        },
        ConfirmedBlockIndex = item.GetProperty("confirmedBlockIndex").GetUInt32(),
        SpentBlockIndex = item.GetProperty("spentBlockIndex").GetUInt32(),
        Spent = item.GetProperty("spent").GetBoolean(),
        Coinbase = item.GetProperty("coinbase").GetBoolean(),
        Timestamp = item.GetProperty("timestamp").GetUInt64(),
    };
}).ToArray();
var response = new GetCoinsResponse(
    root.GetProperty("snapshotHeight").GetUInt32(),
    root.GetProperty("snapshotHeaderHash").GetString()!,
    [new CoinPageInfo(group.GetProperty("puzzleHash").GetString()!, records)],
    root.GetProperty("nextCursor").GetString());
var typeInfo = BenchJsonContext.Default.GetCoinsResponse;
var baseline = JsonSerializer.SerializeToUtf8Bytes(response, typeInfo);
Console.WriteLine($"records={records.Length} jsonBytes={baseline.Length} matchesFixture={baseline.AsSpan().SequenceEqual(File.ReadAllBytes(args[0]))}");

static void Run(string name, Action action)
{
    for (var i = 0; i < 1000; i++) action();
    GC.Collect();
    GC.WaitForPendingFinalizers();
    var startAllocated = GC.GetAllocatedBytesForCurrentThread();
    var timer = Stopwatch.StartNew();
    var count = 0;
    do { action(); count++; } while (timer.Elapsed < TimeSpan.FromSeconds(4));
    var allocated = GC.GetAllocatedBytesForCurrentThread() - startAllocated;
    Console.WriteLine($"{name}: {count / timer.Elapsed.TotalSeconds:F1} ops/s, {allocated / count:N0} allocated bytes/op");
}

Run("computed getters", () =>
{
    foreach (var item in records)
    {
        _ = item.Coin.AmountHex;
        _ = item.Coin.Name;
        _ = item.Coin.CoinId;
        _ = item.DateTimestamp;
    }
});
Run("amountHex only", () =>
{
    foreach (var item in records) _ = item.Coin.AmountHex;
});
Run("name only", () =>
{
    foreach (var item in records) _ = item.Coin.Name;
});
Run("coinId only", () =>
{
    foreach (var item in records) _ = item.Coin.CoinId;
});
Run("dateTimestamp only", () =>
{
    foreach (var item in records) _ = item.DateTimestamp;
});
Run("serialize bytes", () => _ = JsonSerializer.SerializeToUtf8Bytes(response, typeInfo));
Run("serialize stream", () =>
{
    using var stream = new MemoryStream(baseline.Length);
    JsonSerializer.SerializeAsync(stream, response, typeInfo).GetAwaiter().GetResult();
});

return 0;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(GetCoinsResponse))]
internal partial class BenchJsonContext : JsonSerializerContext;

internal sealed record CoinPageInfo(string PuzzleHash, CoinRecord[] Records);
internal sealed record GetCoinsResponse(uint SnapshotHeight, string SnapshotHeaderHash,
    CoinPageInfo[] Coins, string? NextCursor);
