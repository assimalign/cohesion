using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Client.Internal;
using Assimalign.Cohesion.Database.Types;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Client.Tests;

public sealed class SqlArrayWireTests
{
    private enum ByteValue : byte { Zero = 0, High = 128, Max = 255 }
    private enum SignedByteValue : sbyte { Negative = -1 }

    private static void Decode(byte[] bytes)
        => SqlExecuteExchange.DecodeRow(bytes,
            [new SqlProtocolColumn("a", DatabaseType.Array, null, DatabaseType.Int32)]);

    [Theory(DisplayName = "Cohesion Test [Sql] - Malformed array cells are protocol failures")]
    [InlineData("150000000000")]
    [InlineData("151400000000")]
    [InlineData("151500000000")]
    [InlineData("15FF00000000")]
    [InlineData("150400010000")]
    [InlineData("15040000FFFF")]
    [InlineData("15040000FFFF00")]
    [InlineData("1504FFFFFFFF")]
    [InlineData("15040000000900")]
    [InlineData("15040000000100800000")]
    [InlineData("15040000000000")]
    [InlineData("15040000000180")]
    public void Decode_InvalidCell_ShouldFailWithProtocolError(string hex)
        => Should.Throw<ProtocolException>(() => Decode(Convert.FromHexString(hex))).Message.ShouldStartWith("CK02008");

