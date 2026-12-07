using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;

if (args.Length == 3 && args[0] == "inspect")
{
    using var db = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = args[1], Mode = SqliteOpenMode.ReadOnly,
    }.ToString());
    db.Open();
    using var command = db.CreateCommand();
    command.CommandText = "SELECT COUNT(*) FROM coin_record WHERE puzzle_hash=$hash";
    var hash = args[2].StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? args[2][2..] : args[2];
    command.Parameters.AddWithValue("$hash", Convert.FromHexString(hash));
    var timer = Stopwatch.StartNew();
    var count = Convert.ToInt64(command.ExecuteScalar());
    Console.WriteLine($"records={count} countMs={timer.Elapsed.TotalMilliseconds:F1}");
    command.CommandText = "EXPLAIN QUERY PLAN SELECT coin_name FROM coin_record WHERE puzzle_hash=$hash";
    using var plan = command.ExecuteReader();
    while (plan.Read()) Console.WriteLine(plan.GetString(3));
    return 0;
}

const string largeHint = "0x82b7ad4c410fa706301cc4a1fc3cc0b34f1808813f8ab3a0e6774aed7b0f7131";
if (args.Length != 4 || !new[] { "page", "addresses", "ahead", "distinct", "records-large", "records-small" }.Contains(args[1])
    || !int.TryParse(args[2], out var concurrency) || concurrency is < 1 or > 200
    || !int.TryParse(args[3], out var seconds) || seconds is < 1 or > 120)
{
    Console.Error.WriteLine("Usage: WalletCoinsLoad <base-url> <page|addresses|ahead|distinct|records-large|records-small> <concurrency:1-200> <seconds:1-120>");
    return 2;
}

using var client = new HttpClient(new SocketsHttpHandler
{
    MaxConnectionsPerServer = Math.Max(128, concurrency),
    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
})
{
    BaseAddress = new Uri(args[0].TrimEnd('/') + "/"),
    Timeout = TimeSpan.FromSeconds(args[1] == "records-large" ? 60 : 15),
};

async Task<JsonDocument> InitialPage(object request)
{
    using var response = await client.PostAsJsonAsync("Wallet/coins", request);
    response.EnsureSuccessStatusCode();
    return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
}

var mode = args[1];
var requests = new List<object>();
if (mode == "page")
{
    using var first = await InitialPage(new { puzzleHash = largeHint, matchBy = "hint", pageLength = 100 });
    var cursor = first.RootElement.GetProperty("nextCursor").GetString()
        ?? throw new InvalidOperationException("Large hint has no second page");
    requests.Add(new { puzzleHash = largeHint, matchBy = "hint", pageLength = 100, cursor });
}
else if (mode == "ahead")
{
    using var first = await InitialPage(new { puzzleHash = largeHint });
    var height = first.RootElement.GetProperty("snapshotHeight").GetUInt32();
    requests.Add(new { puzzleHash = largeHint, height = height + 10,
        headerHash = "0x" + new string('0', 64) });
    using var sample = await client.PostAsJsonAsync("Wallet/coins", requests[0]);
    using var sampleBody = JsonDocument.Parse(await sample.Content.ReadAsStringAsync());
    if ((int)sample.StatusCode != 409
        || sampleBody.RootElement.GetProperty("code").GetString() != "server_behind")
        throw new InvalidOperationException("Ahead request did not return server_behind");
}
else if (mode == "distinct")
{
    var databasePath = Environment.GetEnvironmentVariable("CHIA_DB_PATH")
        ?? "/chia/db/blockchain_v2_mainnet.sqlite";
    using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadOnly,
    }.ToString()))
    {
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT DISTINCT puzzle_hash FROM coin_record LIMIT 100000";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var hash = reader.GetFieldValue<byte[]>(0);
            if (hash.Length == 32)
                requests.Add(new { puzzleHash = "0x" + Convert.ToHexString(hash).ToLowerInvariant(), pageLength = 100 });
        }
    }
    if (requests.Count < 1000)
        throw new InvalidOperationException($"Only {requests.Count} distinct puzzle hashes found");
}
else if (mode == "records-large")
{
    requests.Add(new { puzzleHashes = new[]
        { "0x0001be99772fc31fc2beb6d999a23924c06a149f15b72b4372312a6463fb37da" },
        includeSpentCoins = true, pageLength = 100 });
}
else if (mode == "records-small")
{
    using var first = await InitialPage(new { puzzleHash = largeHint, matchBy = "hint", pageLength = 1 });
    var hash = first.RootElement.GetProperty("coins")[0].GetProperty("records")[0]
        .GetProperty("coin").GetProperty("puzzleHash").GetString()!;
    requests.Add(new { puzzleHashes = new[] { hash }, includeSpentCoins = true, pageLength = 100 });
}
else
{
    using var first = await InitialPage(new { puzzleHash = largeHint, matchBy = "hint", pageLength = 1000 });
    var hashes = first.RootElement.GetProperty("coins").EnumerateArray()
        .SelectMany(group => group.GetProperty("records").EnumerateArray()
            .Select(record => record.GetProperty("coin").GetProperty("puzzleHash").GetString()!))
        .Distinct(StringComparer.OrdinalIgnoreCase).Take(500).ToArray();
    if (hashes.Length < 10) throw new InvalidOperationException($"Only {hashes.Length} distinct addresses found");
    requests.AddRange(hashes.Select(hash => (object)new { puzzleHash = hash, pageLength = 100 }));
}

