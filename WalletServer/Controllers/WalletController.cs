using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Diagnostics;
using System.Collections.Concurrent;
using chia.dotnet;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Prometheus;
using WalletServer.Helpers;

namespace WalletServer.Controllers
{
    [ApiController]
    [Route("[controller]")]
    public class WalletController : ControllerBase
    {
        private readonly ILogger<WalletController> logger;
        private readonly IMemoryCache memoryCache;
        private readonly ChiaWalletData chiaData;
        private readonly ChiaCoinStore coinStore;
        private readonly CoinSnapshotCache coinSnapshots;
        private readonly ChainPointCache chainPoints;
        private readonly FilePushLog pushLogHelper;
        private readonly OnlineCounter onlineCounter;
        private readonly AppSettings appSettings;
        private readonly FullNodeProxy client;

        private static string[] refererLabels = new[] { "referer" };

        private static readonly Counter RequestRecordCount = Metrics.CreateCounter("request_record_total", "Number of record request.", refererLabels);
        private static readonly Counter PushTxCount = Metrics.CreateCounter("push_tx_total", "Number of pushtx request.", refererLabels);
        private static readonly Counter PushTxSuccessCount = Metrics.CreateCounter("push_tx_success_total", "Number of successful pushtx request.");
        private static readonly Counter RequestPuzzleCount = Metrics.CreateCounter("request_puzzle_total", "Number of puzzle request.", refererLabels);
        private static readonly Counter RequestCoinSolutionCount = Metrics.CreateCounter("request_coin_solution_total", "Number of CoinSolution request.", refererLabels);
        private static readonly Counter RequestBlockCount = Metrics.CreateCounter("request_block_total", "Number of Block request.", refererLabels);
        private static readonly Counter RequestOfferUploadCount = Metrics.CreateCounter("request_offer_upload_total", "Number of offer upload request.", refererLabels);
        private static readonly SemaphoreSlim RecordsDatabaseGate = new(
            Math.Max(4, Environment.ProcessorCount * 2));
        private static readonly ConcurrentDictionary<string, RecordsWork> RecordsInFlight = new();
        private record RecordsDbResult(GetRecordsResponse Response, double QueueMs, double PageMs, double BalanceMs);
        private sealed class RecordsWork
        {
            private readonly object gate = new();
            private int clients;
            private bool closed;
            public readonly CancellationTokenSource Cancellation = new();
            public readonly Lazy<Task<RecordsDbResult>> Task;

            public RecordsWork(Func<RecordsWork, Task<RecordsDbResult>> run) =>
                Task = new Lazy<Task<RecordsDbResult>>(() => run(this), LazyThreadSafetyMode.ExecutionAndPublication);

            public bool TryJoin()
            {
                lock (gate)
                {
                    if (closed) return false;
                    clients++;
                    return true;
                }
            }

            public bool Leave()
            {
                lock (gate)
                {
                    if (--clients != 0) return false;
                    closed = true;
                }
                Cancellation.Cancel();
                return true;
            }
        }

        private static void RemoveRecordsWork(string key, RecordsWork work) =>
            ((ICollection<KeyValuePair<string, RecordsWork>>)RecordsInFlight)
                .Remove(new KeyValuePair<string, RecordsWork>(key, work));

        public WalletController(
            ILogger<WalletController> logger,
            IMemoryCache memoryCache,
            ChiaWalletData chiaData,
            ChiaCoinStore coinStore,
            CoinSnapshotCache coinSnapshots,
            ChainPointCache chainPoints,
            FilePushLog pushLogHelper,
            OnlineCounter onlineCounter,
            FullNodeProxy client,
            IOptions<AppSettings> appSettings)
        {
            this.logger = logger;
            this.memoryCache = memoryCache;
            this.chiaData = chiaData;
            this.coinStore = coinStore;
            this.coinSnapshots = coinSnapshots;
            this.chainPoints = chainPoints;
            this.pushLogHelper = pushLogHelper;
            this.onlineCounter = onlineCounter;
            this.appSettings = appSettings.Value;
            this.client = client;
        }

