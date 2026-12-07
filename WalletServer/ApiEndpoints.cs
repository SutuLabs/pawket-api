using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Mvc;
using WalletServer.Controllers;
using WalletServer.Helpers;

internal static class ApiEndpoints
{
    public static void Map(WebApplication app)
    {
        var wallet = app.MapGroup("/Wallet");
        wallet.MapPost("/records", (HttpContext context, WalletController handler) =>
            Execute(context, handler, AotJsonContext.Default.RecordsRequestBody,
                (h, body) => h.GetRecords(body.ToRequest())));
        wallet.MapPost("/coins", (HttpContext context, WalletController handler) =>
            Execute(context, handler, AotJsonContext.Default.CoinsRequestBody,
                (h, body) => Task.FromResult(h.GetCoins(body.ToRequest()))))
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
        wallet.MapPost("/pushtx", (HttpContext context, WalletController handler) =>
            Execute(context, handler, AotJsonContext.Default.PushTxRequest, (h, body) => h.PushTx(body)));
        wallet.MapPost("/get-puzzle", (HttpContext context, WalletController handler) =>
            Execute(context, handler, AotJsonContext.Default.GetParentPuzzleRequest,
                (h, body) => h.GetParentPuzzle(body)));
        wallet.MapPost("/get-coin-solution", (HttpContext context, WalletController handler) =>
            Execute(context, handler, AotJsonContext.Default.GetCoinSolutionRequest,
                (h, body) => h.GetCoinSolution(body)));
        wallet.MapPost("/get-block", (HttpContext context, WalletController handler) =>
            Execute(context, handler, AotJsonContext.Default.GetBlockRequest,
                (h, body) => h.GetBlock(body)));
        wallet.MapPost("/offers", (HttpContext context, WalletController handler) =>
            Execute(context, handler, AotJsonContext.Default.UploadOfferRequest,
                (h, body) => h.UploadOffer(body)));
        wallet.MapGet("/network", (HttpContext context, WalletController handler) =>
        {
            SetContext(handler, context);
            return Render(handler.GetNetworkInfo().GetAwaiter().GetResult());
        });

        var misc = app.MapGroup("/Misc");
        misc.MapGet("/prices", (MiscController handler) => Render(handler.GetPrice()));
        misc.MapGet("/taildb", (MiscController handler) => Render(handler.GetTailDb()));
        misc.MapGet("/version", (MiscController handler) => Render(handler.GetVersion()));
    }

    private static async Task<IResult> Execute<T>(HttpContext context, WalletController handler,
        JsonTypeInfo<T> type, Func<WalletController, T, Task<ActionResult>> action)
    {
        SetContext(handler, context);
        T? body;
        try { body = await context.Request.ReadFromJsonAsync(type, context.RequestAborted); }
        catch (JsonException) { return Results.BadRequest(); }
        return Render(await action(handler, body!));
    }

    private static void SetContext(WalletController handler, HttpContext context) =>
        handler.ControllerContext = new ControllerContext { HttpContext = context };

    private static IResult Render(IActionResult result) => result switch
    {
        ObjectResult { Value: string text } obj =>
            Results.Text(text, "text/plain", statusCode: obj.StatusCode ?? 200),
        ObjectResult { Value: WalletController.GetRecordsResponse value } obj =>
            Results.Json(value, AotJsonContext.Default.GetRecordsResponse, statusCode: obj.StatusCode),
        ObjectResult { Value: WalletController.GetCoinsResponse value } obj =>
            Results.Json(value, AotJsonContext.Default.GetCoinsResponse, statusCode: obj.StatusCode),
        ObjectResult { Value: WalletController.CoinError value } obj =>
            Results.Json(value, AotJsonContext.Default.CoinError, statusCode: obj.StatusCode),
        ObjectResult { Value: WalletController.PushTxResult value } obj =>
            Results.Json(value, AotJsonContext.Default.PushTxResult, statusCode: obj.StatusCode),
        ObjectResult { Value: WalletController.GetParentPuzzleResponse value } obj =>
            Results.Json(value, AotJsonContext.Default.GetParentPuzzleResponse, statusCode: obj.StatusCode),
        ObjectResult { Value: WalletController.GetCoinSolutionLegacyResponse value } obj =>
            Results.Json(value, AotJsonContext.Default.GetCoinSolutionLegacyResponse, statusCode: obj.StatusCode),
        ObjectResult { Value: WalletController.GetCoinSolutionResponse value } obj =>
            Results.Json(value, AotJsonContext.Default.GetCoinSolutionResponse, statusCode: obj.StatusCode),
        ObjectResult { Value: GetBlockResponse value } obj =>
            Results.Json(value, AotJsonContext.Default.GetBlockResponse, statusCode: obj.StatusCode),
        ObjectResult { Value: WalletController.GetNetworkInfoResponse value } obj =>
            Results.Json(value, AotJsonContext.Default.GetNetworkInfoResponse, statusCode: obj.StatusCode),
        ObjectResult { Value: MiscController.PriceResponse[] value } obj =>
            Results.Json(value, AotJsonContext.Default.PriceResponseArray, statusCode: obj.StatusCode),
        ObjectResult obj when obj.Value is null => Results.StatusCode(obj.StatusCode ?? 200),
        ContentResult content => Results.Text(content.Content, content.ContentType,
            statusCode: content.StatusCode ?? 200),
        StatusCodeResult status => Results.StatusCode(status.StatusCode),
        _ => throw new NotSupportedException($"Unmapped API response: {result.GetType().Name}"),
    };
}