    [Fact(DisplayName = "Cohesion Test [Sql] - Array truncation and deterministic bit flips cannot escape the protocol boundary")]
    public void Decode_DamagedCells_ShouldFailSafely()
    {
        var bytes = DatabaseValueCodec.EncodeComponent(new int?[] { 1, null, 3, -1, 5, 0, 6, 7, null });
        for (int i = 0; i < bytes.Length; i++)
        {
            Should.Throw<ProtocolException>(() => Decode(bytes[..i]));
            for (int bit = 1; bit <= 128; bit <<= 1)
            {
                bytes[i] ^= (byte)bit;
                try { Decode(bytes); }
                catch (ProtocolException) { }
                bytes[i] ^= (byte)bit;
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Client] - Byte-backed enum arrays bind as binary locally and over the wire")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_ByteBackedEnumArray_ShouldBindAsBinary(bool tcp)
    {
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        var token = SqlClientTestHarness.Timeout();
        harness.Engine.TryGetDatabase(SqlClientTestHarness.DatabaseName, out var database).ShouldBeTrue();
        await using var session = await database!.CreateSessionAsync(token);
        await using var connection = await harness.Client.ConnectAsync(token);
        var enumBytes = new[] { ByteValue.Zero, ByteValue.High, ByteValue.Max };
        byte[] bytes = [0, 128, 255];
        sbyte[] signed = [0, -128, -1];
        await Check(enumBytes, DatabaseType.Binary, null, bytes);
        await Check(Array.Empty<ByteValue>(), DatabaseType.Binary, null, Array.Empty<byte>());
        await Check(bytes, DatabaseType.Binary, null, bytes);
        await Check(signed, DatabaseType.Array, DatabaseType.Int8, new sbyte?[] { 0, -128, -1 });
        await Check(new[] { 1, 2 }, DatabaseType.Array, DatabaseType.Int32, new int?[] { 1, 2 });
        await Check(new byte[]?[] { (byte[])(object)enumBytes, (byte[])(object)signed, null },
            DatabaseType.Array, DatabaseType.Binary, new byte[]?[] { bytes, bytes, null });

        async Task Check<T>(Array value, DatabaseType type, DatabaseType? elementType, T[] expected)
        {
            // Reuse the same query to exercise cached metadata across element types.
            const string query = "SELECT @a";
            var parameters = new Dictionary<string, object?> { ["a"] = value };
            await using var local = (DatabaseResultSet)await session.ExecuteAsync(query, parameters, token);
            local.Columns[0].Type.ShouldBe(type);
            local.Columns[0].ElementType.ShouldBe(elementType);
            byte[] expectedCell = DatabaseValueCodec.EncodeComponent(expected);
            int count = 0;
            await foreach (var row in local.GetRowsAsync(token))
            {
                count++;
                var actual = row.GetValue(0).ShouldNotBeNull();
                actual.GetType().ShouldBe(type == DatabaseType.Binary ? value.GetType() : expected.GetType());
                DatabaseValueCodec.EncodeComponent(actual).ShouldBe(expectedCell);
            }
            count.ShouldBe(1);

            var wire = await connection.QueryAsync(query, parameters, token);
            wire.Columns[0].Type.ShouldBe(type);
            wire.Columns[0].ElementType.ShouldBe(elementType);
            Assert.Equal(expected, wire.ShouldHaveSingleItem()[0].ShouldBeOfType<T[]>());
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Client] - Unsupported array parameters have coded refusals")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_InvalidArray_ShouldKeepConnection(bool tcp)
    {
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        var token = SqlClientTestHarness.Timeout();
        harness.Engine.TryGetDatabase(SqlClientTestHarness.DatabaseName, out var database).ShouldBeTrue();
        await using var session = await database!.CreateSessionAsync(token);
        await using var connection = await harness.Client.ConnectAsync(token);
        foreach (Array value in new Array[]
        {
            new object[] { 1 }, new int[][] { [1] }, new int[1, 1], Array.CreateInstance(typeof(int), [1], [1]),
            new uint[1], new Uri[1], new byte?[1], new ByteValue?[1], new SignedByteValue[1], new DayOfWeek[1],
        })
        {
            var parameters = new Dictionary<string, object?> { ["a"] = value };
            var local = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("SELECT @a", parameters, token));
            local.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02096", value.GetType().Name);
            var failure = await Should.ThrowAsync<SqlClientException>(async () => await connection.QueryAsync("SELECT @a", parameters, token));
            failure.Kind.ShouldBe(SqlClientErrorKind.InvalidCast, value.GetType().Name);
            failure.Message.ShouldStartWith("CK02006", Case.Sensitive, value.GetType().Name);
        }
        var rows = await connection.QueryAsync("SELECT @a AS v", new Dictionary<string, object?> { ["a"] = new[] { 1, 2 } }, token);
        rows.Columns[0].ElementType.ShouldBe(DatabaseType.Int32);
        rows[0].GetFieldValue<int?[]>(0).ShouldBeSameAs(rows[0]["v"]);
        rows[0][0].ShouldBeOfType<int?[]>().ShouldBe(new int?[] { 1, 2 });
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Client] - Array parameters round-trip through ordinality and aggregation")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_UnnestParameter_ShouldPreserveElementsAndMetadata(bool tcp)
    {
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        var token = SqlClientTestHarness.Timeout();
        await using var connection = await harness.Client.ConnectAsync(token);
        const string sql = "SELECT array_agg(x ORDER BY n) FROM unnest(@a) WITH ORDINALITY AS u(x,n)";
        foreach (int?[] input in new int?[][] { [2, null, 1, 2], [], [null], [77, 42] })
        {
            var result = await connection.QueryAsync(sql, new Dictionary<string, object?> { ["a"] = input }, token);
            result.Columns[0].Type.ShouldBe(DatabaseType.Array);
            result.Columns[0].ElementType.ShouldBe(DatabaseType.Int32);
            var row = result.ShouldHaveSingleItem();
            if (input.Length == 0) { row[0].ShouldBeNull(); }
            else { row[0].ShouldBeOfType<int?[]>().ShouldBe(input); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Client] - Array aggregate and window headers match the source column over TCP")]
    [InlineData("SELECT v FROM t", 2)]
    [InlineData("SELECT ARRAY[1,2]", 1)]
    [InlineData("SELECT MIN(v) FROM t", 1)]
    [InlineData("SELECT MAX(v) FROM t", 1)]
    [InlineData("SELECT MIN(v) OVER (ORDER BY id) FROM t", 2)]
    [InlineData("SELECT MAX(v) OVER (ORDER BY id) FROM t", 2)]
    [InlineData("SELECT LAG(v) OVER (ORDER BY id) FROM t", 2)]
    [InlineData("SELECT LEAD(v) OVER (ORDER BY id) FROM t", 2)]
    [InlineData("SELECT FIRST_VALUE(v) OVER (ORDER BY id) FROM t", 2)]
    [InlineData("SELECT LAST_VALUE(v) OVER (ORDER BY id) FROM t", 2)]
    [InlineData("SELECT NTH_VALUE(v, 2) OVER (ORDER BY id) FROM t", 2)]
    [InlineData("SELECT ARRAY_AGG(id ORDER BY id) FROM t", 1)]
    [InlineData("SELECT ARRAY_AGG(id) OVER (ORDER BY id) FROM t", 2)]
    [InlineData("SELECT LAG(ARRAY[1]) OVER ()", 1)]
    [InlineData("SELECT LAG(v, 2) OVER (ORDER BY id) FROM t", 2)]
    [InlineData("SELECT LEAD(v, 1, ARRAY[9]) OVER (ORDER BY id) FROM t", 2)]
    [InlineData("SELECT LAG(v, 1, ARRAY[9::SMALLINT]) OVER (ORDER BY id) FROM t", 2)]
    [InlineData("SELECT LEAD(v::SMALLINT[], 1, v) OVER (ORDER BY id) FROM t", 2)]
    [InlineData("SELECT LAG(NULL, 1, v) OVER (ORDER BY id) FROM t", 2)]
    [InlineData("SELECT LEAD(v, 1, '{9}') OVER (ORDER BY id) FROM t", 2)]
    [InlineData("SELECT MIN(COALESCE(v, NULL)) FROM t", 1)]
    [InlineData("SELECT MAX(CASE WHEN id = 1 THEN v END) FROM t", 1)]
    [InlineData("SELECT FIRST_VALUE(COALESCE(v, NULL)) OVER (ORDER BY id) FROM t", 2)]
    [InlineData("SELECT COALESCE(MIN(v), NULL) FROM t", 1)]
    [InlineData("SELECT LAG(MIN(v)) OVER (ORDER BY id) FROM t GROUP BY id", 2)]
    [InlineData("SELECT MIN(v) FROM t WHERE FALSE", 1)]
    [InlineData("SELECT LEAD(v) OVER () FROM t WHERE FALSE", 0)]
    public async Task QueryAsync_ArrayProjection_ShouldMatchColumnHeaderAndLocalRows(string sql, int count)
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: true);
        var token = SqlClientTestHarness.Timeout();
        harness.Engine.TryGetDatabase(SqlClientTestHarness.DatabaseName, out var database).ShouldBeTrue();
        await using var session = await database!.CreateSessionAsync(token);
        await using var connection = await harness.Client.ConnectAsync(token);
        await session.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY, v INT[])", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO t VALUES (1, ARRAY[2,NULL]), (2, ARRAY[1,3])", cancellationToken: token);
        var source = (await connection.QueryAsync("SELECT v FROM t", cancellationToken: token)).Columns.ShouldHaveSingleItem();

        // Act
        await using var local = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: token);
        var result = await connection.QueryAsync(sql, cancellationToken: token);

