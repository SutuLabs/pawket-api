using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using WalletServer.Helpers;
using Xunit;

namespace WalletBackend.MigrationTests;

public class ChiaCoinStoreSnapshotTests
{
    [Fact]
    public void NegativeSpentIndexIsUnspentInSnapshotPageAndBalance()
    {
        var directory = Path.Combine(Path.GetTempPath(), "pawket-negative-spent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "chia.sqlite");
        var hash = "0x" + new string('a', 64);
        try
        {
            using (var setup = new SqliteConnection($"Data Source={path}"))
            {
                setup.Open();
                using var command = setup.CreateCommand();
                command.CommandText = @"
                    CREATE TABLE database_version (version INTEGER);
                    INSERT INTO database_version VALUES (2);
                    CREATE TABLE coin_record (
                        coin_name BLOB PRIMARY KEY, coin_parent BLOB, puzzle_hash BLOB,
                        amount BLOB, confirmed_index INTEGER, spent_index INTEGER,
                        coinbase INTEGER, timestamp INTEGER);
                    CREATE TABLE hints (coin_id BLOB, hint BLOB);
                    CREATE TABLE full_blocks (header_hash BLOB PRIMARY KEY, height INTEGER, in_main_chain INTEGER);
                    INSERT INTO full_blocks VALUES (zeroblob(32), 20, 1);
                    INSERT INTO coin_record VALUES
                        (zeroblob(32), zeroblob(32), $hash, x'0000000000000005', 9, -1, 0, 9),
                        (x'0100000000000000000000000000000000000000000000000000000000000000',
                         zeroblob(32), $hash, x'0000000000000007', 10, 0, 0, 10),
                        (x'0200000000000000000000000000000000000000000000000000000000000000',
                         zeroblob(32), $hash, x'0000000000000003', 11, 12, 0, 11);
                    INSERT INTO hints VALUES (zeroblob(32), $hash);";
                command.Parameters.AddWithValue("$hash", Convert.FromHexString(hash[2..]));
                command.ExecuteNonQuery();
            }

            var store = new ChiaCoinStore(Options.Create(new AppSettings { ChiaDbPath = path }));
            using var db = store.Open();
            var hinted = Assert.Single(store.GetCoinSnapshot(db, hash, "hint", null, 20));
            Assert.False(hinted.Record.Spent);
            Assert.Equal(0U, hinted.Record.SpentBlockIndex);
            Assert.Equal(9, hinted.SortHeight);
            Assert.Empty(store.GetCoinSnapshot(db, hash, "hint", 9, 20));

            var page = store.GetPage(db, hash, false, false, null, null, 20, 0, 10);
            Assert.Equal(2, page.Length);
            Assert.All(page, row => Assert.False(row.Record.Spent));
            Assert.Contains(page, row => row.Record.ConfirmedBlockIndex == 9 && row.Record.SpentBlockIndex == 0);

            var balance = store.GetBalance(db, hash, 20);
            Assert.Equal(12, balance.Amount);
            Assert.Equal(2, balance.CoinCount);
            Assert.Equal(3, balance.SpentAmount);
            Assert.Equal(1, balance.SpentCount);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void LaterConfirmationsAndSpendsDoNotChangeAnEarlierPageSnapshot()
    {
        var directory = Path.Combine(Path.GetTempPath(), "pawket-coin-snapshot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "chia.sqlite");
        var hash = "0x" + new string('a', 64);
        try
        {
            using (var setup = new SqliteConnection($"Data Source={path}"))
            {
                setup.Open();
                using var command = setup.CreateCommand();
                command.CommandText = @"
                    CREATE TABLE database_version (version INTEGER);
                    INSERT INTO database_version VALUES (2);
                    CREATE TABLE coin_record (
                        coin_name BLOB PRIMARY KEY, coin_parent BLOB, puzzle_hash BLOB,
                        amount BLOB, confirmed_index INTEGER, spent_index INTEGER,
                        coinbase INTEGER, timestamp INTEGER);
                    CREATE TABLE hints (coin_id BLOB, hint BLOB);
                    CREATE TABLE full_blocks (header_hash BLOB PRIMARY KEY, height INTEGER, in_main_chain INTEGER);
                    INSERT INTO coin_record VALUES
                        (zeroblob(32), zeroblob(32), $hash, x'0000000000000001', 10, 0, 0, 10),
                        (x'0100000000000000000000000000000000000000000000000000000000000000',
                         zeroblob(32), $hash, x'0000000000000001', 9, 0, 0, 9);";
                command.Parameters.AddWithValue("$hash", Convert.FromHexString(hash[2..]));
                command.ExecuteNonQuery();
            }

            var store = new ChiaCoinStore(Options.Create(new AppSettings { ChiaDbPath = path }));
            using var firstConnection = store.Open();
            using (var canceled = new CancellationTokenSource())
            {
                canceled.Cancel();
                Assert.Throws<OperationCanceledException>(() => store.GetPage(firstConnection, hash, false, false,
                    null, null, 10, 0, 1, cancellationToken: canceled.Token));
                Assert.Throws<OperationCanceledException>(() => store.GetBalance(firstConnection, hash, 10,
                    canceled.Token));
            }
            var first = Assert.Single(store.GetPage(firstConnection, hash, false, false,
                null, null, 10, 0, 1));

            using (var update = new SqliteConnection($"Data Source={path}"))
            {
                update.Open();
                using var command = update.CreateCommand();
                command.CommandText = @"
                    UPDATE coin_record SET spent_index=12 WHERE confirmed_index=9;
                    INSERT INTO coin_record VALUES
                        (x'0200000000000000000000000000000000000000000000000000000000000000',
                         zeroblob(32), $hash, x'0000000000000001', 11, 0, 0, 11);";
                command.Parameters.AddWithValue("$hash", Convert.FromHexString(hash[2..]));
                command.ExecuteNonQuery();
            }

            using var nextConnection = store.Open();
            var next = Assert.Single(store.GetPage(nextConnection, hash, false, false,
                null, null, 10, 0, 2, first.SortHeight, first.CoinId));
            Assert.Equal(9U, next.Record.ConfirmedBlockIndex);
            Assert.False(next.Record.Spent);
            Assert.Equal(0U, next.Record.SpentBlockIndex);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
