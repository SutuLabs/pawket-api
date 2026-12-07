using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

if (args.Length < 2 || args[0] is not ("bench" or "serve" or "load"))
{
    Console.Error.WriteLine("Usage: JsonFastPathBench <bench|serve> <response.json> | load <base-url> <json|bytes> <workers> <seconds>");
    return 2;
}

if (args[0] == "load")
{
    if (args.Length != 5 || !int.TryParse(args[3], out var workers) || !int.TryParse(args[4], out var seconds))
        return 2;
    using var client = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = workers })
    {
        BaseAddress = new Uri(args[1]), Timeout = TimeSpan.FromSeconds(15),
    };
    var errors = new ConcurrentBag<string>();
    var timer = Stopwatch.StartNew();
    var count = 0;
    await Task.WhenAll(Enumerable.Range(0, workers).Select(async _ =>
    {
        while (timer.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            try
            {
                using var response = await client.GetAsync(args[2], HttpCompletionOption.ResponseContentRead);
                if (!response.IsSuccessStatusCode) errors.Add(response.StatusCode.ToString());
                Interlocked.Increment(ref count);
            }
            catch (Exception ex) { errors.Add(ex.GetType().Name); }
        }
    }));
    Console.WriteLine($"mode={args[2]} workers={workers} count={count} rps={count / timer.Elapsed.TotalSeconds:F1} errors={errors.Count}");
    return errors.IsEmpty ? 0 : 1;
}

var fixture = File.ReadAllBytes(args[1]);
using var document = JsonDocument.Parse(fixture);
var root = document.RootElement;
var group = root.GetProperty("coins")[0];
var inputs = group.GetProperty("records").EnumerateArray().Select(item =>
{
    var coin = item.GetProperty("coin");
    var amount = coin.GetProperty("amount");
    return new RecordInput(
        coin.GetProperty("parentCoinInfo").GetString()!, coin.GetProperty("puzzleHash").GetString()!,
        coin.GetProperty("amountHex").GetString()!,
        new AmountOutput(amount.GetProperty("isEven").GetBoolean(), amount.GetProperty("isOne").GetBoolean(),
            amount.GetProperty("isPowerOfTwo").GetBoolean(), amount.GetProperty("isZero").GetBoolean(),
            amount.GetProperty("sign").GetInt32()),
        item.GetProperty("confirmedBlockIndex").GetUInt32(), item.GetProperty("spentBlockIndex").GetUInt32(),
        item.GetProperty("spent").GetBoolean(), item.GetProperty("coinbase").GetBoolean(),
        item.GetProperty("timestamp").GetUInt64(), item.GetProperty("dateTimestamp").GetString()!);
}).ToArray();

ResponseOutput Project()
{
    var records = new RecordOutput[inputs.Length];
    Span<byte> coinData = stackalloc byte[72];
    for (var i = 0; i < inputs.Length; i++)
    {
        var input = inputs[i];
        var parent = Convert.FromHexString(input.ParentCoinInfo.AsSpan(2));
        var puzzle = Convert.FromHexString(input.PuzzleHash.AsSpan(2));
        var amount = Convert.FromHexString(input.AmountHex);
        parent.CopyTo(coinData);
        puzzle.CopyTo(coinData[32..]);
        amount.CopyTo(coinData[64..]);
        var id = SHA256.HashData(coinData[..(64 + amount.Length)]);
        var coin = new CoinOutput(input.ParentCoinInfo, input.PuzzleHash, input.Amount,
            input.AmountHex, Convert.ToHexString(id), Convert.ToBase64String(id));
        records[i] = new RecordOutput(coin, input.ConfirmedBlockIndex, input.SpentBlockIndex,
            input.Spent, input.Coinbase, input.Timestamp, input.DateTimestamp);
    }
    return new ResponseOutput(root.GetProperty("snapshotHeight").GetUInt32(),
        root.GetProperty("snapshotHeaderHash").GetString()!,
        [new PageOutput(group.GetProperty("puzzleHash").GetString()!, records)],
        root.GetProperty("nextCursor").GetString());
}

var projected = Project();
var typeInfo = FastJsonContext.Default.ResponseOutput;
var bytes = JsonSerializer.SerializeToUtf8Bytes(projected, typeInfo);
Console.WriteLine($"records={inputs.Length} bytes={bytes.Length} matchesFixture={bytes.AsSpan().SequenceEqual(fixture)}");
if (!bytes.AsSpan().SequenceEqual(fixture))
{
    var offset = 0;
    while (offset < Math.Min(bytes.Length, fixture.Length) && bytes[offset] == fixture[offset]) offset++;
    Console.WriteLine($"firstDifference={offset} actual={System.Text.Encoding.UTF8.GetString(bytes.AsSpan(Math.Max(0, offset - 32), Math.Min(96, bytes.Length - Math.Max(0, offset - 32))))} expected={System.Text.Encoding.UTF8.GetString(fixture.AsSpan(Math.Max(0, offset - 32), Math.Min(96, fixture.Length - Math.Max(0, offset - 32))))}");
    return 1;
}

if (args[0] == "serve")
{
    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.UseUrls("http://0.0.0.0:8080");
    var app = builder.Build();
    app.MapGet("/json", () => Results.Json(projected, typeInfo));
    app.MapGet("/bytes", () => Results.Bytes(bytes, "application/json"));
    await app.RunAsync();
    return 0;
}

static void Run(string name, Action action)
{
    for (var i = 0; i < 1000; i++) action();
    GC.Collect();
    var allocated = GC.GetAllocatedBytesForCurrentThread();
    var timer = Stopwatch.StartNew();
    var count = 0;
    do { action(); count++; } while (timer.Elapsed < TimeSpan.FromSeconds(4));
    Console.WriteLine($"{name}: {count / timer.Elapsed.TotalSeconds:F1} ops/s, {(GC.GetAllocatedBytesForCurrentThread() - allocated) / count:N0} B/op");
}

Run("project one hash", () => _ = Project());
Run("serialize projected", () => _ = JsonSerializer.SerializeToUtf8Bytes(projected, typeInfo));
Run("copy prebuilt bytes", () => _ = bytes.AsSpan().ToArray());
return 0;

internal sealed record RecordInput(string ParentCoinInfo, string PuzzleHash, string AmountHex,
    AmountOutput Amount, uint ConfirmedBlockIndex, uint SpentBlockIndex,
    bool Spent, bool Coinbase, ulong Timestamp, string DateTimestamp);
internal sealed record ResponseOutput(uint SnapshotHeight, string SnapshotHeaderHash,
    PageOutput[] Coins, string? NextCursor);
internal sealed record PageOutput(string PuzzleHash, RecordOutput[] Records);
internal sealed record RecordOutput(CoinOutput Coin, uint ConfirmedBlockIndex, uint SpentBlockIndex,
    bool Spent, bool Coinbase, ulong Timestamp, string DateTimestamp);
internal sealed record CoinOutput(string ParentCoinInfo, string PuzzleHash, AmountOutput Amount,
    string AmountHex, string Name, string CoinId);
internal sealed record AmountOutput(bool IsEven, bool IsOne, bool IsPowerOfTwo, bool IsZero, int Sign);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ResponseOutput))]
internal partial class FastJsonContext : JsonSerializerContext;
