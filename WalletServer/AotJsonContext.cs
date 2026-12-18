using System.Text.Json;
using System.Text.Json.Serialization;
using WalletServer.Controllers;
using WalletServer.Helpers;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RecordsRequestBody))]
[JsonSerializable(typeof(CoinsRequestBody))]
[JsonSerializable(typeof(WalletController.CoinsByHashesRequest))]
[JsonSerializable(typeof(WalletController.CoinsByIdsRequest))]
[JsonSerializable(typeof(WalletController.PushTxRequest))]
[JsonSerializable(typeof(WalletController.GetParentPuzzleRequest))]
[JsonSerializable(typeof(WalletController.GetCoinSolutionRequest))]
[JsonSerializable(typeof(WalletController.GetBlockRequest))]
[JsonSerializable(typeof(WalletController.UploadOfferRequest))]
[JsonSerializable(typeof(WalletController.DexieErrorResponse))]
[JsonSerializable(typeof(WalletController.SpendBundleReq))]
[JsonSerializable(typeof(WalletController.GetRecordsResponse))]
[JsonSerializable(typeof(WalletController.GetCoinsResponse))]
[JsonSerializable(typeof(WalletController.NewCoinsResponse))]
[JsonSerializable(typeof(WalletController.CoinError))]
[JsonSerializable(typeof(WalletController.PushTxResult))]
[JsonSerializable(typeof(WalletController.GetParentPuzzleResponse))]
[JsonSerializable(typeof(WalletController.GetCoinSolutionLegacyResponse))]
[JsonSerializable(typeof(WalletController.GetCoinSolutionResponse))]
[JsonSerializable(typeof(WalletController.GetNetworkInfoResponse))]
[JsonSerializable(typeof(GetBlockResponse))]
[JsonSerializable(typeof(BlockNotice))]
[JsonSerializable(typeof(MiscController.PriceResponse[]))]
[JsonSerializable(typeof(OnlineCounter.PersistentData))]
internal partial class AotJsonContext : JsonSerializerContext;

[JsonSerializable(typeof(WalletController.CoinsCursor))]
[JsonSerializable(typeof(WalletController.NewCoinsCursor))]
[JsonSerializable(typeof(WalletController.RecordsCacheKey))]
[JsonSerializable(typeof(FilePushLog.PushLogLine))]
internal partial class AotCursorJsonContext : JsonSerializerContext;

internal sealed class RecordsRequestBody
{
    public string[]? PuzzleHashes { get; set; }
    public long? StartHeight { get; set; }
    public ulong? EndHeight { get; set; }
    public long? PageStart { get; set; }
    public int? PageLength { get; set; }
    public bool IncludeSpentCoins { get; set; }
    public bool Hint { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    public WalletController.GetRecordsRequest ToRequest() => new(PuzzleHashes!, StartHeight,
        EndHeight, PageStart, PageLength, IncludeSpentCoins, Hint) { Extra = Extra };
}

internal sealed class CoinsRequestBody
{
    public string? PuzzleHash { get; set; }
    public string MatchBy { get; set; } = "puzzleHash";
    public uint? Height { get; set; }
    public string? HeaderHash { get; set; }
    public int PageLength { get; set; } = 100;
    public string? Cursor { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    public WalletController.GetCoinsRequest ToRequest() => new(PuzzleHash!, MatchBy,
        Height, HeaderHash, PageLength, Cursor) { Extra = Extra };
}
