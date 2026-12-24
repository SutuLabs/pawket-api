using System.Net.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using chia.dotnet;
using Microsoft.Extensions.Options;
using WalletServer.Controllers;

namespace WalletServer.Helpers;

/// <summary>The subset of full-node HTTP RPC used by this API, with static JSON shapes for Native AOT.</summary>
public sealed class ChiaRpcClient : IDisposable
{
    private readonly HttpClient http;

    public ChiaRpcClient(IOptions<AppSettings> options)
    {
        var settings = options.Value;
        var path = settings.Path ?? "";
        var endpoint = new EndpointInfo
        {
            CertPath = path + "private_full_node.crt",
            KeyPath = path + "private_full_node.key",
            Uri = new Uri($"https://{settings.Host}:{settings.Port}/"),
        };
        var handler = new SocketsHttpHandler();
        handler.SslOptions.ClientCertificates = endpoint.GetCert();
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, errors) =>
            (errors & SslPolicyErrors.RemoteCertificateNotAvailable) == 0;
        http = new HttpClient(handler) { BaseAddress = endpoint.Uri };
    }

    public async Task<long> GetPeakHeight(CancellationToken cancellationToken = default)
    {
        using var response = await Post("get_blockchain_state", "{}", cancellationToken);
        var peak = response.RootElement.GetProperty("blockchain_state").GetProperty("peak");
        return peak.ValueKind == JsonValueKind.Null ? 0 : peak.GetProperty("height").GetInt64();
    }

    public async Task<string[]> GetMempoolIds(CancellationToken cancellationToken)
    {
        using var response = await Post("get_all_mempool_tx_ids", "{}", cancellationToken);
        return response.RootElement.GetProperty("tx_ids").EnumerateArray()
            .Select(x => PoolTransaction.Hex(x.GetString()!)).ToArray();
    }

    internal async Task<PoolTransaction> GetMempoolTransaction(string id, CancellationToken cancellationToken)
    {
        using var response = await Post("get_mempool_item_by_tx_id", "{\"tx_id\":\"" + id + "\"}", cancellationToken);
        return PoolTransaction.Parse(id, response.RootElement.GetProperty("mempool_item"));
    }

    public async Task<BlockNotice[]> GetBlockNotices(uint start, uint end,
        CancellationToken cancellationToken = default)
    {
        using var response = await Post("get_block_records",
            JsonSerializer.Serialize(new BlocksRpcRequest(start, end), ChiaRpcJsonContext.Default.BlocksRpcRequest),
            cancellationToken);
        return response.RootElement.GetProperty("block_records").EnumerateArray().Select(record =>
            new BlockNotice(record.GetProperty("height").GetUInt32(),
                record.GetProperty("timestamp").ValueKind == JsonValueKind.Null ? 0 : 1,
                record.GetProperty("header_hash").GetString() ?? throw new JsonException("Missing block hash")))
            .ToArray();
    }

    public async Task<CoinRecord[]> GetCoinRecordsByNames(string[] names, uint? startHeight,
        uint? endHeight, CancellationToken cancellationToken = default)
    {
        var request = new CoinRecordsRpcRequest(names, true, startHeight, endHeight);
        using var response = await Post("get_coin_records_by_names",
            JsonSerializer.Serialize(request, ChiaRpcJsonContext.Default.CoinRecordsRpcRequest), cancellationToken);
        return response.RootElement.GetProperty("coin_records").EnumerateArray().Select(ReadCoinRecord).ToArray();
    }

    public async Task<CoinSpend> GetPuzzleAndSolution(string coinId, uint height,
        CancellationToken cancellationToken = default)
    {
        var request = new PuzzleRpcRequest(coinId, height);
        using var response = await Post("get_puzzle_and_solution",
            JsonSerializer.Serialize(request, ChiaRpcJsonContext.Default.PuzzleRpcRequest), cancellationToken);
        var value = response.RootElement.GetProperty("coin_solution");
        return new CoinSpend
        {
            Coin = ReadCoin(value.GetProperty("coin")),
            PuzzleReveal = value.GetProperty("puzzle_reveal").GetString() ?? string.Empty,
            Solution = value.GetProperty("solution").GetString() ?? string.Empty,
        };
    }

    public async Task<BlockTransactionGeneratorRetrieval[]> GetBlocks(uint start, uint end,
        CancellationToken cancellationToken = default)
    {
        using var response = await Post("get_blocks",
            JsonSerializer.Serialize(new BlocksRpcRequest(start, end), ChiaRpcJsonContext.Default.BlocksRpcRequest),
            cancellationToken);
        return response.RootElement.GetProperty("blocks").EnumerateArray().Select(block =>
            new BlockTransactionGeneratorRetrieval(
                block.GetProperty("reward_chain_block").GetProperty("height").GetUInt64(),
                block.GetProperty("transactions_generator").ValueKind is JsonValueKind.Null
                    ? Array.Empty<byte>()
                    : (block.GetProperty("transactions_generator").GetString() ?? string.Empty).ToHexBytes(),
                block.GetProperty("transactions_generator_ref_list") is var refs
                    && refs.ValueKind == JsonValueKind.Array
                    ? refs.EnumerateArray().Select(item => item.GetUInt32()).ToArray()
                    : Array.Empty<uint>())).ToArray();
    }

    public async Task<bool> PushTx(WalletController.SpendBundleReq bundle,
        CancellationToken cancellationToken = default)
    {
        var spends = bundle.CoinSpends!.Select(item => new RpcCoinSpend(
            new RpcCoin(item.Coin?.Amount ?? 0,
                item.Coin?.ParentCoinInfo ?? throw new Exception(""),
                item.Coin?.PuzzleHash ?? throw new Exception("")),
            item.PuzzleReveal, item.Solution)).ToArray();
        var request = new PushTxRpcRequest(new RpcSpendBundle(bundle.AggregatedSignature, spends));
        using var response = await Post("push_tx",
            JsonSerializer.Serialize(request, ChiaRpcJsonContext.Default.PushTxRpcRequest), cancellationToken);
        if (response.RootElement.TryGetProperty("status", out var status)
            && status.GetString() == "SUCCESS") return true;
        throw new ChiaRpcException(response.RootElement.GetRawText());
    }

    private async Task<JsonDocument> Post(string command, string body, CancellationToken cancellationToken)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, command) { Content = content };
        var poolCommand = command.StartsWith("get_mempool", StringComparison.Ordinal) || command == "get_all_mempool_tx_ids";
        using var response = poolCommand
            ? await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            : await http.PostAsync(command, content, cancellationToken);
        response.EnsureSuccessStatusCode();
        string raw;
        if (poolCommand)
        {
            const int limit = 16 * 1024 * 1024;
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var buffer = new MemoryStream();
            var chunk = new byte[16384]; int read;
            while ((read = await input.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read > limit) throw new InvalidDataException("Mempool RPC response limit exceeded");
                buffer.Write(chunk, 0, read);
            }
            raw = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
        }
        else raw = await response.Content.ReadAsStringAsync(cancellationToken);
        var document = JsonDocument.Parse(raw);
        if (document.RootElement.TryGetProperty("success", out var success) && !success.GetBoolean())
        {
            var error = document.RootElement.TryGetProperty("error", out var value) ? value.ToString() : raw;
            document.Dispose();
            throw new ChiaRpcException(error);
        }
        return document;
    }

    private static CoinRecord ReadCoinRecord(JsonElement value) => new()
    {
        Coin = ReadCoin(value.GetProperty("coin")),
        ConfirmedBlockIndex = value.GetProperty("confirmed_block_index").GetUInt32(),
        SpentBlockIndex = value.GetProperty("spent_block_index").GetUInt32(),
        Spent = value.GetProperty("spent").GetBoolean(),
        Coinbase = value.GetProperty("coinbase").GetBoolean(),
        Timestamp = value.GetProperty("timestamp").GetUInt64(),
    };

    private static Coin ReadCoin(JsonElement value) => new()
    {
        Amount = value.GetProperty("amount").GetUInt64(),
        ParentCoinInfo = value.GetProperty("parent_coin_info").GetString()!,
        PuzzleHash = value.GetProperty("puzzle_hash").GetString()!,
    };

    public void Dispose() => http.Dispose();
}

