using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace WalletBackend.MigrationTests;

public class NewCoinApiTests
{
    private static readonly HttpClient Client = new()
    {
        BaseAddress = new Uri((Environment.GetEnvironmentVariable("PAWKET_MIGRATION_URL")
            ?? "http://127.0.0.1:5058").TrimEnd('/') + "/"),
        Timeout = TimeSpan.FromSeconds(90),
    };
    private const string Hash = "0eb720d9195ffe59684b62b12d54791be7ad3bb6207f5eb92e0e1b40ecbc1155";
    private const string CoinId = "49d86d00f54860ec6f08b60203537a572b7525e1f81e6a6813ce55083f487fe4";

    [Fact]
    public async Task SpentCoinMatchesAcrossEntriesAndContinuationKeepsSnapshot()
    {
        using var firstResponse = await Client.PostAsJsonAsync("Wallet/coins/by-hashes", new
        {
            hashes = new[] { Hash }, pageLength = 1,
        });
        Assert.Equal(200, (int)firstResponse.StatusCode);
        using var first = JsonDocument.Parse(await firstResponse.Content.ReadAsStringAsync());
        var root = first.RootElement;
        var coin = Assert.Single(root.GetProperty("coins").EnumerateArray());
        var firstId = coin.GetProperty("coinId").GetString();
        Assert.Equal(64, firstId!.Length);
        Assert.False(coin.GetProperty("amountHex").GetString()!.StartsWith("0x"));
        Assert.False(coin.TryGetProperty("spent", out _));
        Assert.False(coin.TryGetProperty("matchedHashes", out _));
        var height = root.GetProperty("snapshotHeight").GetUInt32();
        var hash = root.GetProperty("snapshotHeaderHash").GetString();
        Assert.Equal(64, hash!.Length);

        using var incrementalResponse = await Client.PostAsJsonAsync("Wallet/coins/by-hashes", new
        {
            hashes = new[] { Hash }, height, headerHash = hash,
        });
        Assert.Equal(200, (int)incrementalResponse.StatusCode);
        using var incremental = JsonDocument.Parse(await incrementalResponse.Content.ReadAsStringAsync());
        Assert.All(incremental.RootElement.GetProperty("coins").EnumerateArray(), change =>
            Assert.True(change.GetProperty("confirmedBlockIndex").GetUInt32() > height ||
                change.GetProperty("spentBlockIndex").GetUInt32() > height));

        using var byIdResponse = await Client.PostAsJsonAsync("Wallet/coins/by-ids", new
        {
            coinIds = new[] { firstId, CoinId }, snapshotHeight = height, snapshotHeaderHash = hash,
        });
        Assert.Equal(200, (int)byIdResponse.StatusCode);
        using var byId = JsonDocument.Parse(await byIdResponse.Content.ReadAsStringAsync());
        var returned = byId.RootElement.GetProperty("coins").EnumerateArray().ToArray();
        Assert.Equal(coin.GetRawText(), returned[0].GetRawText());
        var spent = returned.Single(record => record.GetProperty("coinId").GetString() == CoinId);
        Assert.Equal("01", spent.GetProperty("amountHex").GetString());
        Assert.True(spent.GetProperty("spentBlockIndex").GetUInt32() > 0);
        Assert.False(spent.GetProperty("puzzleReveal").GetString()!.StartsWith("0x"));
        Assert.False(spent.GetProperty("solution").GetString()!.StartsWith("0x"));

        var cursor = root.GetProperty("nextCursor").GetString();
        using var nextResponse = await Client.PostAsJsonAsync("Wallet/coins/by-hashes", new
        {
            hashes = new[] { Hash }, pageLength = 1, cursor,
        });
        Assert.Equal(200, (int)nextResponse.StatusCode);
        using var next = JsonDocument.Parse(await nextResponse.Content.ReadAsStringAsync());
        Assert.Equal(height, next.RootElement.GetProperty("snapshotHeight").GetUInt32());
        Assert.Equal(hash, next.RootElement.GetProperty("snapshotHeaderHash").GetString());
        Assert.NotEqual(firstId, Assert.Single(next.RootElement.GetProperty("coins").EnumerateArray())
            .GetProperty("coinId").GetString());
    }

    [Fact]
    public async Task UnknownIdAndMalformedInputsHaveDocumentedBehavior()
    {
        using var unknown = await Client.PostAsJsonAsync("Wallet/coins/by-ids", new
        {
            coinIds = new[] { new string('0', 64) },
        });
        Assert.Equal(200, (int)unknown.StatusCode);
        using var body = JsonDocument.Parse(await unknown.Content.ReadAsStringAsync());
        Assert.Empty(body.RootElement.GetProperty("coins").EnumerateArray());

        using var prefixed = await Client.PostAsJsonAsync("Wallet/coins/by-ids", new
        {
            coinIds = new[] { "0x" + CoinId },
        });
        Assert.Equal(400, (int)prefixed.StatusCode);

        using var oldField = await Client.PostAsJsonAsync("Wallet/coins/by-hashes", new
        {
            hashes = new[] { Hash }, includeAnalysis = true,
        });
        Assert.Equal(400, (int)oldField.StatusCode);
    }
}
