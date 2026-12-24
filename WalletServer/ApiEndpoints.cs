using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using WalletServer;
using WalletServer.Controllers;
using WalletServer.Helpers;

internal static class ApiEndpoints
{
    public static void Map(WebApplication app)
    {
        var wallet = app.MapGroup("/Wallet");
        wallet.MapGet("/ws", WalletWebSocket.Handle)
            .WithSummary("Unified wallet WebSocket queries and subscriptions");
        wallet.MapGet("/blocks/stream", StreamBlocks)
            .WithSummary("Subscribe to new main-chain block notices via SSE")
            .WithDescription("Each block event contains h (height) and t (1 for a transaction block, otherwise 0). " +
                "Reconnect and reconcile the coin snapshot after an interruption. No event replay is provided.");
        wallet.MapPost("/records", (HttpContext context, WalletController handler) =>
            Execute(context, handler, AotJsonContext.Default.RecordsRequestBody,
                (h, body) => h.GetRecords(body.ToRequest())))
            .Accepts<RecordsRequestBody>("application/json")
            .Produces<WalletController.GetRecordsResponse>();
        wallet.MapPost("/coins", (HttpContext context, WalletController handler) =>
            Execute(context, handler, AotJsonContext.Default.CoinsRequestBody,
                (h, body) => Task.FromResult(h.GetCoins(body.ToRequest()))))
            .Accepts<CoinsRequestBody>("application/json")
            .WithSummary("Read a complete or incremental coin snapshot in pages")
            .WithDescription("Supply one observed height and headerHash for an incremental query. " +
                "Follow nextCursor with unchanged fields until absent; pageLength defaults to 100 and cannot exceed 1000. " +
                "Keep a short list of your own completed snapshot height/hash pairs. On 409 server_behind, " +
                "wait and retry. On height_hash_mismatch, retry an older pair, or fetch from scratch. " +
                "On snapshot_mismatch while paging, discard unfinished pages and retry. Apply all pages " +
                "and save the new snapshot in one local commit; never apply partial pages.")
            .Produces<WalletController.GetCoinsResponse>()
            .Produces<WalletController.CoinError>(409)
            .Produces(400);
        wallet.MapPost("/coins/by-hashes", (HttpContext context, WalletController handler) =>
            Execute(context, handler, AotJsonContext.Default.CoinsByHashesRequest,
                (h, body) => h.GetCoinsByHashes(body)))
            .Accepts<WalletController.CoinsByHashesRequest>("application/json")
            .WithSummary("Query coins by puzzle hash or hint with snapshot pagination")
            .WithDescription("Pass hashes and optional matchBy; use height and headerHash for incremental sync. " +
                "Continue with nextCursor without changing request fields. Apply pages together after the last page.")
            .Produces<WalletController.NewCoinsResponse>()
            .Produces<WalletController.CoinError>(409)
            .Produces<WalletController.CoinError>(502)
            .Produces(400);
        wallet.MapPost("/coins/by-ids", (HttpContext context, WalletController handler) =>
            Execute(context, handler, AotJsonContext.Default.CoinsByIdsRequest,
                (h, body) => h.GetCoinsByIds(body)))
            .Accepts<WalletController.CoinsByIdsRequest>("application/json")
            .WithSummary("Query coin states and spends by coin ID")
            .Produces<WalletController.NewCoinsResponse>()
            .Produces<WalletController.CoinError>(409)
            .Produces<WalletController.CoinError>(502)
            .Produces(400);
        wallet.MapPost("/pushtx", (HttpContext context, WalletController handler) =>
            Execute(context, handler, AotJsonContext.Default.PushTxRequest, (h, body) => h.PushTx(body)))
            .Accepts<WalletController.PushTxRequest>("application/json")
            .Produces<WalletController.PushTxResult>();
        wallet.MapPost("/get-puzzle", (HttpContext context, WalletController handler) =>
            Execute(context, handler, AotJsonContext.Default.GetParentPuzzleRequest,
                (h, body) => h.GetParentPuzzle(body)))
            .Accepts<WalletController.GetParentPuzzleRequest>("application/json")
            .Produces<WalletController.GetParentPuzzleResponse>();
        wallet.MapPost("/get-coin-solution", (HttpContext context, WalletController handler) =>
            Execute(context, handler, AotJsonContext.Default.GetCoinSolutionRequest,
                (h, body) => h.GetCoinSolution(body)))
            .Accepts<WalletController.GetCoinSolutionRequest>("application/json")
            .Produces<WalletController.GetCoinSolutionResponse>();
        wallet.MapPost("/get-block", (HttpContext context, WalletController handler) =>
            Execute(context, handler, AotJsonContext.Default.GetBlockRequest,
                (h, body) => h.GetBlock(body)))
            .Accepts<WalletController.GetBlockRequest>("application/json")
            .Produces<GetBlockResponse>();
        wallet.MapPost("/offers", (HttpContext context, WalletController handler) =>
            Execute(context, handler, AotJsonContext.Default.UploadOfferRequest,
                (h, body) => h.UploadOffer(body)))
            .Accepts<WalletController.UploadOfferRequest>("application/json")
            .Produces(200);
        wallet.MapGet("/network", async (HttpContext context, WalletController handler) =>
        {
            SetContext(handler, context);
            return Render(await handler.GetNetworkInfo());
        });

        var misc = app.MapGroup("/Misc");
        misc.MapGet("/prices", (MiscController handler) => Render(handler.GetPrice()));
        misc.MapGet("/taildb", (MiscController handler) => Render(handler.GetTailDb()));
        misc.MapGet("/version", (MiscController handler) => Render(handler.GetVersion()));
    }

