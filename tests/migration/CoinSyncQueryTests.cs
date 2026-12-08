using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using WalletServer.Helpers;
using chia.dotnet;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Xunit;

namespace WalletBackend.MigrationTests;

public class CoinSyncQueryTests
{
    [Theory]
    [InlineData(0UL)]
    [InlineData(1UL)]
    [InlineData(127UL)]
    [InlineData(128UL)]
    [InlineData(18446744073709551615UL)]
    public void PrecomputedCoinRecordKeepsJsonShape(ulong amount)
    {
        var record = new CoinRecord
        {
            Coin = new Coin
            {
                ParentCoinInfo = "0x" + new string('a', 64),
                PuzzleHash = "0x" + new string('b', 64),
                Amount = new BigInteger(amount),
            },
            ConfirmedBlockIndex = 123,
            SpentBlockIndex = 456,
            Spent = true,
            Coinbase = false,
            Timestamp = 1792408832,
        };
        var row = new ChiaCoinStore.PageRow(record, 456, record.Coin.CoinId);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        var expected = JsonSerializer.SerializeToUtf8Bytes(record, options);
        var actual = JsonSerializer.SerializeToUtf8Bytes(CoinRecordOutput.FromPageRow(row), options);
        Assert.True(JsonNode.DeepEquals(
            JsonNode.Parse(System.Text.Encoding.UTF8.GetString(expected)),
            JsonNode.Parse(System.Text.Encoding.UTF8.GetString(actual))));
    }

    [Fact]
    public async Task ConcurrentRequestsBuildOneCoinSnapshot()
    {
        using var cache = new CoinSnapshotCache();
        var builds = 0;
        var tasks = Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
            cache.GetOrCreate("same-query", () =>
            {
                Interlocked.Increment(ref builds);
                Thread.Sleep(50);
                return Array.Empty<ChiaCoinStore.PageRow>();
            }))).ToArray();
        await Task.WhenAll(tasks);
        Assert.Equal(1, builds);
    }

    [Fact]
    public async Task CachedCoinSnapshotNeedsChainValidationLease()
    {
        using var cache = new CoinSnapshotCache();
        cache.GetOrCreate("query", () => Array.Empty<ChiaCoinStore.PageRow>());
        Assert.False(cache.TryGetRecentlyValidated("query", out _));
        cache.MarkValidated("query");
        Assert.True(cache.TryGetRecentlyValidated("query", out _));
        await Task.Delay(1100);
        Assert.False(cache.TryGetRecentlyValidated("query", out _));
        cache.Remove("query");
        Assert.False(cache.TryGetRecentlyValidated("query", out _));
    }

    [Fact]
    public async Task AheadPeakRefreshEventuallySeesNewBlock()
    {
        var directory = Path.Combine(Path.GetTempPath(), "pawket-peak-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "chia.sqlite");
        try
        {
            using (var setup = new SqliteConnection($"Data Source={path}"))
            {
                setup.Open();
                using var cmd = setup.CreateCommand();
                cmd.CommandText = @"
                    CREATE TABLE database_version(version INTEGER);
                    INSERT INTO database_version VALUES(2);
                    CREATE TABLE coin_record(coin_name BLOB, coin_parent BLOB, puzzle_hash BLOB,
                        amount BLOB, confirmed_index INTEGER, spent_index INTEGER,
                        coinbase INTEGER, timestamp INTEGER);
                    CREATE TABLE hints(coin_id BLOB, hint BLOB);
                    CREATE TABLE full_blocks(header_hash BLOB PRIMARY KEY, height INTEGER, in_main_chain INTEGER);
                    INSERT INTO full_blocks VALUES(zeroblob(32), 10, 1);";
                cmd.ExecuteNonQuery();
            }

            var store = new ChiaCoinStore(Options.Create(new AppSettings { ChiaDbPath = path }));
            var cache = new ChainPointCache();
            using (var db = store.Open())
            using (var tx = db.BeginTransaction(deferred: true))
                Assert.Equal(10U, cache.GetLatest(store, db, tx)!.Height);
            using (var db = store.Open())
            using (var tx = db.BeginTransaction(deferred: true))
                Assert.Equal(10U, cache.GetLatest(store, db, tx, 11)!.Height);

            using (var update = new SqliteConnection($"Data Source={path}"))
            {
                update.Open();
                using var cmd = update.CreateCommand();
                cmd.CommandText = "INSERT INTO full_blocks VALUES(x'0100000000000000000000000000000000000000000000000000000000000000',11,1)";
                cmd.ExecuteNonQuery();
            }

            await Task.Delay(150);
            using (var db = store.Open())
            using (var tx = db.BeginTransaction(deferred: true))
                Assert.Equal(11U, cache.GetLatest(store, db, tx, 11)!.Height);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void BothModeDeduplicatesAndIncludesLaterSpends()
    {
        var directory = Path.Combine(Path.GetTempPath(), "pawket-sync-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "chia.sqlite");
        var hash = "0x" + new string('a', 64);
        try
        {
            using (var setup = new SqliteConnection($"Data Source={path}"))
            {
                setup.Open();
                using var cmd = setup.CreateCommand();
                cmd.CommandText = @"
                    CREATE TABLE database_version(version INTEGER);
                    INSERT INTO database_version VALUES(2);
                    CREATE TABLE coin_record(coin_name BLOB PRIMARY KEY, coin_parent BLOB,
                        puzzle_hash BLOB, amount BLOB, confirmed_index INTEGER, spent_index INTEGER,
                        coinbase INTEGER, timestamp INTEGER);
                    CREATE TABLE hints(coin_id BLOB, hint BLOB);
                    CREATE TABLE full_blocks(header_hash BLOB PRIMARY KEY, height INTEGER, in_main_chain INTEGER);
                    INSERT INTO full_blocks VALUES(zeroblob(32), 10, 1);
                    INSERT INTO coin_record VALUES
                        (zeroblob(32),zeroblob(32),$hash,x'0000000000000001',5,12,0,5),
                        (x'0100000000000000000000000000000000000000000000000000000000000000',
                         zeroblob(32),zeroblob(32),x'0000000000000001',11,0,0,11),
                        (x'0200000000000000000000000000000000000000000000000000000000000000',
                         zeroblob(32),$hash,x'0000000000000001',4,0,0,4);
                    INSERT INTO hints VALUES
                        (zeroblob(32),$hash),
                        (x'0100000000000000000000000000000000000000000000000000000000000000',$hash);";
                cmd.Parameters.AddWithValue("$hash", Convert.FromHexString(hash[2..]));
                cmd.ExecuteNonQuery();
            }

            var store = new ChiaCoinStore(Options.Create(new AppSettings { ChiaDbPath = path }));
            using var db = store.Open();
            using var tx = db.BeginTransaction(deferred: true);
            var snapshot = store.GetMainChainPoint(db, transaction: tx)!;
            Assert.Equal(10U, snapshot.Height);
            var rows = store.GetCoinSnapshot(db, hash, "both", 10, 12, tx);
            Assert.Equal(2, rows.Length);
            Assert.Equal(2, rows.Select(x => Convert.ToHexString(x.CoinId)).Distinct().Count());
            Assert.Contains(rows, x => x.Record.ConfirmedBlockIndex == 5 && x.Record.SpentBlockIndex == 12);
            Assert.Contains(rows, x => x.Record.ConfirmedBlockIndex == 11);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
