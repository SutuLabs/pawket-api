using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using System.Text.Json;
using WalletServer.Controllers;
using WalletServer.Helpers;
using Xunit;

namespace WalletBackend.MigrationTests;

public class NewCoinQueryTests
{
    [Fact]
    public void AotRequestMetadataAcceptsKnownFieldsAndRejectsLegacyFields()
    {
        var hashes = JsonSerializer.Deserialize("{\"hashes\":[\"" + CoinDatabase.HashA +
            "\"],\"pageLength\":2}", AotJsonContext.Default.CoinsByHashesRequest);
        Assert.Equal(2, hashes!.pageLength);
        var ids = JsonSerializer.Deserialize("{\"coinIds\":[\"" + CoinDatabase.Id1 + "\"]}",
            AotJsonContext.Default.CoinsByIdsRequest);
        Assert.Single(ids!.coinIds!);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(
            "{\"coinIds\":[],\"includeAnalysis\":true}", AotJsonContext.Default.CoinsByIdsRequest));
    }

    [Fact]
    public void HashPagesDeduplicateMatchesAndContinueAtKey()
    {
        using var fixture = new CoinDatabase();
        using var db = fixture.Store.Open();
        var first = fixture.Store.GetNewCoinPage(db, [CoinDatabase.HashA, CoinDatabase.HashB],
            "both", null, 20, 2);
        Assert.Equal(2, first.Length);
        Assert.Equal(2, first.Select(x => Convert.ToHexString(x.Row.CoinId)).Distinct().Count());
        var matched = Assert.Single(first.Where(x =>
            Convert.ToHexString(x.Row.CoinId) == CoinDatabase.Id1));
        Assert.Equal([CoinDatabase.HashB.ToLowerInvariant()], matched.MatchedHashes);
        var next = fixture.Store.GetNewCoinPage(db, [CoinDatabase.HashA, CoinDatabase.HashB],
            "both", null, 20, 2, first[^1].Row.SortHeight, first[^1].Row.CoinId);
        Assert.Single(next);
        Assert.Equal(3, first.Length + next.Length);
        Assert.Empty(fixture.Store.GetNewCoinPage(db, [CoinDatabase.HashA], "both", 20, 20, 10));
    }

    [Fact]
    public void IdLookupUsesRequestedSnapshotAndOmitsFutureCoin()
    {
        using var fixture = new CoinDatabase();
        using var db = fixture.Store.Open();
        var ids = new[] { CoinDatabase.Id1, CoinDatabase.Id2, CoinDatabase.Id3 };
        var earlier = fixture.Store.GetCoinsByIds(db, ids, 10);
        Assert.Equal(2, earlier.Length);
        Assert.Equal(0U, earlier.Single(x => Convert.ToHexString(x.CoinId) == CoinDatabase.Id1).Record.SpentBlockIndex);
        var latest = fixture.Store.GetCoinsByIds(db, ids, 20);
        Assert.Equal(3, latest.Length);
        Assert.Equal(12U, latest.Single(x => Convert.ToHexString(x.CoinId) == CoinDatabase.Id1).Record.SpentBlockIndex);
    }

    private sealed class CoinDatabase : IDisposable
    {
        public const string HashA = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        public const string HashB = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
        public const string Id1 = "0100000000000000000000000000000000000000000000000000000000000000";
        public const string Id2 = "0200000000000000000000000000000000000000000000000000000000000000";
        public const string Id3 = "0300000000000000000000000000000000000000000000000000000000000000";
        private readonly string directory = Path.Combine(Path.GetTempPath(), "pawket-new-coins-" + Guid.NewGuid().ToString("N"));
        public ChiaCoinStore Store { get; }

        public CoinDatabase()
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "chia.sqlite");
            using var db = new SqliteConnection($"Data Source={path}");
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = $@"
                CREATE TABLE database_version(version INTEGER);
                INSERT INTO database_version VALUES(2);
                CREATE TABLE coin_record(coin_name BLOB PRIMARY KEY, coin_parent BLOB,
                    puzzle_hash BLOB, amount BLOB, confirmed_index INTEGER, spent_index INTEGER,
                    coinbase INTEGER, timestamp INTEGER);
                CREATE INDEX coin_ph ON coin_record(puzzle_hash);
                CREATE TABLE hints(coin_id BLOB, hint BLOB);
                CREATE INDEX hints_hint ON hints(hint);
                CREATE TABLE full_blocks(header_hash BLOB PRIMARY KEY, height INTEGER, in_main_chain INTEGER);
                INSERT INTO full_blocks VALUES(zeroblob(32),20,1);
                INSERT INTO coin_record VALUES
                    (x'{Id1}',zeroblob(32),x'{HashA}',x'0000000000000080',5,12,0,5),
                    (x'{Id2}',zeroblob(32),x'{HashB}',x'0000000000000001',10,0,0,10),
                    (x'{Id3}',zeroblob(32),x'{HashA}',x'0000000000000001',11,0,0,11);
                INSERT INTO hints VALUES(x'{Id1}',x'{HashA}'),(x'{Id1}',x'{HashB}');";
            cmd.ExecuteNonQuery();
            Store = new ChiaCoinStore(Options.Create(new AppSettings { ChiaDbPath = path }));
        }

        public void Dispose() => Directory.Delete(directory, true);
    }
}