        public record GetRecordsRequest(
            string[] puzzleHashes,
            long? startHeight = null,
            ulong? endHeight = null,
            long? pageStart = null,
            int? pageLength = null,
            bool includeSpentCoins = false,
            bool hint = false)
        {
            [JsonExtensionData]
            public Dictionary<string, JsonElement>? Extra { get; init; }
        }
        public record GetRecordsResponse(long peekHeight, CoinRecordInfo[] coins);
        public record CoinRecordInfo(string puzzleHash, CoinRecord[] records, long? balance, FullBalanceInfo? balanceInfo);
        internal record RecordsCacheKey(long peak, string[] puzzleHashes, long? startHeight,
            ulong? endHeight, long? pageStart, int? pageLength, bool includeSpentCoins, bool hint);
        public record GetCoinsRequest(
            string puzzleHash,
            string matchBy = "puzzleHash",
            uint? height = null,
            string? headerHash = null,
            int pageLength = 100,
            string? cursor = null)
        {
            [JsonExtensionData]
            public Dictionary<string, JsonElement>? Extra { get; init; }
        }
        public record CoinPageInfo(string puzzleHash, CoinRecord[] records);
        public record GetCoinsResponse(uint snapshotHeight, string snapshotHeaderHash,
            CoinPageInfo[] coins, string? nextCursor);
        public record CoinError(string code, uint? requestedHeight = null, uint? serverHeight = null);
        internal record CoinsCursor(string PuzzleHash, string MatchBy, uint? Height,
            string? HeaderHash, int PageLength, uint SnapshotHeight,
            string SnapshotHeaderHash, int NextIndex);

        private const int MaxCoinCount = 100;

        [HttpPost("records")]
        public async Task<ActionResult> GetRecords(GetRecordsRequest request)
        {
            var timing = Stopwatch.StartNew();
            if (request is null || request.puzzleHashes is null || request.puzzleHashes.Length == 0)
                return BadRequest("Invalid request");
            if (request.puzzleHashes.Length > 300)
                return BadRequest("Valid puzzle hash number per request is 300");
            if (request.pageLength > 1000)
                return BadRequest("Invalid page length");
            if (!ValidHeights(request.startHeight, request.endHeight)) return BadRequest("Invalid height range");

            var remoteIpAddress = this.HttpContext.GetRealIp();
            this.onlineCounter.Renew(remoteIpAddress, request.puzzleHashes[0], request.puzzleHashes.Length);
            this.logger.LogDebug($"[{DateTime.UtcNow.ToShortTimeString()}]From {remoteIpAddress} request {request.puzzleHashes.FirstOrDefault()}"
                + $"[{request.puzzleHashes.Length}], includeSpent = {request.includeSpentCoins}");

            RequestRecordCount.WithLabels(this.HttpContext.GetReferer(logger)).Inc();
            var peak = await this.chiaData.GetPeakHeight();
            var rpcMs = timing.Elapsed.TotalMilliseconds;
            if (HasDeprecatedFields(request.Extra))
                return Ok(new GetRecordsResponse(peak, Array.Empty<CoinRecordInfo>()));
            if (request.puzzleHashes.Any(hash => !IsValidHash(hash)))
                return BadRequest("Invalid puzzle hash");

            var key = JsonSerializer.Serialize(new RecordsCacheKey(peak, request.puzzleHashes,
                request.startHeight, request.endHeight, request.pageStart, request.pageLength,
                request.includeSpentCoins, request.hint), AotCursorJsonContext.Default.RecordsCacheKey);
            RecordsWork pending;
            while (true)
            {
                pending = RecordsInFlight.GetOrAdd(key, cacheKey => new RecordsWork(work => Task.Run(async () =>
                {
                    try { return await QueryRecords(request, peak, work.Cancellation.Token); }
                    finally { RemoveRecordsWork(cacheKey, work); }
                })));
                if (pending.TryJoin()) break;
                RemoveRecordsWork(key, pending);
            }
            try
            {
                var result = await pending.Task.Value.WaitAsync(HttpContext.RequestAborted);
                Response.Headers["Server-Timing"] = FormattableString.Invariant(
                    $"rpc;dur={rpcMs:F3},queue;dur={result.QueueMs:F3},page;dur={result.PageMs:F3},balance;dur={result.BalanceMs:F3},action;dur={timing.Elapsed.TotalMilliseconds:F3}");
                return Ok(result.Response);
            }
            finally
            {
                if (pending.Leave()) RemoveRecordsWork(key, pending);
            }
        }

