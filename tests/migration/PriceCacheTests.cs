using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Data.Sqlite;
using WalletServer.Helpers;
using Xunit;

namespace WalletBackend.MigrationTests;

public class PriceCacheTests
{
    [Fact]
    public void CoinbaseStringQuoteParsesCorrectly()
    {
        const string quote = """
            {"data":{"base":"XCH","currency":"USD","prices":{"latest":"1.0164296474024462",
            "latest_price":{"timestamp":"2026-12-08T00:05:00Z"}}}}
            """;
        var parsed = PriceCacheService.ParseCoinbaseQuote(quote, "USD");
        Assert.Equal("XCH", parsed.From);
        Assert.Equal(1.0164296474024462m, parsed.Price);
        Assert.Equal(DateTimeKind.Utc, parsed.Time.Kind);
        Assert.Throws<InvalidDataException>(() => PriceCacheService.ParseCoinbaseQuote(quote, "CNY"));
    }

    [Fact]
    public void RemovesObsoleteClassificationTableWithoutLosingPrices()
    {
        var directory = Path.Combine(Path.GetTempPath(), "pawket-price-cleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "prices.sqlite");
        try
        {
            using (var db = new SqliteConnection($"Data Source={path}"))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = @"CREATE TABLE coin_class_cache (id BLOB);
                    INSERT INTO coin_class_cache VALUES (x'01');
                    CREATE TABLE latest_price (from_currency TEXT NOT NULL, to_currency TEXT NOT NULL,
                        source TEXT NOT NULL, price TEXT NOT NULL, price_time TEXT NOT NULL,
                        PRIMARY KEY (from_currency, to_currency));
                    INSERT INTO latest_price VALUES ('XCH','USDT','old','25','2023-11-29T18:27:01');";
                cmd.ExecuteNonQuery();
            }
            using (var cache = new PriceCacheService(NullLogger<PriceCacheService>.Instance,
                Options.Create(new AppSettings { PriceCachePath = path })))
                Assert.Equal("USD", Assert.Single(cache.GetLatestPrices()).To);
            using var verify = new SqliteConnection($"Data Source={path}");
            verify.Open();
            using var check = verify.CreateCommand();
            check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='coin_class_cache'";
            Assert.Equal(0L, check.ExecuteScalar());
            check.CommandText = "SELECT COUNT(*) FROM latest_price WHERE to_currency!='USD'";
            Assert.Equal(0L, check.ExecuteScalar());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task FailedRefreshKeepsLastKnownPricesAndBackoffAfterRestart()
    {
        var directory = Path.Combine(Path.GetTempPath(), "pawket-price-failure-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var received = 0;
        var server = Task.Run(async () =>
        {
            using var connection = await listener.AcceptTcpClientAsync();
            Interlocked.Increment(ref received);
            using var stream = connection.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
        });
        var settings = Options.Create(new AppSettings
        {
            PriceCachePath = Path.Combine(directory, "prices.sqlite"),
            PriceSourceUrl = $"http://127.0.0.1:{port}/prices",
            PriceRefreshMinutes = 1,
        });
        try
        {
            using (var cache = new PriceCacheService(NullLogger<PriceCacheService>.Instance, settings))
            {
                cache.RefreshInBackgroundIfDue();
                await server.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref received) == 1,
                    TimeSpan.FromSeconds(5)));
                Assert.Single(cache.GetLatestPrices());
                Assert.True(ReadNextAttempt(settings.Value.PriceCachePath) >= DateTime.UtcNow.AddMinutes(9));
            }
            using var reopened = new PriceCacheService(NullLogger<PriceCacheService>.Instance, settings);
            reopened.RefreshInBackgroundIfDue();
            await Task.Delay(100);
            Assert.Equal(1, Volatile.Read(ref received));
            Assert.Single(reopened.GetLatestPrices());
        }
        finally
        {
            listener.Stop();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ConcurrentRequestsStartOneExternalRefreshAndPersistIt()
    {
        var directory = Path.Combine(Path.GetTempPath(), "pawket-price-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var received = 0;
        var server = Task.Run(async () =>
        {
            using var connection = await listener.AcceptTcpClientAsync();
            Interlocked.Increment(ref received);
            using var stream = connection.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }
            await Task.Delay(200);
            const string body = "[{\"source\":\"test\",\"from\":\"XCH\",\"to\":\"USD\",\"price\":12.5,\"time\":\"2026-09-29T00:00:00\"}]";
            var bytes = Encoding.UTF8.GetBytes(body);
            var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(header);
            await stream.WriteAsync(bytes);
        });

        var settings = Options.Create(new AppSettings
        {
            PriceCachePath = Path.Combine(directory, "prices.sqlite"),
            PriceSourceUrl = $"http://127.0.0.1:{port}/prices",
            PriceRefreshMinutes = 1,
        });
        try
        {
            using (var cache = new PriceCacheService(NullLogger<PriceCacheService>.Instance, settings))
            {
                Assert.Single(cache.GetLatestPrices()); // The cold cache retains only XCH/USD.
                Parallel.For(0, 50, _ => cache.RefreshInBackgroundIfDue());
                await server.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(SpinWait.SpinUntil(() => cache.GetLatestPrices().Any(p => p.To == "USD" && p.Price == 12.5m),
                    TimeSpan.FromSeconds(5)));
                Assert.Equal(1, Volatile.Read(ref received));
                Assert.Single(cache.GetLatestPrices());
                Assert.True(ReadNextAttempt(settings.Value.PriceCachePath) >= DateTime.UtcNow.AddMinutes(9));
            }
            using var reopened = new PriceCacheService(NullLogger<PriceCacheService>.Instance, settings);
            Assert.Equal(12.5m, reopened.GetLatestPrices().Single(p => p.To == "USD").Price);
            reopened.RefreshInBackgroundIfDue();
            await Task.Delay(100);
            Assert.Equal(1, Volatile.Read(ref received)); // Restart preserves the cooldown.
        }
        finally
        {
            listener.Stop();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static DateTime ReadNextAttempt(string path)
    {
        using var db = new SqliteConnection($"Data Source={path}");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT next_attempt_utc FROM price_refresh_state WHERE id=1";
        return DateTime.Parse((string)cmd.ExecuteScalar()!, null,
            System.Globalization.DateTimeStyles.RoundtripKind);
    }
}