        // Assert
        source.Type.ShouldBe(DatabaseType.Array);
        source.ElementType.ShouldBe(DatabaseType.Int32);
        var column = local.Columns.ShouldHaveSingleItem();
        column.Type.ShouldBe(source.Type);
        column.ElementType.ShouldBe(source.ElementType);
        column.MaxLength.ShouldBe(source.MaxLength);
        result.Columns.ShouldHaveSingleItem().ShouldBe(source with { Name = column.Name });
        result.Count.ShouldBe(count);
        int i = 0;
        await foreach (var row in local.GetRowsAsync(token))
        {
            if (row.GetValue(0) is { } expected)
            {
                result[i][0].ShouldBeOfType<int?[]>().ShouldBe(expected.ShouldBeOfType<int?[]>());
            }
            else { result[i][0].ShouldBeNull(); }
            i++;
        }
        i.ShouldBe(count);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Client] - Array projections retain the declared element length over TCP")]
    [InlineData("SELECT MIN(v) FROM t")]
    [InlineData("SELECT MAX(v) OVER () FROM t")]
    [InlineData("SELECT LAG(v, 0) OVER () FROM t")]
    public async Task QueryAsync_ArrayProjection_ShouldRetainElementLength(string sql)
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: true);
        var token = SqlClientTestHarness.Timeout();
        harness.Engine.TryGetDatabase(SqlClientTestHarness.DatabaseName, out var database).ShouldBeTrue();
        await using var session = await database!.CreateSessionAsync(token);
        await using var connection = await harness.Client.ConnectAsync(token);
        await connection.ExecuteAsync("CREATE TABLE t(v VARCHAR(8)[])", cancellationToken: token);
        await connection.ExecuteAsync("INSERT INTO t VALUES (ARRAY['a',NULL])", cancellationToken: token);
        var source = await connection.QueryAsync("SELECT v FROM t", cancellationToken: token);

        // Act
        await using var local = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: token);
        var result = await connection.QueryAsync(sql, cancellationToken: token);

        // Assert
        var column = source.Columns.ShouldHaveSingleItem();
        column.ElementType.ShouldBe(DatabaseType.String);
        column.MaxLength.ShouldBe(8);
        var localColumn = local.Columns.ShouldHaveSingleItem();
        localColumn.MaxLength.ShouldBe(column.MaxLength);
        result.Columns.ShouldHaveSingleItem().ShouldBe(column with { Name = localColumn.Name });
        var value = result.ShouldHaveSingleItem()[0].ShouldBeOfType<string?[]>();
        value.ShouldBe(new string?[] { "a", null });
        var localValues = new List<string?[]>();
        await foreach (var row in local.GetRowsAsync(token)) { localValues.Add(row.GetValue(0).ShouldBeOfType<string?[]>()); }
        localValues.ShouldHaveSingleItem().ShouldBe(value);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Client] - Invalid array arguments preserve the TCP session")]
    [InlineData("SELECT ARRAY_AGG(v) FROM t", "CS02096")]
    [InlineData("SELECT ARRAY_AGG(v) OVER () FROM t", "CS02096")]
    [InlineData("SELECT LAG(v, 1, ARRAY[TRUE]) OVER () FROM t", "CS02069")]
    public async Task QueryAsync_InvalidArrayArguments_ShouldRefuseAndKeepConnection(string sql, string code)
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: true);
        var token = SqlClientTestHarness.Timeout();
        harness.Engine.TryGetDatabase(SqlClientTestHarness.DatabaseName, out var database).ShouldBeTrue();
        await using var session = await database!.CreateSessionAsync(token);
        await using var connection = await harness.Client.ConnectAsync(token);
        await session.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY, v INT[])", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO t VALUES (1, ARRAY[1])", cancellationToken: token);

        // Act
        var failure = await Should.ThrowAsync<SqlClientException>(async () => await connection.QueryAsync(sql, cancellationToken: token));
        var local = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync(sql, cancellationToken: token).AsTask());
        var after = await connection.QueryAsync("SELECT v FROM t", cancellationToken: token);

        // Assert
        local.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        failure.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        failure.ConnectionUsable.ShouldBeTrue();
        after.ShouldHaveSingleItem()[0].ShouldBeOfType<int?[]>().ShouldBe(new int?[] { 1 });
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Client] - Array predicates and slices use the array parameter cell")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_ArrayParameter_ShouldCompareAndSlice(bool tcp)
    {
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        var token = SqlClientTestHarness.Timeout();
        await using var connection = await harness.Client.ConnectAsync(token);
        const string sql = "SELECT 2 = ANY (@p), @p @> ARRAY[2,2], (@p)[2:3], JSONB '{\"a\":1}' ?& @keys";
        var cases = new (int?[] Array, bool? Any, bool Contains, int?[] Slice)[]
        {
            ([1, null, 2, 2], true, true, [null, 2]),
            ([1, null, 3], null, false, [null, 3]),
            ([], false, false, []),
        };

        foreach (var (array, any, contains, slice) in cases)
        {
            var rows = await connection.QueryAsync(sql, new Dictionary<string, object?>
            {
                ["p"] = array,
                ["keys"] = new string?[] { "a", null },
            }, token);

            var row = rows.ShouldHaveSingleItem();
            row[0].ShouldBe(any);
            row[1].ShouldBe(contains);
            rows.Columns[2].Type.ShouldBe(DatabaseType.Array);
            rows.Columns[2].ElementType.ShouldBe(DatabaseType.Int32);
            row[2].ShouldBeOfType<int?[]>().ShouldBe(slice);
            row[3].ShouldBe(true);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Client] - Array views and SQL functions preserve the element type over both transports")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_ArrayViewAndFunction_ShouldRetainMetadata(bool tcp)
    {
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        var token = SqlClientTestHarness.Timeout(30);
        await using var connection = await harness.Client.ConnectAsync(token);
        await connection.ExecuteAsync("CREATE VIEW entries AS SELECT ARRAY[3,NULL,5] AS a", cancellationToken: token);
        await connection.ExecuteAsync("CREATE FUNCTION add_item(a INT[]) RETURNS INT[] IMMUTABLE RETURN array_append(a,7)", cancellationToken: token);

        var result = await connection.QueryAsync("SELECT a, add_item(a), add_item(@p) FROM entries",
            new Dictionary<string, object?> { ["p"] = new int?[] { null, 9 } }, token);

        foreach (var column in result.Columns)
        {
            column.Type.ShouldBe(DatabaseType.Array);
            column.ElementType.ShouldBe(DatabaseType.Int32);
        }
        var row = result.ShouldHaveSingleItem();
        row[0].ShouldBeOfType<int?[]>().ShouldBe(new int?[] { 3, null, 5 });
        row[1].ShouldBeOfType<int?[]>().ShouldBe(new int?[] { 3, null, 5, 7 });
        row[2].ShouldBeOfType<int?[]>().ShouldBe(new int?[] { null, 9, 7 });
    }
}