        private async Task<RecordsDbResult> QueryRecords(GetRecordsRequest request, long peak,
            CancellationToken cancellationToken)
        {
            var timing = Stopwatch.StartNew();
            var queuedAt = timing.Elapsed.TotalMilliseconds;
            await RecordsDatabaseGate.WaitAsync(cancellationToken);
            var queueMs = timing.Elapsed.TotalMilliseconds - queuedAt;
            try
            {
                var infos = new List<CoinRecordInfo>();
                var balances = new Dictionary<string, FullBalanceInfo>(StringComparer.OrdinalIgnoreCase);
                var pageMs = 0.0;
                var balanceMs = 0.0;
                using var db = coinStore.Open();
                foreach (var hash in request.puzzleHashes)
                {
                    var queryStarted = timing.Elapsed.TotalMilliseconds;
                    var coinRecords = coinStore.GetPage(db, hash, request.hint, request.includeSpentCoins,
                        (uint?)request.startHeight, (uint?)request.endHeight, checked((uint)peak),
                        request.pageStart ?? 0, request.pageLength ?? 100,
                        cancellationToken: cancellationToken);
                    pageMs += timing.Elapsed.TotalMilliseconds - queryStarted;
                    if (coinRecords.Length == 0) continue;
                    if (!balances.TryGetValue(hash, out var balance))
                    {
                        queryStarted = timing.Elapsed.TotalMilliseconds;
                        balance = coinStore.GetBalance(db, hash, checked((uint)peak), cancellationToken);
                        balanceMs += timing.Elapsed.TotalMilliseconds - queryStarted;
                        balances.Add(hash, balance);
                    }
                    infos.Add(new CoinRecordInfo(hash, coinRecords.Select(x => x.Record).ToArray(), balance.Amount, balance));
                }
                return new RecordsDbResult(
                    new GetRecordsResponse(peak, infos.Where(_ => _.records.Length > 0).ToArray()),
                    queueMs, pageMs, balanceMs);
            }
            finally { RecordsDatabaseGate.Release(); }
        }

