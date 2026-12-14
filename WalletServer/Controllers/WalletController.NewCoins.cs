using System.Globalization;
using System.Net.Http;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using chia.dotnet;
using Prometheus;
using WalletServer.Helpers;

namespace WalletServer.Controllers;

public partial class WalletController
{
    private const string ByHashes = "by_hashes";
    private const string ByIds = "by_ids";
    private static readonly Histogram CoinSqlDuration = Metrics.CreateHistogram(
        "wallet_coin_sql_duration_seconds", "SQLite coin query duration.",
        new HistogramConfiguration { LabelNames = ["endpoint"] });
    private static readonly Histogram SpendRpcDuration = Metrics.CreateHistogram(
        "wallet_coin_spend_rpc_duration_seconds", "Chia puzzle and solution RPC duration.",
        new HistogramConfiguration { LabelNames = ["endpoint"] });
    private static readonly Counter SpendRpcTotal = Metrics.CreateCounter(
        "wallet_coin_spend_rpc_total", "Chia puzzle and solution RPC calls by outcome.",
        new CounterConfiguration { LabelNames = ["endpoint", "outcome"] });
    private static readonly Counter SnapshotConflicts = Metrics.CreateCounter(
        "wallet_coin_snapshot_conflicts_total", "Coin snapshot conflicts by reason.",
        new CounterConfiguration { LabelNames = ["endpoint", "code"] });
    private static readonly Counter ReturnedCoins = Metrics.CreateCounter(
        "wallet_coin_returned_total", "Coin entries returned in successful responses.",
        new CounterConfiguration { LabelNames = ["endpoint"] });

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record CoinsByHashesRequest(string[]? hashes, string matchBy = "puzzleHash",
        uint? height = null, string? headerHash = null, int pageLength = 100, string? cursor = null);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record CoinsByIdsRequest(string[]? coinIds, uint? snapshotHeight = null,
        string? snapshotHeaderHash = null);
    public sealed record NewCoinRecord(string coinId, string parentCoinId, string puzzleHash,
        string amountHex, uint confirmedBlockIndex, uint spentBlockIndex, bool coinbase, ulong timestamp,
        string? puzzleReveal = null, string? solution = null, string[]? matchedHashes = null);
    public sealed record NewCoinsResponse(uint snapshotHeight, string snapshotHeaderHash,
        NewCoinRecord[] coins, string? nextCursor = null);
    internal sealed record NewCoinsCursor(string[] Hashes, string MatchBy, uint? Height,
        string? HeaderHash, int PageLength, uint SnapshotHeight, string SnapshotHeaderHash,
        long LastHeight, string LastCoinId);