public sealed class ChiaRpcException(string message) : Exception(message);

internal record CoinRecordsRpcRequest(
    [property: JsonPropertyName("names")] string[] Names,
    [property: JsonPropertyName("include_spent_coins")] bool IncludeSpentCoins,
    [property: JsonPropertyName("start_height")] uint? StartHeight,
    [property: JsonPropertyName("end_height")] uint? EndHeight);
internal record PuzzleRpcRequest(
    [property: JsonPropertyName("coin_id")] string CoinId,
    [property: JsonPropertyName("height")] uint Height);
internal record BlocksRpcRequest(uint start, uint end);
internal record RpcCoin(ulong amount, string parent_coin_info, string puzzle_hash);
internal record RpcCoinSpend(RpcCoin coin, string puzzle_reveal, string solution);
internal record RpcSpendBundle(string aggregated_signature, RpcCoinSpend[] coin_spends);
internal record PushTxRpcRequest(RpcSpendBundle spend_bundle);

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CoinRecordsRpcRequest))]
[JsonSerializable(typeof(PuzzleRpcRequest))]
[JsonSerializable(typeof(BlocksRpcRequest))]
[JsonSerializable(typeof(PushTxRpcRequest))]
internal partial class ChiaRpcJsonContext : JsonSerializerContext;
