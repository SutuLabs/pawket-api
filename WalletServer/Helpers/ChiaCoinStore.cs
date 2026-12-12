using System.Buffers.Binary;
using chia.dotnet;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace WalletServer.Helpers;

/// <summary>Read-only access to the existing Chia full-node v2 coin and hint indexes.</summary>
public sealed class ChiaCoinStore
{
    public record PageRow(CoinRecord Record, long SortHeight, byte[] CoinId);

    private readonly string connectionString;
    private readonly object schemaGate = new();
    private bool schemaChecked;

    public ChiaCoinStore(IOptions<AppSettings> options)
    {
        var path = Path.GetFullPath(options.Value.ChiaDbPath);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
        }.ToString();
    }

    public SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        try
        {
            db.Open();
            using var queryOnly = db.CreateCommand();
            queryOnly.CommandText = "PRAGMA query_only=ON";
            queryOnly.ExecuteNonQuery();
            lock (schemaGate)
            {
                if (!schemaChecked)
                {
                    using var version = db.CreateCommand();
                    version.CommandText = "SELECT version FROM database_version LIMIT 1";
                    if (Convert.ToInt64(version.ExecuteScalar()) != 2)
                        throw new InvalidDataException("Unsupported Chia database version");
                    RequireColumns(db, "coin_record", "coin_name", "coin_parent", "puzzle_hash", "amount",
                        "confirmed_index", "spent_index", "coinbase", "timestamp");
                    RequireColumns(db, "hints", "coin_id", "hint");
                    RequireColumns(db, "full_blocks", "header_hash", "height", "in_main_chain");
                    schemaChecked = true;
                }
            }
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private static void RequireColumns(SqliteConnection db, string table, params string[] names)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table})";
        using var reader = cmd.ExecuteReader();
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read()) found.Add(reader.GetString(1));
        if (names.Any(name => !found.Contains(name)))
            throw new InvalidDataException($"Unsupported Chia database schema: {table}");
    }

    public record ChainPoint(uint Height, string HeaderHash);

    public ChainPoint? GetMainChainPoint(SqliteConnection db, uint? height = null,
        SqliteTransaction? transaction = null)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = height.HasValue
            ? "SELECT height,header_hash FROM full_blocks WHERE height=$height AND in_main_chain=1 LIMIT 1"
            : "SELECT height,header_hash FROM full_blocks WHERE in_main_chain=1 ORDER BY height DESC LIMIT 1";
        if (height.HasValue) cmd.Parameters.AddWithValue("$height", (long)height.Value);
        using var reader = cmd.ExecuteReader();
        return reader.Read()
            ? new ChainPoint(checked((uint)reader.GetInt64(0)),
                "0x" + Convert.ToHexString(reader.GetFieldValue<byte[]>(1)).ToLowerInvariant())
            : null;
    }

    public PageRow[] GetCoinSnapshot(SqliteConnection db, string hash, string matchBy,
        uint? afterHeight, uint snapshotHeight, SqliteTransaction? transaction = null)
    {
        // Union candidate IDs first, so each side can use its own hash index.
        var source = matchBy switch
        {
            "puzzleHash" => "SELECT coin_name FROM coin_record WHERE puzzle_hash=$hash",
            "hint" => "SELECT coin_id AS coin_name FROM hints WHERE hint=$hash",
            "both" => "SELECT coin_name FROM coin_record WHERE puzzle_hash=$hash UNION SELECT coin_id FROM hints WHERE hint=$hash",
            _ => throw new ArgumentOutOfRangeException(nameof(matchBy)),
        };
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $@"
            WITH candidate AS ({source}), eligible AS (
                SELECT c.coin_name,c.coin_parent,c.puzzle_hash,c.amount,c.confirmed_index,
                    c.coinbase,c.timestamp,
                    CASE WHEN c.spent_index<=0 OR c.spent_index>$snapshot THEN 0
                         ELSE c.spent_index END AS effective_spent
                FROM candidate x JOIN coin_record c ON c.coin_name=x.coin_name
                WHERE c.confirmed_index<=$snapshot
            )
            SELECT coin_name,coin_parent,puzzle_hash,amount,confirmed_index,effective_spent,
                coinbase,timestamp,max(confirmed_index,effective_spent) AS sort_height
            FROM eligible
            WHERE $after IS NULL OR confirmed_index>$after OR effective_spent>$after
            ORDER BY sort_height DESC,coin_name DESC";
        cmd.Parameters.AddWithValue("$hash", Hex(hash));
        cmd.Parameters.AddWithValue("$snapshot", (long)snapshotHeight);
        cmd.Parameters.AddWithValue("$after", afterHeight.HasValue ? (object)(long)afterHeight.Value : DBNull.Value);
        using var reader = cmd.ExecuteReader();
        var rows = new List<PageRow>();
        while (reader.Read()) rows.Add(ReadPageRow(reader));
        return rows.ToArray();
    }

    private static PageRow ReadPageRow(SqliteDataReader reader)
    {
        var id = reader.GetFieldValue<byte[]>(0);
        var record = new CoinRecord
        {
            Coin = new Coin
            {
                ParentCoinInfo = "0x" + Convert.ToHexString(reader.GetFieldValue<byte[]>(1)).ToLowerInvariant(),
                PuzzleHash = "0x" + Convert.ToHexString(reader.GetFieldValue<byte[]>(2)).ToLowerInvariant(),
                Amount = ReadAmount(reader.GetFieldValue<byte[]>(3)),
            },
            ConfirmedBlockIndex = checked((uint)reader.GetInt64(4)),
            SpentBlockIndex = checked((uint)reader.GetInt64(5)),
            Spent = reader.GetInt64(5) != 0,
            Coinbase = reader.GetInt64(6) != 0,
            Timestamp = checked((ulong)reader.GetInt64(7)),
        };
        return new PageRow(record, reader.GetInt64(8), id);
    }

    public PageRow[] GetPage(SqliteConnection db, string hash, bool hint, bool includeSpent,
        uint? startHeight, uint? endHeight, uint snapshotHeight, long offset, int limit,
        long? afterHeight = null, byte[]? afterCoinId = null,
        CancellationToken cancellationToken = default)
    {
        var from = hint
            ? "hints h JOIN coin_record c ON c.coin_name=h.coin_id"
            : "coin_record c";
        var key = hint ? "h.hint" : "c.puzzle_hash";
        using var cmd = db.CreateCommand();
        cmd.CommandText = $@"
            WITH eligible AS (
                SELECT c.coin_name,c.coin_parent,c.puzzle_hash,c.amount,c.confirmed_index,
                    c.coinbase,c.timestamp,
                    CASE WHEN c.spent_index<=0 OR c.spent_index>$snapshot THEN 0
                         ELSE c.spent_index END AS effective_spent
                FROM {from}
                WHERE {key}=$hash AND c.confirmed_index<=$snapshot
                    AND c.confirmed_index>=$start AND c.confirmed_index<$end
                    AND ($includeSpent=1 OR c.spent_index<=0 OR c.spent_index>$snapshot)
            ), ordered AS (
                SELECT *,max(confirmed_index,effective_spent) AS sort_height FROM eligible
            )
            SELECT coin_name,coin_parent,puzzle_hash,amount,confirmed_index,effective_spent,
                coinbase,timestamp,sort_height FROM ordered
            WHERE $afterHeight IS NULL OR sort_height<$afterHeight
                OR (sort_height=$afterHeight AND coin_name<$afterCoinId)
            ORDER BY sort_height DESC,coin_name DESC LIMIT $limit OFFSET $offset";
        cmd.Parameters.AddWithValue("$hash", Hex(hash));
        cmd.Parameters.AddWithValue("$snapshot", (long)snapshotHeight);
        cmd.Parameters.AddWithValue("$start", (long)(startHeight ?? 0));
        cmd.Parameters.AddWithValue("$end", endHeight.HasValue ? (long)endHeight.Value : (long)snapshotHeight + 1);
        cmd.Parameters.AddWithValue("$includeSpent", includeSpent ? 1 : 0);
        cmd.Parameters.AddWithValue("$afterHeight", afterHeight is null ? DBNull.Value : afterHeight.Value);
        cmd.Parameters.AddWithValue("$afterCoinId", afterCoinId is null ? DBNull.Value : afterCoinId);
        cmd.Parameters.AddWithValue("$limit", Math.Max(0, limit));
        cmd.Parameters.AddWithValue("$offset", Math.Max(0, offset));
        cancellationToken.ThrowIfCancellationRequested();
        using var reader = cmd.ExecuteReader();
        var result = new List<PageRow>();
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = reader.GetFieldValue<byte[]>(0);
            var record = new CoinRecord
            {
                Coin = new Coin
                {
                    ParentCoinInfo = "0x" + Convert.ToHexString(reader.GetFieldValue<byte[]>(1)).ToLowerInvariant(),
                    PuzzleHash = "0x" + Convert.ToHexString(reader.GetFieldValue<byte[]>(2)).ToLowerInvariant(),
                    Amount = ReadAmount(reader.GetFieldValue<byte[]>(3)),
                },
                ConfirmedBlockIndex = checked((uint)reader.GetInt64(4)),
                SpentBlockIndex = checked((uint)reader.GetInt64(5)),
                Spent = reader.GetInt64(5) != 0,
                Coinbase = reader.GetInt64(6) != 0,
                Timestamp = checked((ulong)reader.GetInt64(7)),
            };
            result.Add(new PageRow(record, reader.GetInt64(8), id));
        }
        return result.ToArray();
    }

    public FullBalanceInfo GetBalance(SqliteConnection db, string puzzleHash, uint snapshotHeight,
        CancellationToken cancellationToken = default)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT amount,spent_index FROM coin_record WHERE puzzle_hash=$hash AND confirmed_index<=$snapshot";
        cmd.Parameters.AddWithValue("$hash", Hex(puzzleHash));
        cmd.Parameters.AddWithValue("$snapshot", (long)snapshotHeight);
        cancellationToken.ThrowIfCancellationRequested();
        using var reader = cmd.ExecuteReader();
        long unspent = 0, spent = 0;
        int unspentCount = 0, spentCount = 0;
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var amount = ReadAmount(reader.GetFieldValue<byte[]>(0));
            if (amount == 0) continue;
            var spentHeight = reader.GetInt64(1);
            if (spentHeight > 0 && spentHeight <= snapshotHeight)
            {
                spent = checked(spent + checked((long)amount));
                spentCount++;
            }
            else
            {
                unspent = checked(unspent + checked((long)amount));
                unspentCount++;
            }
        }
        return new FullBalanceInfo(unspent, unspentCount, spent, spentCount);
    }

    private static byte[] Hex(string value) => Convert.FromHexString(value.Unprefix0x());

    private static ulong ReadAmount(byte[] amount)
    {
        if (amount.Length != 8) throw new InvalidDataException("Unsupported Chia coin amount encoding");
        return BinaryPrimitives.ReadUInt64BigEndian(amount);
    }
}
