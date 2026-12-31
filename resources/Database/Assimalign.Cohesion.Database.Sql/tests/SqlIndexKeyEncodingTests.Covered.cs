using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlIndexKeyEncodingTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - The planner projects exactly reconstructible key types from a plain index")]
    public async Task ExplainAnalyze_KeyStorageTypes_ShouldMatchReconstructionEligibility()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("cover-key-types", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        (string Sql, bool Exact)[] types =
        [
            ("BOOLEAN", true), ("TINYINT", true), ("SMALLINT", true), ("INT", true), ("BIGINT", true),
            ("NUMERIC(12,2)", true), ("NUMERIC(12)", true), ("NUMERIC", false), ("BYTEA", true), ("UUID", true), ("DATE", true), ("TIME", true),
            ("INTERVAL", true), ("JSONB", false), ("JSON", true), ("VARCHAR(10) COLLATE binary", true),
            ("TEXT COLLATE case_insensitive", false), ("TEXT COLLATE case_accent_insensitive", false),
            ("CHAR(4) COLLATE binary", true), ("REAL", false), ("DOUBLE PRECISION", false),
            ("TIMESTAMP", false), ("TIMESTAMPTZ", false),
        ];
        string columns = string.Join(", ", types.Select((item, i) => $"k{i} {item.Sql}"));
        await session.ExecuteAsync($"CREATE TABLE t ({columns})", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO t(k0) VALUES(NULL)", cancellationToken: token);
        for (int i = 0; i < types.Length; i++)
        {
            await session.ExecuteAsync($"CREATE INDEX ix{i} ON t(k{i})", cancellationToken: token);
            var plan = await SqlPartialIndexTests.Rows(session, $"EXPLAIN ANALYZE SELECT k{i} FROM t");
            var scan = plan.Single(row => Equals(row[2], types[i].Exact ? "IndexOnlyScan" : "TableScan"));
            if (types[i].Exact)
            {
                scan[4].ShouldBe($"ix{i}");
                scan[5].ShouldBeOfType<string>().ShouldContain("base_rows_fetched=0");
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A width change can reinterpret a missing trailing field after its INCLUDE payload was built")]
    public async Task ExecuteAsync_AddedDefaultAndWidthChange_ShouldReadCurrentHeapValue()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("cover-missing-width", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE t (k INT, extra INT)", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO t VALUES (1,7)", cancellationToken: token);
        await session.ExecuteAsync("ALTER TABLE t ADD COLUMN v VARCHAR(1) DEFAULT 'x '", cancellationToken: token);
        await session.ExecuteAsync("CREATE INDEX ix ON t(k) INCLUDE(v)", cancellationToken: token);
        const string query = "SELECT v FROM t WHERE k=1";
        (await SqlPartialIndexTests.Rows(session, query)).Single()[0].ShouldBe("x");
        await session.ExecuteAsync("ALTER TABLE t ALTER COLUMN v TYPE VARCHAR(2)", cancellationToken: token);
        // Selecting extra requires the physical row because the index has no copy of it.
        (await SqlPartialIndexTests.Rows(session, "SELECT v, extra FROM t WHERE k=1")).Single()[0].ShouldBe("x ");
        (await SqlPartialIndexTests.Rows(session, query)).Single()[0].ShouldBe("x ");
        var plan = await SqlPartialIndexTests.Rows(session, "EXPLAIN ANALYZE " + query);
        plan.ShouldNotContain(row => Equals(row[2], "IndexOnlyScan"));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - The first columns of a key end where their own components end")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void PrefixLength_EveryTypeAndOrder_ShouldEndAtTheColumn(int bits)
    {
        // Arrange
        var order = (SqlCatalogIndexKeyOrder)bits;
        foreach (var (type, value, other) in
            from item in Values()
            from value in item.Values
            from other in Enum.GetValues<SqlCatalogIndexKeyOrder>()
            select (item.Type, value, other))
        {
            byte[] component = Encode(type, value, Collation.Binary, order);
            byte[] missing = Encode(DatabaseType.Int32, null, Collation.Binary, other);
            byte[] key = [.. component, .. missing, .. component];

            // Act
            int[] lengths = [.. Enumerable.Range(1, 3).Select(columns => SqlIndexKeyEncoding.PrefixLength(key, [order, other, order], columns))];

            // Assert
            lengths.ShouldBe([component.Length, component.Length + 1, key.Length], $"{type}/{order}/{other}: {value}");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Covered key values round-trip against heap rows under each direction and NULL placement")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void DecodeCoveredKey_GeneratedComponents_ShouldMatchHeapRepresentation(int bits)
    {
        // A decimal that is stored in a column with a scale has exactly that scale.
        var declared = new DatabaseTypeInfo(DatabaseType.Decimal, precision: 28, scale: 3);
        object?[] scaled = Values().Single(item => item.Type == DatabaseType.Decimal).Values.Where(value => value is null or > -1e24m and < 1e24m)
            .Select(value => value is decimal number ? SqlCastConverter.ApplyModifiers(number, declared) : null).ToArray();
        foreach (var (info, samples) in Values().Select(item => (Info: new DatabaseTypeInfo(item.Type), item.Values)).Append((declared, scaled)))
        {
            var type = info.Type;
            foreach (var collation in new[] { Collation.Binary, Collation.CaseInsensitive, Collation.CaseAccentInsensitive })
            {
                var table = new SqlCatalogTable(1, "dbo", "sample",
                [
                    new SqlCatalogColumn("candidate", info),
                    new SqlCatalogColumn("suffix", new DatabaseTypeInfo(DatabaseType.Int32)),
                    new SqlCatalogColumn("folded", new DatabaseTypeInfo(DatabaseType.String), collation: Collation.CaseAccentInsensitive),
                ]);
                bool exact = type switch
                {
                    DatabaseType.String or DatabaseType.Json => collation == Collation.Binary,
                    DatabaseType.Decimal => info == declared,
                    DatabaseType.Character or DatabaseType.Float32 or DatabaseType.Float64 or
                        DatabaseType.DateTime or DatabaseType.DateTimeOffset or DatabaseType.JsonBinary => false,
                    _ => true,
                };
                SqlIndexKeyEncoding.CanReconstruct(info, collation).ShouldBe(exact);
                SqlCatalogIndexKeyOrder[] orders = [(SqlCatalogIndexKeyOrder)(bits ^ 2),
                    (SqlCatalogIndexKeyOrder)bits, (SqlCatalogIndexKeyOrder)(bits ^ 3)];
                foreach (object? candidate in samples)
                {
                    byte[] key = Encode(DatabaseType.String, "É\0É", Collation.CaseAccentInsensitive, orders[0])
                        .Concat(Encode(type, candidate, collation, orders[1]))
                        .Concat(Encode(DatabaseType.Int32, -123, collation, orders[2])).ToArray();
                    object?[] actual = new object?[3];
                    SqlIndexKeyEncoding.DecodeCoveredKey(key, table, [2, 0, 1], orders, collation, actual);
                    actual[1].ShouldBe(-123);
                    actual[2].ShouldBeNull();
                    if (!exact) { actual[0].ShouldBeNull(); continue; }

                    byte[] record = SqlRowCodec.Encode(table, [candidate, -123, "É\0É"], TransactionSequence.None);
                    var heap = SqlRowCodec.Decode(record, table, out _, out _, out _);
                    if (heap[0] is byte[] bytes) { actual[0].ShouldBeOfType<byte[]>().ShouldBe(bytes); }
                    else if (heap[0] is decimal number) { decimal.GetBits(actual[0].ShouldBeOfType<decimal>()).ShouldBe(decimal.GetBits(number)); }
                    else { actual[0].ShouldBe(heap[0]); }
                }
            }
        }
        SqlIndexKeyEncoding.CanReconstruct(new DatabaseTypeInfo(DatabaseType.Vector), Collation.Binary).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Lossy key encodings collapse distinct stored representations")]
    public void CanReconstruct_LossyKeyComponents_ShouldRejectCollisions()
    {
        var utc = DateTimeOffset.UnixEpoch;
        (DatabaseType Type, Collation Collation, object First, object Second)[] collisions =
        [
            (DatabaseType.String, Collation.CaseInsensitive, "A", "a"),
            (DatabaseType.Decimal, Collation.Binary, 1.5m, 1.50m),
            (DatabaseType.JsonBinary, Collation.Binary, SqlJsonbValue.Normalize("1.0"), SqlJsonbValue.Normalize("1.00")),
            (DatabaseType.Json, Collation.CaseAccentInsensitive, "\"É\"", "\"e\""),
            (DatabaseType.Character, Collation.Binary, new SqlCharacter("x"), new SqlCharacter("x  ")),
            (DatabaseType.Float32, Collation.Binary, 0f, BitConverter.Int32BitsToSingle(int.MinValue)),
            (DatabaseType.Float64, Collation.Binary, 0d, BitConverter.Int64BitsToDouble(long.MinValue)),
            (DatabaseType.DateTime, Collation.Binary, utc.UtcDateTime, DateTime.SpecifyKind(utc.UtcDateTime, DateTimeKind.Local)),
            (DatabaseType.DateTimeOffset, Collation.Binary, utc, utc.ToOffset(TimeSpan.FromHours(5))),
        ];
        foreach (var (type, collation, first, second) in collisions)
        {
            var table = new SqlCatalogTable(1, "dbo", "t", [new SqlCatalogColumn("v", new DatabaseTypeInfo(type))]);
            byte[] row1 = SqlRowCodec.Encode(table, [first], TransactionSequence.None);
            byte[] row2 = SqlRowCodec.Encode(table, [second], TransactionSequence.None);
            row1.SequenceEqual(row2).ShouldBeFalse();
            foreach (var order in Enum.GetValues<SqlCatalogIndexKeyOrder>())
            {
                Encode(type, first, collation, order).ShouldBe(Encode(type, second, collation, order));
            }
            SqlIndexKeyEncoding.CanReconstruct(new DatabaseTypeInfo(type), collation).ShouldBeFalse();
        }
    }
}
