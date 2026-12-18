using System.Text.Json;
using Xunit;

namespace WalletBackend.MigrationTests;

public class BlockStreamTests
{
    [Fact]
    public async Task NewBlockNoticeHasOnlyHeightAndNumericTransactionFlag()
    {
        using var client = new HttpClient
        {
            BaseAddress = new Uri((Environment.GetEnvironmentVariable("PAWKET_MIGRATION_URL")
                ?? "http://127.0.0.1:5058").TrimEnd('/') + "/"),
            Timeout = Timeout.InfiniteTimeSpan,
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        using var request = new HttpRequestMessage(HttpMethod.Get, "Wallet/blocks/stream");
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var reader = new StreamReader(body);
        string? eventName = null;
        while (true)
        {
            var line = await reader.ReadLineAsync(timeout.Token);
            Assert.NotNull(line);
            if (line == "event: block") eventName = "block";
            if (!line!.StartsWith("data: ")) continue;
            Assert.Equal("block", eventName);
            using var notice = JsonDocument.Parse(line[6..]);
            var fields = notice.RootElement.EnumerateObject().Select(x => x.Name).Order().ToArray();
            Assert.Equal(new[] { "h", "t" }, fields);
            Assert.True(notice.RootElement.GetProperty("h").GetUInt32() > 0);
            Assert.Contains(notice.RootElement.GetProperty("t").GetInt32(), new[] { 0, 1 });
            return;
        }
    }
}
