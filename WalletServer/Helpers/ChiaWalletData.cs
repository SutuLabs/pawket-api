using chia.dotnet;

namespace WalletServer.Helpers;

/// <summary>Chia-backed implementation for retained wallet read endpoints.</summary>
public sealed class ChiaWalletData(ChiaRpcClient node)
{
    public Task<long> GetPeakHeight() => node.GetPeakHeight();

    public async Task<CoinPuzzleInfo[]> GetParentPuzzle(string coinId, uint? startHeight, uint? endHeight)
    {
        var records = await node.GetCoinRecordsByNames(new[] { coinId }, startHeight, endHeight);
        var record = records.FirstOrDefault(c => ChiaCoinId.FromCoin(c.Coin).Equals(
            coinId.Unprefix0x(), StringComparison.OrdinalIgnoreCase));
        if (record == null || !record.Spent) return Array.Empty<CoinPuzzleInfo>();
        var spend = await node.GetPuzzleAndSolution(coinId, record.SpentBlockIndex);
        if (string.IsNullOrEmpty(spend.PuzzleReveal)) return Array.Empty<CoinPuzzleInfo>();
        return new[] { new CoinPuzzleInfo(coinId, (ulong)record.Coin.Amount, record.Coin.ParentCoinInfo, spend.PuzzleReveal) };
    }

    public async Task<CoinDetail[]> GetCoinDetails(string[] coinIds, uint? startHeight, uint? endHeight,
        long? pageStart, int? pageLength)
    {
        var records = (await node.GetCoinRecordsByNames(coinIds, startHeight, endHeight))
            .OrderByDescending(c => Math.Max(c.SpentBlockIndex, c.ConfirmedBlockIndex))
            .Skip(checked((int)Math.Max(0, pageStart ?? 0)))
            .Take(Math.Max(0, pageLength ?? 100));
        var details = new List<CoinDetail>();
        foreach (var coin in records)
        {
            CoinSpend? spend = coin.Spent
                ? await node.GetPuzzleAndSolution(ChiaCoinId.FromCoin(coin.Coin), coin.SpentBlockIndex) : null;
            details.Add(new CoinDetail((ulong)coin.Coin.Amount, coin.ConfirmedBlockIndex, coin.SpentBlockIndex,
                coin.Timestamp, coin.Coin.ParentCoinInfo, coin.Coin.PuzzleHash,
                spend?.PuzzleReveal, spend?.Solution));
        }
        return details.ToArray();
    }

    public async Task<GetBlockResponse> GetBlock(int[] indexes)
    {
        var peak = await GetPeakHeight();
        var blocks = new List<BlockTransactionGeneratorRetrieval>();
        foreach (var height in indexes.Distinct().Where(i => i >= 0 && i <= peak).OrderByDescending(i => i))
        {
            blocks.AddRange(await node.GetBlocks((uint)height, (uint)height + 1));
        }
        var refs = new List<BlockTransactionGeneratorRetrieval>();
        foreach (var height in blocks.SelectMany(b => b.generator_ref_list ?? Array.Empty<uint>()).Distinct().OrderBy(i => i))
        {
            refs.AddRange(await node.GetBlocks(height, height + 1));
        }
        return new GetBlockResponse(blocks.ToArray(), refs.ToArray());
    }

}