    public async Task<ApiResponse> GetCoinsByHashes(CoinsByHashesRequest request)
    {
        if (request?.hashes is not { Length: >= 1 and <= 100 } hashes ||
            hashes.Any(h => !ValidNewHex(h, 64)) ||
            hashes.Distinct(StringComparer.OrdinalIgnoreCase).Count() != hashes.Length ||
            request.matchBy is not ("puzzleHash" or "hint" or "both") ||
            request.pageLength is < 1 or > 1000 ||
            request.height.HasValue != (request.headerHash is not null) ||
            request.headerHash is not null && !ValidNewHex(request.headerHash, 64))
            return BadRequest("Invalid request");

        NewCoinsCursor? cursor = null;
        if (request.cursor is not null)
        {
            if (request.cursor.Length > 8192) return BadRequest("Invalid cursor");
            try
            {
                var encoded = request.cursor.Replace('-', '+').Replace('_', '/');
                encoded = encoded.PadRight((encoded.Length + 3) / 4 * 4, '=');
                cursor = JsonSerializer.Deserialize(Convert.FromBase64String(encoded),
                    AotCursorJsonContext.Default.NewCoinsCursor);
            }
            catch (Exception ex) when (ex is FormatException or JsonException)
            { return BadRequest("Invalid cursor"); }
            if (cursor is null || cursor.Hashes is null || cursor.Hashes.Length != hashes.Length ||
                !cursor.Hashes.SequenceEqual(hashes, StringComparer.OrdinalIgnoreCase) ||
                cursor.MatchBy != request.matchBy || cursor.Height != request.height ||
                !string.Equals(cursor.HeaderHash, request.headerHash, StringComparison.OrdinalIgnoreCase) ||
                cursor.PageLength != request.pageLength ||
                !ValidNewHex(cursor.SnapshotHeaderHash.Unprefix0x(), 64) ||
                !ValidNewHex(cursor.LastCoinId, 64) || cursor.LastHeight < 0 ||
                request.height > cursor.SnapshotHeight)
                return BadRequest("Invalid cursor");
        }

        using var db = coinStore.Open();
        using var tx = db.BeginTransaction(deferred: true);
        var point = cursor is null
            ? chainPoints.GetLatest(coinStore, db, tx, request.height)
            : coinStore.GetMainChainPoint(db, cursor.SnapshotHeight, tx);
        if (point is null || cursor is not null &&
            !string.Equals(point.HeaderHash, cursor.SnapshotHeaderHash, StringComparison.OrdinalIgnoreCase))
            return SnapshotConflict(ByHashes, "snapshot_mismatch");
        var heightError = CheckNewHeight(request.height, point.Height, ByHashes);
        if (heightError is not null) return heightError;
        if (request.height.HasValue && !string.Equals(
            coinStore.GetMainChainPoint(db, request.height, tx)?.HeaderHash.Unprefix0x(),
            request.headerHash, StringComparison.OrdinalIgnoreCase))
            return SnapshotConflict(ByHashes, "height_hash_mismatch");

        var sqlTimer = Stopwatch.StartNew();
        ChiaCoinStore.MatchedPageRow[] rows;
        try
        {
            rows = coinStore.GetNewCoinPage(db, hashes, request.matchBy, request.height,
                point.Height, request.pageLength + 1, cursor?.LastHeight,
                cursor is null ? null : Convert.FromHexString(cursor.LastCoinId), tx);
        }
        finally { CoinSqlDuration.WithLabels(ByHashes).Observe(sqlTimer.Elapsed.TotalSeconds); }
        tx.Commit();
        var hasNext = rows.Length > request.pageLength;
        var page = rows.Take(request.pageLength).ToArray();
        var mapped = await MapNewCoins(page.Select(x => (x.Row, (string[]?)x.MatchedHashes)).ToArray(),
            ByHashes, HttpContext.RequestAborted);
        if (mapped is null) return StatusCode(502, new CoinError("spend_unavailable"));
        if (!StillMainChain(point)) return SnapshotConflict(ByHashes, "snapshot_mismatch");
        string? next = null;
        if (hasNext)
        {
            var last = page[^1].Row;
            var value = new NewCoinsCursor(hashes, request.matchBy, request.height,
                request.headerHash, request.pageLength, point.Height, point.HeaderHash,
                last.SortHeight, Convert.ToHexString(last.CoinId).ToLowerInvariant());
            next = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(value,
                AotCursorJsonContext.Default.NewCoinsCursor)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
        ReturnedCoins.WithLabels(ByHashes).Inc(mapped.Length);
        return Ok(new NewCoinsResponse(point.Height, point.HeaderHash[2..], mapped, next));
    }

    public async Task<ApiResponse> GetCoinsByIds(CoinsByIdsRequest request)
    {
        if (request?.coinIds is not { Length: >= 1 and <= 1000 } ids ||
            ids.Any(id => !ValidNewHex(id, 64)) ||
            request.snapshotHeight.HasValue != (request.snapshotHeaderHash is not null) ||
            request.snapshotHeaderHash is not null && !ValidNewHex(request.snapshotHeaderHash, 64))
            return BadRequest("Invalid request");
        using var db = coinStore.Open();
        using var tx = db.BeginTransaction(deferred: true);
        var peak = chainPoints.GetLatest(coinStore, db, tx, request.snapshotHeight);
        if (peak is null) return SnapshotConflict(ByIds, "snapshot_mismatch");
        var heightError = CheckNewHeight(request.snapshotHeight, peak.Height, ByIds);
        if (heightError is not null) return heightError;
        var point = request.snapshotHeight.HasValue
            ? coinStore.GetMainChainPoint(db, request.snapshotHeight, tx) : peak;
        if (point is null) return SnapshotConflict(ByIds, "snapshot_mismatch");
        if (request.snapshotHeight.HasValue && !string.Equals(point.HeaderHash[2..],
            request.snapshotHeaderHash, StringComparison.OrdinalIgnoreCase))
            return SnapshotConflict(ByIds, "snapshot_mismatch");
        var sqlTimer = Stopwatch.StartNew();
        Dictionary<string, ChiaCoinStore.PageRow> rowsById;
        try
        {
            rowsById = coinStore.GetCoinsByIds(db, ids.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                point.Height, tx).ToDictionary(x => Convert.ToHexString(x.CoinId), StringComparer.OrdinalIgnoreCase);
        }
        finally { CoinSqlDuration.WithLabels(ByIds).Observe(sqlTimer.Elapsed.TotalSeconds); }
        tx.Commit();
        var ordered = ids.Distinct(StringComparer.OrdinalIgnoreCase).Where(rowsById.ContainsKey)
            .Select(id => (rowsById[id], (string[]?)null)).ToArray();
        var mapped = await MapNewCoins(ordered, ByIds, HttpContext.RequestAborted);
        if (mapped is null) return StatusCode(502, new CoinError("spend_unavailable"));
        if (!StillMainChain(point)) return SnapshotConflict(ByIds, "snapshot_mismatch");
        ReturnedCoins.WithLabels(ByIds).Inc(mapped.Length);
        return Ok(new NewCoinsResponse(point.Height, point.HeaderHash[2..], mapped));
    }

    private ApiResponse SnapshotConflict(string endpoint, string code)
    {
        SnapshotConflicts.WithLabels(endpoint, code).Inc();
        return Conflict(new CoinError(code));
    }

    private ApiResponse? CheckNewHeight(uint? requested, uint server, string endpoint)
    {
        if (!requested.HasValue || requested <= server) return null;
        return requested.Value - server <= 10
            ? ServerBehind(endpoint, requested.Value, server)
            : BadRequest(new CoinError("invalid_height", requested, server));
    }

    private ApiResponse ServerBehind(string endpoint, uint requested, uint server)
    {
        SnapshotConflicts.WithLabels(endpoint, "server_behind").Inc();
        return Conflict(new CoinError("server_behind", requested, server));
    }

    private bool StillMainChain(ChiaCoinStore.ChainPoint point)
    {
        using var db = coinStore.Open();
        return string.Equals(coinStore.GetMainChainPoint(db, point.Height)?.HeaderHash,
            point.HeaderHash, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<NewCoinRecord[]?> MapNewCoins(
        (ChiaCoinStore.PageRow Row, string[]? MatchedHashes)[] rows, string endpoint,
        CancellationToken cancellation)
    {
        var result = new NewCoinRecord[rows.Length];
        using var gate = new SemaphoreSlim(8);
        var tasks = rows.Select(async (item, index) =>
        {
            var row = item.Row;
            var coin = row.Record.Coin;
            var id = Convert.ToHexString(row.CoinId).ToLowerInvariant();
            string? puzzle = null, solution = null;
            if (row.Record.SpentBlockIndex > 0)
            {
                await gate.WaitAsync(cancellation);
                var rpcTimer = Stopwatch.StartNew();
                var outcome = "error";
                try
                {
                    var spend = await client.GetPuzzleAndSolution(id, row.Record.SpentBlockIndex, cancellation);
                    if (string.IsNullOrEmpty(spend.PuzzleReveal) || string.IsNullOrEmpty(spend.Solution) ||
                        !string.Equals(ChiaCoinId.FromCoin(spend.Coin), id, StringComparison.OrdinalIgnoreCase))
                    {
                        outcome = "unavailable";
                        return false;
                    }
                    puzzle = spend.PuzzleReveal.Unprefix0x().ToLowerInvariant();
                    solution = spend.Solution.Unprefix0x().ToLowerInvariant();
                    outcome = "success";
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    outcome = "canceled";
                    throw;
                }
                catch (Exception ex) when (ex is ChiaRpcException or HttpRequestException or JsonException
                    or FormatException or InvalidOperationException or OperationCanceledException)
                {
                    if (ex is ChiaRpcException) outcome = "unavailable";
                    logger.LogWarning(ex, "Spend unavailable for coin {CoinId}", id);
                    return false;
                }
                finally
                {
                    SpendRpcDuration.WithLabels(endpoint).Observe(rpcTimer.Elapsed.TotalSeconds);
                    SpendRpcTotal.WithLabels(endpoint, outcome).Inc();
                    gate.Release();
                }
            }
            var amount = (ulong)coin.Amount;
            var amountHex = amount.ToString("x", CultureInfo.InvariantCulture);
            if (amountHex.Length % 2 != 0) amountHex = "0" + amountHex;
            result[index] = new NewCoinRecord(id, coin.ParentCoinInfo.Unprefix0x().ToLowerInvariant(),
                coin.PuzzleHash.Unprefix0x().ToLowerInvariant(), amountHex,
                row.Record.ConfirmedBlockIndex, row.Record.SpentBlockIndex,
                row.Record.Coinbase, row.Record.Timestamp, puzzle, solution,
                item.MatchedHashes is { Length: > 0 } ? item.MatchedHashes : null);
            return true;
        }).ToArray();
        var complete = await Task.WhenAll(tasks);
        return complete.All(x => x) ? result : null;
    }

    private static bool ValidNewHex(string? value, int length) => value is not null &&
        value.Length == length && value.All(Uri.IsHexDigit);
}