        /// <summary>Read a complete or incremental coin snapshot in pages.</summary>
        /// <remarks>
        /// Supply one previously observed (height, headerHash) pair to receive coins confirmed or
        /// spent after that height. Omit both for a complete fetch. matchBy is puzzleHash, hint,
        /// or both (a coin matching both appears once). pageLength defaults to 100, maximum 1000.
        /// Follow nextCursor with unchanged request fields until it is absent. The response's
        /// snapshotHeight and snapshotHeaderHash identify the completed snapshot.
        ///
        /// Client recovery: maintain your own short list of prior snapshot height/hash pairs.
        /// On 409 server_behind, wait and retry the same pair. On 409 height_hash_mismatch,
        /// try your next older pair; if none matches, fetch without
        /// a pair. On 409 snapshot_mismatch during pagination, discard all unfinished pages and
        /// retry from a saved pair. After all pages arrive, roll local coin state back to the
        /// matched height (delete later confirmations, undo later spends), apply returned coin
        /// states, and save the new snapshot in one local commit. A complete fetch replaces the
        /// local result for this lookup. Never apply a partial page set.
        /// </remarks>
        /// <response code="200">A page of coin records and the fixed snapshot identifier.</response>
        /// <response code="400">Invalid request or changed cursor parameters.</response>
        /// <response code="409">server_behind, height_hash_mismatch, or snapshot_mismatch; no coins returned.</response>
        [HttpPost("coins")]
        [ProducesResponseType(typeof(GetCoinsResponse), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        public ActionResult GetCoins(GetCoinsRequest request)
        {
            var timer = Stopwatch.StartNew();
            if (request is null || string.IsNullOrWhiteSpace(request.puzzleHash))
                return BadRequest("Invalid request");
            if (!IsValidHash(request.puzzleHash)
                || (request.height.HasValue != (request.headerHash is not null))
                || (request.headerHash is not null && !IsValidHash(request.headerHash))
                || request.matchBy is not ("puzzleHash" or "hint" or "both")
                || request.Extra?.Count > 0)
                return BadRequest("Invalid request");
            if (request.pageLength is < 1 or > 1000) return BadRequest("Invalid page length");

            CoinsCursor? previous = null;
            if (request.cursor != null)
            {
                if (request.cursor.Length > 4096) return BadRequest("Invalid cursor");
                try { previous = DecodeCursor(request.cursor); }
                catch (Exception ex) when (ex is FormatException or JsonException)
                { return BadRequest("Invalid cursor"); }
                if (previous is null || !IsValidHash(previous.PuzzleHash)
                    || !IsValidHash(previous.SnapshotHeaderHash)
                    || previous.NextIndex < 1 || previous.NextIndex > int.MaxValue - request.pageLength
                    || !previous.PuzzleHash.Equals(request.puzzleHash, StringComparison.OrdinalIgnoreCase)
                    || previous.MatchBy != request.matchBy || previous.Height != request.height
                    || !string.Equals(previous.HeaderHash, request.headerHash, StringComparison.OrdinalIgnoreCase)
                    || previous.PageLength != request.pageLength
                    || (request.height.HasValue && request.height.Value > previous.SnapshotHeight))
                    return BadRequest("Invalid cursor");
            }

            using var db = coinStore.Open();
            var dbOpenMs = timer.Elapsed.TotalMilliseconds;
            using var transaction = db.BeginTransaction(deferred: true);
            var snapshot = previous is null
                ? chainPoints.GetLatest(coinStore, db, transaction, request.height)
                : coinStore.GetMainChainPoint(db, previous.SnapshotHeight, transaction);
            if (snapshot is null) return Conflict(new CoinError("snapshot_mismatch"));
            if (previous is not null && !snapshot.HeaderHash.Equals(previous.SnapshotHeaderHash,
                    StringComparison.OrdinalIgnoreCase))
                return Conflict(new CoinError("snapshot_mismatch"));
            if (request.height.HasValue && request.height.Value > snapshot.Height)
            {
                var difference = (ulong)request.height.Value - snapshot.Height;
                if (difference <= 10)
                    return Conflict(new CoinError("server_behind", request.height.Value, snapshot.Height));
                return BadRequest(new CoinError("invalid_height", request.height.Value, snapshot.Height));
            }
            if (request.height.HasValue)
            {
                var anchor = coinStore.GetMainChainPoint(db, request.height, transaction);
                if (!string.Equals(anchor?.HeaderHash, request.headerHash, StringComparison.OrdinalIgnoreCase))
                    return Conflict(new CoinError("height_hash_mismatch"));
            }

            var chainCheckMs = timer.Elapsed.TotalMilliseconds - dbOpenMs;
            var key = $"{request.puzzleHash.ToLowerInvariant()}|{request.matchBy}|{request.height}|{request.headerHash?.ToLowerInvariant()}|{snapshot.Height}|{snapshot.HeaderHash}";
            var coinSqlMs = 0.0;
            var rows = coinSnapshots.GetOrCreate(key, () =>
            {
                var sqlTimer = Stopwatch.StartNew();
                var result = coinStore.GetCoinSnapshot(db, request.puzzleHash, request.matchBy,
                    request.height, snapshot.Height, transaction);
                coinSqlMs = sqlTimer.Elapsed.TotalMilliseconds;
                return result;
            });
            transaction.Commit();
            var start = previous?.NextIndex ?? 0;
            if (start > rows.Length) return BadRequest("Invalid cursor");
            var end = Math.Min(rows.Length, checked(start + request.pageLength));
            var page = rows.Skip(start).Take(end - start).ToArray();
            string? next = null;
            if (end < rows.Length)
            {
                next = EncodeCursor(new CoinsCursor(request.puzzleHash, request.matchBy,
                    request.height, request.headerHash, request.pageLength, snapshot.Height,
                    snapshot.HeaderHash, end));
            }
            var groups = page.Length == 0 ? Array.Empty<CoinPageInfo>() : new[]
            {
                new CoinPageInfo(request.puzzleHash, page.Select(x => x.Record).ToArray()),
            };
            Response.Headers["Server-Timing"] = FormattableString.Invariant(
                $"db-open;dur={dbOpenMs:F3},chain-check;dur={chainCheckMs:F3},coin-load;dur={coinSqlMs:F3},action;dur={timer.Elapsed.TotalMilliseconds:F3}");
            return Ok(new GetCoinsResponse(snapshot.Height, snapshot.HeaderHash, groups, next));
        }

        private static bool HasDeprecatedFields(Dictionary<string, JsonElement>? extra) =>
            extra?.Keys.Any(key => key.Equals("coinType", StringComparison.OrdinalIgnoreCase)
                || key.Equals("includeAnalysis", StringComparison.OrdinalIgnoreCase)) == true;

        private static bool IsValidHash(string? value)
        {
            if (value is null) return false;
            var hex = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? value.AsSpan(2) : value.AsSpan();
            if (hex.Length != 64) return false;
            foreach (var digit in hex)
                if (!Uri.IsHexDigit(digit)) return false;
            return true;
        }

        private static string EncodeCursor(CoinsCursor cursor) =>
            Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(cursor, AotCursorJsonContext.Default.CoinsCursor)).TrimEnd('=')
                .Replace('+', '-').Replace('/', '_');

        private static CoinsCursor? DecodeCursor(string value)
        {
            var encoded = value.Replace('-', '+').Replace('_', '/');
            encoded = encoded.PadRight((encoded.Length + 3) / 4 * 4, '=');
            return JsonSerializer.Deserialize(Convert.FromBase64String(encoded), AotCursorJsonContext.Default.CoinsCursor);
        }

        public record PushTxRequest(SpendBundleReq? bundle);
        public record PushTxResult(bool success, string? error = null);
        public record SpendBundleReq
        (
            [property: JsonPropertyName("aggregated_signature")] string AggregatedSignature,
            [property: JsonPropertyName("coin_spends")] CoinSpendReq[]? CoinSpends
        );
        public record CoinSpendReq
        (
            [property: JsonPropertyName("coin")] CoinItemReq? Coin,
            [property: JsonPropertyName("puzzle_reveal")] string PuzzleReveal,
            [property: JsonPropertyName("solution")] string Solution,
            [property: JsonPropertyName("confirmed_index")] ulong ConfirmedIndex,
            [property: JsonPropertyName("spent_index")] ulong SpentIndex,
            [property: JsonPropertyName("timestamp")] ulong Timestamp
        );
        public record CoinItemReq
        (
            [property: JsonPropertyName("amount")] ulong Amount,
            [property: JsonPropertyName("parent_coin_info")] string ParentCoinInfo,
            [property: JsonPropertyName("puzzle_hash")] string PuzzleHash
        );

        [HttpPost("pushtx")]
        public async Task<ActionResult> PushTx(PushTxRequest request)
        {
            if (request?.bundle?.CoinSpends == null) return BadRequest("Invalid request");
            PushTxCount.WithLabels(this.HttpContext.GetReferer(logger)).Inc();

            var bundle = new SpendBundle
            {
                AggregatedSignature = request.bundle.AggregatedSignature,
                CoinSpends = request.bundle.CoinSpends
                    .Select(cs => new CoinSpend
                    {
                        PuzzleReveal = cs.PuzzleReveal,
                        Solution = cs.Solution,
                        Coin = new Coin
                        {
                            Amount = cs?.Coin?.Amount ?? 0,
                            ParentCoinInfo = cs?.Coin?.ParentCoinInfo ?? throw new Exception(""),
                            PuzzleHash = cs?.Coin?.PuzzleHash ?? throw new Exception(""),
                        },
                    })
                    .ToList(),
            };

            var remoteIpAddress = this.HttpContext.GetRealIp();
            this.logger.LogDebug($"[{DateTime.UtcNow.ToShortTimeString()}]From {remoteIpAddress} pushtx using coins[{request.bundle.CoinSpends.Length}]");
            var txid = (string?)null;
            var error = (string?)null;
            var status = 0;

            try
            {
                var result = await this.client.PushTx(bundle);

                if (!result)
                {
                    this.logger.LogWarning("push tx failed: {Result}", result);
                    status = 2;
                }
                else
                {
                    PushTxSuccessCount.Inc();
                    status = 1;
                }

                return Ok(new PushTxResult(result));
            }
            catch (ResponseException re)
            {
                this.logger.LogWarning($"[{DateTime.UtcNow.ToShortTimeString()}]push tx failed: {(re.InnerException is null ? re.Message : re.InnerException.Message)}");
                status = 3;
                error = re.Message == "{\"status\":\"PENDING\",\"success\":true}" ? "error PENDING" : re.Message;
                return BadRequest(new PushTxResult(false, error));
            }
            finally
            {
                try
                {
                    await this.pushLogHelper.AppendAsync(request.bundle, remoteIpAddress, txid,
                        status, DateTime.UtcNow, error);
                }
                catch (Exception ex)
                {
                    // ignore all exceptions
                    this.logger.LogWarning(ex, $"push log failed");
                }
            }
        }

        public record GetParentPuzzleRequest(string parentCoinId, long? startHeight = null, ulong? endHeight = null);
        public record GetParentPuzzleResponse(string parentCoinId, ulong amount, string parentParentCoinId, string puzzleReveal);

        [HttpPost("get-puzzle")]
        public async Task<ActionResult> GetParentPuzzle(GetParentPuzzleRequest request)
        {
            if (request == null || request.parentCoinId == null) return BadRequest("Invalid request");
            if (!ValidHeights(request.startHeight, request.endHeight)) return BadRequest("Invalid height range");
            RequestPuzzleCount.WithLabels(this.HttpContext.GetReferer(logger)).Inc();

            var remoteIpAddress = this.HttpContext.GetRealIp();
            this.logger.LogDebug($"[{DateTime.UtcNow.ToShortTimeString()}]From {remoteIpAddress} request puzzle {request.parentCoinId}");

            var coins = await chiaData.GetParentPuzzle(request.parentCoinId,
                (uint?)request.startHeight, (uint?)request.endHeight);
            if (coins.Length != 1) return BadRequest("Cannot find corresponding coin.");
            var c = coins.Single();

            return Ok(new GetParentPuzzleResponse(request.parentCoinId, c.Amount, c.ParentCoinName, c.PuzzleReveal));
        }

        private async Task<GetParentPuzzleResponse?> GetParentPuzzleByApi(GetParentPuzzleRequest request)
        {
            var parentCoin = await RetryAsync(_ => this.client.GetCoinRecordByName(request.parentCoinId));
            if (!parentCoin.Spent) throw new BadHttpRequestException("Coin not spend yet.");

            var spend = await RetryAsync(_ => this.client.GetPuzzleAndSolution(request.parentCoinId, parentCoin.SpentBlockIndex));
            if (string.IsNullOrEmpty(spend.PuzzleReveal))
            {
                this.logger.LogWarning($"failed to get puzzle for {parentCoin.Coin.ParentCoinInfo} on {parentCoin.ConfirmedBlockIndex}");
                throw new BadHttpRequestException("Failed to get coin.");
            }

            return new GetParentPuzzleResponse(request.parentCoinId, (ulong)parentCoin.Coin.Amount, parentCoin.Coin.ParentCoinInfo, spend.PuzzleReveal);
        }

        public record GetCoinSolutionRequest(
            [property: Obsolete("legacy compatibility api")] string? coinId,
            string[]? coinIds,
            int? pageStart = null,
            int? pageLength = null,
            long? startHeight = null,
            ulong? endHeight = null);
        [Obsolete("legacy compatibility api")]
        public record GetCoinSolutionLegacyResponse(CoinSpendReq CoinSpend);
        public record GetCoinSolutionResponse(CoinSpendReq[] CoinSpends);

        [HttpPost("get-coin-solution")]
        public async Task<ActionResult> GetCoinSolution(GetCoinSolutionRequest request)
        {
            if (request == null) return BadRequest("Malformat request");
            var coinIds = request.coinId != null ? new[] { request.coinId } : request.coinIds != null ? request.coinIds : null;
            if (coinIds == null) return BadRequest("Invalid request");
            if (!ValidHeights(request.startHeight, request.endHeight)) return BadRequest("Invalid height range");

            RequestCoinSolutionCount.WithLabels(this.HttpContext.GetReferer(logger)).Inc();

            var remoteIpAddress = this.HttpContext.GetRealIp();
            this.logger.LogDebug($"[{DateTime.UtcNow.ToShortTimeString()}]From {remoteIpAddress} request coin solution {request.coinId}");


            var coins = await chiaData.GetCoinDetails(coinIds,
                (uint?)request.startHeight, (uint?)request.endHeight, request.pageStart, request.pageLength);
            if (request.coinId != null)
            {
                if (coins.Length != 1) return BadRequest("Cannot find corresponding coin.");
                return Ok(new GetCoinSolutionLegacyResponse(ConvertCoin(coins.First())));
            }

            return Ok(new GetCoinSolutionResponse(coins.Select(_ => ConvertCoin(_)).ToArray()));

            //if (request.coinId != null)
            //{
            //    var cs = await GetCoinSolutionByApi(request.coinId);
            //    if (cs == null) return BadRequest("Failed to get coin.");
            //    return Ok(new GetCoinSolutionResponse(cs));
            //}
        }

        public record GetBlockRequest(int[]? indexes);

        [HttpPost("get-block")]
        public async Task<ActionResult> GetBlock(GetBlockRequest request)
        {
            if (request == null) return BadRequest("Malformat request");
            if (request.indexes == null) return BadRequest("Invalid request");

            RequestBlockCount.WithLabels(this.HttpContext.GetReferer(logger)).Inc();

            var remoteIpAddress = this.HttpContext.GetRealIp();
            this.logger.LogDebug($"[{DateTime.UtcNow.ToShortTimeString()}]From {remoteIpAddress} request block {string.Join(",", request.indexes)}");

            var blocks = await chiaData.GetBlock(request.indexes);
            blocks = blocks with
            {
                Blocks = blocks.Blocks.Select(_ => _ with { generator = _.generator.CompressGzip() }).ToArray(),
                RefBlocks = blocks.RefBlocks.Select(_ => _ with { generator = _.generator.CompressGzip() }).ToArray(),
            };

            return Ok(blocks);
        }

        public record UploadOfferRequest(string offer);
        public record DexieErrorResponse(bool success, string error_message);

        [HttpPost("offers")]
        public async Task<ActionResult> UploadOffer(UploadOfferRequest request)
        {
            if (request == null || string.IsNullOrEmpty(request.offer)) return BadRequest("Malformat request");
            RequestOfferUploadCount.WithLabels(this.HttpContext.GetReferer(logger)).Inc();

            using var client = new HttpClient();
            var resp = await client.PostAsJsonAsync(this.appSettings.Network.OfferUploadTarget,
                request, AotJsonContext.Default.UploadOfferRequest);
            if (resp.IsSuccessStatusCode)
            {
                return Ok();
            }
            else
            {
                using var sr = new StreamReader(resp.Content.ReadAsStream());
                var content = await sr.ReadToEndAsync();
                try
                {
                    var err = JsonSerializer.Deserialize(content, AotJsonContext.Default.DexieErrorResponse);
                    this.logger.LogWarning($"failed to push to dexie, response: {content}");
                    var code = resp.StatusCode == HttpStatusCode.BadRequest
                        ? HttpStatusCode.BadRequest
                        : HttpStatusCode.BadGateway;
                    return StatusCode((int)code, "Unable to finish your request: " + err?.error_message);
                }
                catch (Exception ex)
                {
                    this.logger.LogWarning(ex, $"failed to deserialize and response, response: {content}");
                    return StatusCode((int)HttpStatusCode.BadGateway, "Unable to send your request");
                }
            }
        }

        private CoinSpendReq ConvertCoin(CoinDetail coin)
        {
            return new CoinSpendReq(new CoinItemReq(coin.Amount, coin.ParentCoinInfo, coin.PuzzleHash),
                coin.PuzzleReveal ?? string.Empty,
                coin.Solution ?? string.Empty,
                coin.ConfirmedIndex,
                coin.SpentIndex,
                coin.Timestamp);
        }

        private async Task<CoinSpendReq?> GetCoinSolutionByApi(string coinId)
        {
            var thisRecord = await this.client.GetCoinRecordByName(coinId);
            if (!thisRecord.Spent)
            {
                var c = thisRecord.Coin;
                return new CoinSpendReq(
                    new CoinItemReq((ulong)c.Amount, c.ParentCoinInfo, c.PuzzleHash), string.Empty, string.Empty,
                        thisRecord.ConfirmedBlockIndex, thisRecord.SpentBlockIndex, thisRecord.Timestamp);
            }

            var cs = await this.client.GetPuzzleAndSolution(coinId, thisRecord.SpentBlockIndex);
            if (string.IsNullOrEmpty(cs.PuzzleReveal) || string.IsNullOrEmpty(cs.Solution))
            {
                this.logger.LogWarning($"failed to get puzzle for {thisRecord.Coin.ParentCoinInfo} on {thisRecord.ConfirmedBlockIndex}");
                return null;
            }

            return new CoinSpendReq(
                new CoinItemReq((ulong)cs.Coin.Amount, cs.Coin.ParentCoinInfo, cs.Coin.PuzzleHash), cs.PuzzleReveal, cs.Solution,
                    thisRecord.ConfirmedBlockIndex, thisRecord.SpentBlockIndex, thisRecord.Timestamp);
        }

        public record GetNetworkInfoResponse(string name, string prefix, string chainId, string symbol, int @decimal, string explorerUrl);

        [HttpGet("network")]
        public async Task<ActionResult> GetNetworkInfo()
        {
            // TODO: the code may used when we need to check network or need compatibility.
            ////if (!this.memoryCache.TryGetValue(nameof(GetNetworkInfo), out GetNetworkInfoResponse cacheInfo))
            ////{
            ////    var (name, prefix) = await this.client.GetNetworkInfo();
            ////    cacheInfo = new GetNetworkInfoResponse(name, prefix);

            ////    var cacheEntryOptions = new MemoryCacheEntryOptions()
            ////        .SetAbsoluteExpiration(TimeSpan.FromMinutes(10));

            ////    this.memoryCache.Set(nameof(GetNetworkInfo), cacheInfo, cacheEntryOptions);
            ////}

            ////return Ok(cacheInfo);

            var net = this.appSettings.Network;
            return Ok(new GetNetworkInfoResponse(net.Name, net.Prefix, net.ChainId, net.Symbol, net.Decimal, net.ExplorerUrl));
        }

        const uint MaxRetries = 3;
        const uint RetryWait = 100;

        private static bool ValidHeights(long? start, ulong? end) =>
            (start == null || start is >= 0 and <= uint.MaxValue)
            && (end == null || end <= uint.MaxValue)
            && (start == null || end == null || (ulong)start.Value <= end);

        private async Task<T> RetryAsync<T>(Func<CancellationToken, Task<T>> function, CancellationToken cancellationToken = default, uint? maxRetries = null)
        {
            var attempts = 0;
            var lastError = "";
            var lastRequest = new Message();
            maxRetries ??= MaxRetries;

            try
            {
                while (attempts <= maxRetries)
                {
                    try
                    {
                        var response = await function(cancellationToken).ConfigureAwait(false);
                        return response;
                    }
                    catch (ResponseException re)
                    {
                        lastError = re.Message;
                        lastRequest = re.Request;
                    }

                    if (maxRetries == 0) break;

                    attempts++;
                    var waitTime = (int)RetryWait * attempts;

                    await Task.Delay(waitTime, cancellationToken).ConfigureAwait(false);
                    if (cancellationToken.IsCancellationRequested)
                    {
                        throw new TaskCanceledException();
                    }
                }
            }
            catch (TaskCanceledException)
            {
                throw;
            }
            catch (Exception e) // wrap eveything else in a response exception - this will include websocket or http specific failures
            {
                throw new ResponseException(lastRequest, "Something went wrong sending the rpc message. Inspect the InnerException for details.", e);
            }

            if (attempts == 1)
            {
                throw new ResponseException(lastRequest, lastError);
            }

            throw new ResponseException(lastRequest, $"Failed after {attempts} attempts, last error: {lastError}");
        }

    }
}