var latencies = new ConcurrentBag<double>();
var statuses = new ConcurrentDictionary<string, int>();
var failures = new ConcurrentBag<string>();
var coinLoad = new ConcurrentBag<double>();
var controlLatencies = new ConcurrentBag<double>();
var controlStatuses = new ConcurrentDictionary<string, int>();
var expectedStatus = mode == "ahead" ? 409 : 200;
var endpoint = mode.StartsWith("records", StringComparison.Ordinal) ? "Wallet/records" : "Wallet/coins";
var deadline = Stopwatch.StartNew();
var total = 0;
var nextDistinct = -1;
var workers = Enumerable.Range(0, concurrency).Select(async worker =>
{
    var index = worker;
    while (deadline.Elapsed < TimeSpan.FromSeconds(seconds))
    {
        var requestIndex = mode == "distinct" ? Interlocked.Increment(ref nextDistinct) : index % requests.Count;
        if (requestIndex >= requests.Count) break;
        var request = requests[requestIndex];
        if (mode != "distinct") index += concurrency;
        var timer = Stopwatch.StartNew();
        try
        {
            using var response = await client.PostAsJsonAsync(endpoint, request);
            await response.Content.ReadAsByteArrayAsync();
            timer.Stop();
            latencies.Add(timer.Elapsed.TotalMilliseconds);
            statuses.AddOrUpdate(((int)response.StatusCode).ToString(), 1, (_, count) => count + 1);
            if (response.Headers.TryGetValues("Server-Timing", out var timing))
            {
                var item = timing.FirstOrDefault()?.Split(',').FirstOrDefault(x => x.TrimStart().StartsWith("coin-load;dur="));
                if (item is not null && double.TryParse(item.Split('=')[1],
                    System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value))
                    coinLoad.Add(value);
            }
        }
        catch (Exception ex)
        {
            statuses.AddOrUpdate(ex.GetType().Name, 1, (_, count) => count + 1);
            failures.Add($"index={requestIndex} request={request} error={ex.GetType().Name}: {ex.Message}");
        }
        Interlocked.Increment(ref total);
    }
}).ToArray();
var control = mode == "records-large" ? Task.Run(async () =>
{
    var probe = new { puzzleHash = "0x" + new string('f', 64) };
    while (deadline.Elapsed < TimeSpan.FromSeconds(seconds))
    {
        var timer = Stopwatch.StartNew();
        try
        {
            using var response = await client.PostAsJsonAsync("Wallet/coins", probe);
            await response.Content.ReadAsByteArrayAsync();
            controlLatencies.Add(timer.Elapsed.TotalMilliseconds);
            controlStatuses.AddOrUpdate(((int)response.StatusCode).ToString(), 1, (_, count) => count + 1);
        }
        catch (Exception ex)
        {
            controlStatuses.AddOrUpdate(ex.GetType().Name, 1, (_, count) => count + 1);
        }
        await Task.Delay(100);
    }
}) : Task.CompletedTask;
await Task.WhenAll(workers);
await control;

static double Percentile(double[] sorted, double quantile) => sorted.Length == 0 ? 0
    : sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(quantile * sorted.Length) - 1)];

var times = latencies.OrderBy(x => x).ToArray();
var loads = coinLoad.OrderBy(x => x).ToArray();
var controls = controlLatencies.OrderBy(x => x).ToArray();
Console.WriteLine(JsonSerializer.Serialize(new
{
    mode, concurrency,
    activeSeconds = Math.Round(Math.Min(seconds, deadline.Elapsed.TotalSeconds), 2),
    drainedSeconds = Math.Round(deadline.Elapsed.TotalSeconds, 2),
    distinctRequests = requests.Count, total,
    offeredRps = Math.Round(total / Math.Min(seconds, deadline.Elapsed.TotalSeconds), 1),
    statuses = statuses.OrderBy(x => x.Key).ToDictionary(x => x.Key, x => x.Value),
    failures = failures.Take(10).ToArray(),
    expectedStatus,
    latencyMs = new { p50 = Percentile(times, .5), p95 = Percentile(times, .95),
        p99 = Percentile(times, .99), max = times.LastOrDefault() },
    coinLoadMs = new { samples = loads.Length, p50 = Percentile(loads, .5), p95 = Percentile(loads, .95) },
    control = new { samples = controls.Length,
        statuses = controlStatuses.OrderBy(x => x.Key).ToDictionary(x => x.Key, x => x.Value),
        p50Ms = Percentile(controls, .5), p95Ms = Percentile(controls, .95),
        maxMs = controls.LastOrDefault() },
}));
return statuses.Count == 1 && statuses.TryGetValue(expectedStatus.ToString(), out var successes)
    && successes == total
    && (mode != "records-large" || (controlStatuses.Count == 1
        && controlStatuses.TryGetValue("200", out var controlSuccesses)
        && controlSuccesses == controls.Length)) ? 0 : 1;