    private static async Task StreamBlocks(HttpContext context, BlockNoticeService notices)
    {
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache, no-transform";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        var reader = notices.Subscribe(out var unsubscribe);
        try
        {
            await context.Response.WriteAsync(": connected\n\n", context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            while (!context.RequestAborted.IsCancellationRequested)
            {
                using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                heartbeat.CancelAfter(TimeSpan.FromSeconds(15));
                bool ready;
                try { ready = await reader.WaitToReadAsync(heartbeat.Token); }
                catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
                {
                    await context.Response.WriteAsync(": keepalive\n\n", context.RequestAborted);
                    await context.Response.Body.FlushAsync(context.RequestAborted);
                    continue;
                }
                if (!ready) break;
                while (reader.TryRead(out var notice))
                {
                    await context.Response.WriteAsync("event: block\ndata: ", context.RequestAborted);
                    await System.Text.Json.JsonSerializer.SerializeAsync(context.Response.Body, notice,
                        AotJsonContext.Default.BlockNotice, context.RequestAborted);
                    await context.Response.WriteAsync("\n\n", context.RequestAborted);
                }
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
        finally { unsubscribe(); }
    }

    private static async Task<IResult> Execute<T>(HttpContext context, WalletController handler,
        JsonTypeInfo<T> type, Func<WalletController, T, Task<ApiResponse>> action)
    {
        SetContext(handler, context);
        T? body;
        try { body = await context.Request.ReadFromJsonAsync(type, context.RequestAborted); }
        catch (JsonException) { return Results.BadRequest(); }
        return Render(await action(handler, body!));
    }

    private static void SetContext(ApiHandler handler, HttpContext context) =>
        handler.HttpContext = context;

    private static IResult Render(ApiResponse result) => result switch
    {
        { Value: string text, ContentType: not null } obj =>
            Results.Text(text, obj.ContentType, statusCode: obj.StatusCode),
        { Value: string text } obj =>
            Results.Text(text, "text/plain", statusCode: obj.StatusCode),
        { Value: WalletController.GetRecordsResponse value } obj =>
            Results.Json(value, AotJsonContext.Default.GetRecordsResponse, statusCode: obj.StatusCode),
        { Value: WalletController.GetCoinsResponse value } obj =>
            Results.Json(value, AotJsonContext.Default.GetCoinsResponse, statusCode: obj.StatusCode),
        { Value: WalletController.NewCoinsResponse value } obj =>
            Results.Json(value, AotJsonContext.Default.NewCoinsResponse, statusCode: obj.StatusCode),
        { Value: WalletController.CoinError value } obj =>
            Results.Json(value, AotJsonContext.Default.CoinError, statusCode: obj.StatusCode),
        { Value: WalletController.PushTxResult value } obj =>
            Results.Json(value, AotJsonContext.Default.PushTxResult, statusCode: obj.StatusCode),
        { Value: WalletController.GetParentPuzzleResponse value } obj =>
            Results.Json(value, AotJsonContext.Default.GetParentPuzzleResponse, statusCode: obj.StatusCode),
        { Value: WalletController.GetCoinSolutionLegacyResponse value } obj =>
            Results.Json(value, AotJsonContext.Default.GetCoinSolutionLegacyResponse, statusCode: obj.StatusCode),
        { Value: WalletController.GetCoinSolutionResponse value } obj =>
            Results.Json(value, AotJsonContext.Default.GetCoinSolutionResponse, statusCode: obj.StatusCode),
        { Value: GetBlockResponse value } obj =>
            Results.Json(value, AotJsonContext.Default.GetBlockResponse, statusCode: obj.StatusCode),
        { Value: WalletController.GetNetworkInfoResponse value } obj =>
            Results.Json(value, AotJsonContext.Default.GetNetworkInfoResponse, statusCode: obj.StatusCode),
        { Value: MiscController.PriceResponse[] value } obj =>
            Results.Json(value, AotJsonContext.Default.PriceResponseArray, statusCode: obj.StatusCode),
        { Value: null } obj => Results.StatusCode(obj.StatusCode),
        _ => throw new NotSupportedException($"Unmapped API response: {result.Value?.GetType().Name}"),
    };
}
