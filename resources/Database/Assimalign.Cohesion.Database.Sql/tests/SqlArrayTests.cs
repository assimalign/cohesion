using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Client.Tests;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlArrayTests
{
    private static string Fixture(string name, [CallerFilePath] string file = "")
        => Path.Combine(Path.GetDirectoryName(file)!, "TestObjects", name);

    private static string Unhex(string value) => Encoding.UTF8.GetString(Convert.FromHexString(value));

    [Fact(DisplayName = "Cohesion Test [Sql] - A format 43 heap and index survive refusal unchanged")]
    public async Task Open_PreviousArrayFormat_ShouldRefuseWithoutMutation()
    {
        string root = Path.Combine(Path.GetTempPath(), "arrays-" + Guid.NewGuid().ToString("N"));
        try
        {
            ZipFile.ExtractToDirectory(Fixture("ArrayFormat43.zip"), root);
            var snapshot = FormatProbeCrash.Snapshot(root);
            await using var engine = SqlDatabaseEngine.Create("refuse", new() { RootPath = root });
            var error = await Should.ThrowAsync<DatabaseException>(async () => await engine.OpenDatabaseAsync("format-db"));
            error.Diagnostics.ShouldContain(item => item.Code == "CS06041");
            error.Message.ShouldContain("uses data-storage format 43, but this engine supports only format 46");
            FormatProbeCrash.AssertUnchanged(root, snapshot);
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Array input and output agree with PostgreSQL 16")]
    public async Task Cast_ArrayText_ShouldMatchPostgres()
    {
        await using var engine = SqlDatabaseEngine.Create("array-text", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        int count = 0;
        foreach (string line in File.ReadLines(Fixture("SqlArrays.txt")))
        {
            if (!line.StartsWith("text|", StringComparison.Ordinal)) { continue; }
            string[] parts = line.Split('|');
            string sql = $"SELECT @s::{parts[1]}[]::text";
            var parameters = new Dictionary<string, object?> { ["s"] = Unhex(parts[2]) };
            bool refuse = parts[3] == "excluded" || parts[4].Length == 5;
            count++;
            try
            {
                await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, parameters);
                var rows = new List<string?>();
                await foreach (var row in result.GetRowsAsync()) { rows.Add(row.GetString(0)); }
                refuse.ShouldBeFalse(line);
                rows.ShouldHaveSingleItem().ShouldBe(Unhex(parts[4]), line);
                // PostgreSQL has no signed eight-bit integer. All the smallint
                // samples also fit that SQL extension.
                if (parts[1] == "smallint")
                {
                    (await RowsAsync(session, $"SELECT '{Unhex(parts[2])}'::TINYINT[]::TEXT")).Single()[0]
                        .ShouldBe(Unhex(parts[4]), line);
                }
            }
            catch (DatabaseException failure)
            {
                refuse.ShouldBeTrue(line + " " + failure.Message);
                failure.Diagnostics.ShouldContain(d => !string.IsNullOrEmpty(d.Code));
            }
        }
        count.ShouldBe(379);
        using var output = new MemoryStream();
        await session.CopyToAsync("""COPY (SELECT ARRAY['a,b','"','a\b',NULL,'NULL','']::text[]) TO STDOUT""", output);
        string expected = File.ReadLines(Fixture("SqlArrays.txt")).Last() + "\n";
        Encoding.UTF8.GetString(output.ToArray()).ShouldBe(expected);
        await ExecuteAsync(session, "CREATE TABLE copy_arrays(items TEXT[])");
        await ExecuteAsync(session, """INSERT INTO copy_arrays VALUES (ARRAY['a,b','"','a\b',NULL,'NULL',''])""");
        using var tableOutput = new MemoryStream();
        await session.CopyToAsync("COPY copy_arrays TO STDOUT", tableOutput);
        Encoding.UTF8.GetString(tableOutput.ToArray()).ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - PostgreSQL array pairs share equality, order, distinct and group results")]
    public async Task Compare_ArrayPairs_ShouldMatchPostgres()
    {
        await using var engine = SqlDatabaseEngine.Create("array-pairs", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        int count = 0;
        foreach (string line in File.ReadLines(Fixture("SqlArrays.txt")))
        {
            if (!line.StartsWith("pair|", StringComparison.Ordinal)) { continue; }
            string[] parts = line.Split('|');
            string suffix = $"::{parts[1]}[]" + (parts[4] == "binary" ? "" : " COLLATE case_insensitive");
            string left = $"'{Unhex(parts[2])}'{suffix}", right = $"'{Unhex(parts[3])}'{suffix}";
            var values = (await RowsAsync(session, $"SELECT {left}={right},{left}<{right},{left}<>{right},{left} IS NOT DISTINCT FROM {right}")).Single();
            values.ShouldBe(new object?[] { parts[5] == "t", parts[6] == "t", parts[5] == "f", parts[5] == "t" }, line);
            string source = $" FROM (VALUES (1,{left}),(2,{right})) AS pairs(id,x)";
            var ordered = await RowsAsync(session, "SELECT id" + source + " ORDER BY x,id");
            string.Join(",", ordered.Select(row => row[0])).ShouldBe(parts[7], line);
            var distinct = await RowsAsync(session, "SELECT DISTINCT x" + source);
            distinct.Count.ToString(CultureInfo.InvariantCulture).ShouldBe(parts[8], line);
            var grouped = await RowsAsync(session, "SELECT x,COUNT(*)" + source + " GROUP BY x ORDER BY x");
            string.Join(",", grouped.Select(row => row[1])).ShouldBe(parts[9], line);
            count++;
        }
        count.ShouldBe(332);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Array constructors infer a common type and preserve nulls")]
    public async Task Select_ArrayConstructor_ShouldReturnNullableElements()
    {
        await using var engine = SqlDatabaseEngine.Create("arrays", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(
            "SELECT ARRAY[1,NULL,3], ARRAY[1,2::BIGINT], ARRAY[]::INT[], NULL::INT[], ARRAY['x',NULL], ARRAY[1,2.5]");
        result.Columns.Select(c => c.Type).ShouldAllBe(t => t == DatabaseType.Array);
        result.Columns.Select(c => c.ElementType).ShouldBe(new DatabaseType?[] { DatabaseType.Int32, DatabaseType.Int64,
            DatabaseType.Int32, DatabaseType.Int32, DatabaseType.String, DatabaseType.Decimal });
        await foreach (var row in result.GetRowsAsync())
        {
            row.GetValue(0).ShouldBeOfType<int?[]>().ShouldBe(new int?[] { 1, null, 3 });
            row.GetValue(1).ShouldBeOfType<long?[]>().ShouldBe(new long?[] { 1, 2 });
            row.GetValue(2).ShouldBeOfType<int?[]>().ShouldBeEmpty();
            row.GetValue(3).ShouldBeNull();
            row.GetValue(4).ShouldBeOfType<string[]>().ShouldBe(new string?[] { "x", null });
            row.GetValue(5).ShouldBeOfType<decimal?[]>().ShouldBe(new decimal?[] { 1, 2.5m });
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Array index seeks, ranges, unique keys, joins and set operations agree")]
    public async Task Index_ArrayColumns_ShouldMatchScan()
    {
        await using var engine = SqlDatabaseEngine.Create("arrays", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE t(id INT, v INT[2])");
        await ExecuteAsync(session, "INSERT INTO t VALUES (1,'{1,NULL}'),(2,'{1,2}'),(3,'{}'),(4,'{1}'),(5,'{NULL}'),(6,'{2}'),(7,NULL)");
        async Task<int[]> Ids(string sql) => (await RowsAsync(session, sql)).Select(r => (int)r[0]!).ToArray();
        const string order = "SELECT id FROM t ORDER BY v NULLS LAST";
        var expected = await Ids(order);
        expected.ShouldBe(new[] { 3, 4, 2, 1, 6, 5, 7 });
        await ExecuteAsync(session, "CREATE INDEX ix_v ON t(v)");
        (await Ids(order)).ShouldBe(expected);
        (await Ids("SELECT id FROM t ORDER BY v NULLS FIRST")).ShouldBe(new[] { 7, 3, 4, 2, 1, 6, 5 });
        session.LastStatementMetrics!.AccessPath.ShouldBe("ordered:ix_v:forward");
        (await Ids("SELECT id FROM t WHERE v=ARRAY[1,NULL]")).ShouldBe(new[] { 1 });
        session.LastStatementMetrics!.AccessPath.ShouldBe("seek:ix_v");
        (await Ids("SELECT id FROM t WHERE v>ARRAY[1] AND v<=ARRAY[2] ORDER BY v")).ShouldBe(new[] { 2, 1, 6 });
        session.LastStatementMetrics!.AccessPath.ShouldContain("ix_v");
        (await Ids("SELECT id FROM t WHERE v>ARRAY[1] AND v<=ARRAY[2] ORDER BY id")).ShouldBe(new[] { 1, 2, 6 });
        session.LastStatementMetrics!.AccessPath.ShouldBe("seek:ix_v");
        await ExecuteAsync(session, "CREATE UNIQUE INDEX uq ON t(v)");
        await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, "INSERT INTO t VALUES(8,ARRAY[1,NULL])"));
        await ExecuteAsync(session, "CREATE TABLE u(v TEXT ARRAY COLLATE case_insensitive PRIMARY KEY)");
        await ExecuteAsync(session, "INSERT INTO u VALUES ('{Ann,NULL}')");
        await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, "INSERT INTO u VALUES ('{ANN,NULL}')"));
        (await RowsAsync(session, "SELECT v FROM u WHERE v=ARRAY['ann',NULL]")).Count.ShouldBe(1);
        (await RowsAsync(session, "SELECT v FROM (SELECT v FROM u) d WHERE v = '{ann,NULL}'")).Count.ShouldBe(1);
        await ExecuteAsync(session, "CREATE TABLE h(v INT[])");
        await ExecuteAsync(session, "INSERT INTO h SELECT v FROM t");
        const string join = "SELECT a.v FROM h a JOIN h b ON a.v=b.v";
        (await RowsAsync(session, "EXPLAIN " + join)).ShouldContain(r => Equals(r[2], "HashJoin"));
        (await RowsAsync(session, join)).Count.ShouldBe(6);
        var comparisons = (await RowsAsync(session, "SELECT ARRAY[1] <= ARRAY[1,NULL], ARRAY[2] >= ARRAY[1], " +
            "ARRAY[NULL] IS DISTINCT FROM ARRAY['a'], NULL::INT[] IS DISTINCT FROM ARRAY[]::INT[], " +
            "ARRAY[1] IS NOT DISTINCT FROM NULL::INT[], ARRAY[NULL] = ARRAY[NULL]")).Single();
        comparisons.ShouldBe(new object?[] { true, true, true, true, false, true });
        (await RowsAsync(session, "SELECT ARRAY[1,NULL] UNION SELECT ARRAY[1,NULL]")).Count.ShouldBe(1);
        (await RowsAsync(session, "SELECT x FROM (SELECT ARRAY[1] AS x) t")).Single()[0].ShouldBeOfType<int?[]>();
        foreach (var (op, count) in new[] { ("UNION", 7), ("INTERSECT", 7), ("EXCEPT", 0) })
        {
            (await RowsAsync(session, $"SELECT v FROM h {op} SELECT v FROM t")).Count.ShouldBe(count);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Generated array index bytes agree with SQL comparison and hashing")]
    public void AppendKeyValue_GeneratedArrays_ShouldPreserveOrder()
    {
        var random = new Random(197263);
        var text = new[] { "a", "A", "b", "Á", "a\0", "あ", "", "a ", "c" };
        var writer = new DatabaseKeyWriter();
        var cases = new[] { DatabaseType.Int32, DatabaseType.String, DatabaseType.Character, DatabaseType.Float64, DatabaseType.Decimal };
        var collations = new[] { Collation.Binary, Collation.CaseInsensitive, Collation.CaseAccentInsensitive };
        for (int i = 0; i < 12000; i++)
        {
            var element = new DatabaseTypeInfo(cases[i % cases.Length]);
            var collation = collations[i % 3];
            object? Next() => random.Next(4) == 0 ? null : element.Type switch
            {
                DatabaseType.Int32 => random.Next(-4, 5),
                DatabaseType.Float64 => random.Next(6) switch
                {
                    0 => double.NaN, 1 => double.NegativeInfinity, 2 => -0d, 3 => double.PositiveInfinity,
                    _ => random.Next(-2, 3) * 0.5,
                },
                DatabaseType.Decimal => random.Next(-2, 3) * 0.111m,
                _ => text[random.Next(text.Length)],
            };
            object?[] left = Enumerable.Range(0, random.Next(8)).Select(_ => Next()).ToArray();
            object?[] right = [.. left.Take(random.Next(left.Length + 1)), .. Enumerable.Range(0, random.Next(5)).Select(_ => Next())];
            var a = SqlArray.Create(element, left);
            var b = SqlArray.Create(element, right);
            byte[] Key(SqlArray array)
            {
                writer.Reset();
                SqlRowCodec.AppendKeyValue(writer, DatabaseType.Array, array, collation);
                return writer.ToArray();
            }
            int comparison = Math.Sign(SqlValueComparer.Compare(a, b, collation));
            Math.Sign(Key(a).AsSpan().SequenceCompareTo(Key(b))).ShouldBe(comparison);
            if (comparison == 0) { a.Hash(collation).ShouldBe(b.Hash(collation)); }
        }
    }
    private static readonly (string Sql, DatabaseType Element, Array Value)[] _columns =
    [
        ("BOOLEAN", DatabaseType.Boolean, new bool?[] { true, null, false }),
        ("TINYINT", DatabaseType.Int8, new sbyte?[] { 5, null, -2 }),
        ("SMALLINT", DatabaseType.Int16, new short?[] { 3, null, -4 }),
        ("INT", DatabaseType.Int32, new int?[] { 1, null, 2 }),
        ("BIGINT", DatabaseType.Int64, new long?[] { 6000000000, null }),
        ("REAL", DatabaseType.Float32, new float?[] { 1.5f, null }),
        ("DOUBLE PRECISION", DatabaseType.Float64, new double?[] { -1.125, null }),
        ("NUMERIC(8,2)", DatabaseType.Decimal, new decimal?[] { 1.25m, null }),
        ("VARCHAR(4)", DatabaseType.String, new string?[] { "a,b", null, "", "NULL" }),
        ("VARBINARY(8)", DatabaseType.Binary, new byte[]?[] { [1, 0, 255], null, [] }),
        ("DATE", DatabaseType.Date, new DateOnly?[] { new(2025, 7, 4), null }),
        ("TIME", DatabaseType.Time, new TimeOnly?[] { null, new(14, 15, 16) }),
        ("TIMESTAMP", DatabaseType.DateTime, new DateTime?[] { new(2025, 7, 4, 2, 3, 4), null }),
        ("TIMESTAMPTZ", DatabaseType.DateTimeOffset, new DateTimeOffset?[] { new(2025, 7, 4, 2, 3, 4, TimeSpan.Zero), null }),
        ("INTERVAL", DatabaseType.TimeSpan, new TimeSpan?[] { TimeSpan.FromHours(-5), null }),
        ("UUID", DatabaseType.Guid, new Guid?[] { new("29809e98-2462-41bd-a6ad-86a602c55c27"), null }),
        ("JSON", DatabaseType.Json, new string?[] { "[1]", null, "null" }),
        ("JSONB", DatabaseType.JsonBinary, new byte[]?[] { "true"u8.ToArray(), null, "{}"u8.ToArray() }),
        ("CHAR(3)", DatabaseType.Character, new string?[] { "abc", null, "d  " }),
    ];

    private static string CreateSql => "CREATE TABLE data_arrays(id INT PRIMARY KEY," +
        string.Join(",", _columns.Select((column, i) => $"v{i} {column.Sql} ARRAY[1]" +
            (column.Element == DatabaseType.Character ? " COLLATE case_insensitive" : ""))) + ")";
    private static string InsertSql => "INSERT INTO data_arrays VALUES (1," +
        string.Join(",", _columns.Select((_, i) => $"@p{i}")) + "),(2," +
        string.Join(",", _columns.Select((_, i) => $"@empty{i}")) + "),(3," +
        string.Join(",", _columns.Select(_ => "@absent")) + ")";

    private static Dictionary<string, object?> Parameters
    {
        get
        {
            var result = new Dictionary<string, object?> { ["absent"] = null };
            for (int i = 0; i < _columns.Length; i++)
            {
                result[$"p{i}"] = _columns[i].Value;
                result[$"empty{i}"] = _columns[i].Value switch
                {
                    bool?[] => Array.Empty<bool?>(),
                    sbyte?[] => Array.Empty<sbyte?>(),
                    short?[] => Array.Empty<short?>(),
                    int?[] => Array.Empty<int?>(),
                    long?[] => Array.Empty<long?>(),
                    float?[] => Array.Empty<float?>(),
                    double?[] => Array.Empty<double?>(),
                    decimal?[] => Array.Empty<decimal?>(),
                    string[] => Array.Empty<string?>(),
                    byte[][] => Array.Empty<byte[]?>(),
                    DateOnly?[] => Array.Empty<DateOnly?>(),
                    TimeOnly?[] => Array.Empty<TimeOnly?>(),
                    DateTime?[] => Array.Empty<DateTime?>(),
                    DateTimeOffset?[] => Array.Empty<DateTimeOffset?>(),
                    TimeSpan?[] => Array.Empty<TimeSpan?>(),
                    Guid?[] => Array.Empty<Guid?>(),
                    _ => throw new InvalidOperationException(),
                };
            }
            return result;
        }
    }

    private static void CheckCell(object? actual, int row, int i)
    {
        var expected = _columns[i].Value;
        if (row == 3) { actual.ShouldBeNull(); return; }
        actual!.GetType().ShouldBe(expected.GetType(), _columns[i].Sql);
        if (row == 2) { ((Array)actual).Length.ShouldBe(0); return; }
        DatabaseValueCodec.EncodeComponent(actual).ShouldBe(DatabaseValueCodec.EncodeComponent(expected), _columns[i].Sql);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Stored array columns preserve values and element descriptors across reopen")]
    public async Task Open_ArrayColumns_ShouldPreserveElements()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("array-write", new() { StorageStrategy = storage }))
        {
            var database = await engine.CreateDatabaseAsync("db");
            await using var session = await database.CreateSessionAsync();
            await ExecuteAsync(session, CreateSql);
            await session.ExecuteAsync(InsertSql, Parameters);
        }
        await using var reopened = SqlDatabaseEngine.Create("array-read", new() { StorageStrategy = storage.CaptureDurableImages() });
        var db = await reopened.OpenDatabaseAsync("db");
        db.Catalog.TryGetTable("dbo", "data_arrays", out var table).ShouldBeTrue();
        await using var reader = await db.CreateSessionAsync();
        await using var result = (DatabaseResultSet)await reader.ExecuteAsync("SELECT * FROM data_arrays ORDER BY id");
        for (int i = 0; i < _columns.Length; i++)
        {
            var column = table!.Columns[i + 1];
            column.Type.Type.ShouldBe(DatabaseType.Array);
            column.Type.ElementType!.Type.ShouldBe(_columns[i].Element);
            result.Columns[i + 1].ElementType.ShouldBe(_columns[i].Element);
            if (column.Type.ElementType.Type == DatabaseType.Decimal)
            {
                column.Type.ElementType.Precision.ShouldBe(8);
                column.Type.ElementType.Scale.ShouldBe(2);
            }
            if (column.Type.ElementType.Type == DatabaseType.Character)
            {
                column.Type.ElementType.MaxLength.ShouldBe(3);
                column.Collation.ShouldBe(Collation.CaseInsensitive);
            }
        }
        int count = 0;
        await foreach (var row in result.GetRowsAsync())
        {
            count++;
            for (int i = 0; i < _columns.Length; i++) { CheckCell(row.GetValue(i + 1), count, i); }
        }
        count.ShouldBe(3);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Array parameters and typed result cells cross both transports")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Query_ArrayColumns_ShouldPreserveElements(bool tcp)
    {
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        var token = SqlClientTestHarness.Timeout(60);
        await using var connection = await harness.Client.ConnectAsync(token);
        await connection.ExecuteAsync(CreateSql, cancellationToken: token);
        await connection.ExecuteAsync(InsertSql, Parameters, token);
        var result = await connection.QueryAsync("SELECT * FROM data_arrays ORDER BY id", cancellationToken: token);
        result.Count.ShouldBe(3);
        for (int i = 0; i < _columns.Length; i++)
        {
            result.Columns[i + 1].Type.ShouldBe(DatabaseType.Array);
            result.Columns[i + 1].ElementType.ShouldBe(_columns[i].Element);
            for (int j = 0; j < 3; j++) { CheckCell(result[j][i + 1], j + 1, i); }
        }
        result.Columns[9].MaxLength.ShouldBe(4);
        result[0].GetFieldValue<int?[]>(4).ShouldBeSameAs(result[0].GetValue(4));
        var echo = await connection.QueryAsync("SELECT @a", new Dictionary<string, object?> { ["a"] = new[] { 3, 4 } }, token);
        echo[0].GetFieldValue<int?[]>(0).ShouldBe(new int?[] { 3, 4 });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Temporary arrays retain logical element tags and nulls")]
    public void TemporaryRow_ArrayColumns_ShouldMatchDurableTypes()
    {
        foreach (var (sql, element, input) in _columns)
        {
            var array = SqlArray.Create(new DatabaseTypeInfo(element), input);
            SqlTempRowCodec.TryEncode([array, null, 42], out byte[] bytes).ShouldBeTrue(sql);
            SqlTempRowCodec.TryDecode(bytes, out var row).ShouldBeTrue(sql);
            var copy = row[0].ShouldBeOfType<SqlArray>();
            copy.Element.Type.ShouldBe(element);
            copy.Compare(array, Collation.Binary).ShouldBe(0, sql);
            copy.Hash(Collation.Binary).ShouldBe(array.Hash(Collation.Binary), sql);
            row[1].ShouldBeNull();
            row[2].ShouldBe(42);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Array count, row size and constructor memory are bounded")]
    public async Task Execute_ArrayLimits_ShouldFailWithCodes()
    {
        await using var engine = SqlDatabaseEngine.Create("array-limits", new() { StatementMemoryBudget = 65536 });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE bounded(v INT[])");
        var overflow = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync("SELECT @v", new Dictionary<string, object?> { ["v"] = new int?[65536] }));
        overflow.Diagnostics.ShouldContain(d => d.Code == "CK02007");
        var row = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync("INSERT INTO bounded VALUES(@v)", new Dictionary<string, object?> { ["v"] = new int[2020] }));
        row.Diagnostics.ShouldContain(d => d.Code == "CS05042");
        await ExecuteAsync(session, "CREATE TABLE texts(v TEXT)");
        await session.ExecuteAsync("INSERT INTO texts VALUES(@v)", new Dictionary<string, object?> { ["v"] = new string('a', 4096) });
        var retained = await Should.ThrowAsync<DatabaseException>(async () =>
            await RowsAsync(session, "SELECT ARRAY[" + string.Join(",", Enumerable.Repeat("v", 32)) + "] FROM texts"));
        retained.Diagnostics.ShouldContain(d => d.Code == "CS05067");
        var memory = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync("SELECT ARRAY[" + string.Join(",", Enumerable.Repeat("@v", 32)) + "]",
                new Dictionary<string, object?> { ["v"] = new string('a', 4096) }));
        memory.Diagnostics.ShouldContain(d => d.Code == "CS05067");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Invalid array values report CS02096")]
    [InlineData("SELECT ARRAY[]")]
    [InlineData("SELECT ARRAY[ARRAY[1]]")]
    [InlineData("SELECT '{'::INT[]")]
    public async Task Execute_InvalidArrayValue_ShouldReportArrayDiagnostic(string sql)
    {
        await using var engine = SqlDatabaseEngine.Create("array-diagnostic", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var failure = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, sql));
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02096");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Unsupported array syntax and persisted expressions have coded refusals")]
    public async Task Execute_UnsupportedArrays_ShouldRefuse()
    {
        await using var engine = SqlDatabaseEngine.Create("array-refusal", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE sample(v INT[], n INT)");
        await ExecuteAsync(session, "CREATE DOMAIN rating AS INT CHECK (VALUE > 0)");
        var accepted = new List<string>();
        foreach (string sql in new[]
        {
            "SELECT ARRAY[[1],[2]]", "SELECT ARRAY(SELECT 1)",
            "SELECT v[1] FROM sample", "SELECT v[1:2] FROM sample", "SELECT 1=ANY(ARRAY[1])", "SELECT 1=ALL(ARRAY[1])",
            "SELECT ARRAY[1] || ARRAY[2]", "SELECT ARRAY[1] @> ARRAY[1]", "SELECT ARRAY[1] <@ ARRAY[1]",
            "SELECT ARRAY[1] && ARRAY[1]", "SELECT array_length(ARRAY[1],1)", "SELECT array_agg(n) FROM sample",
            "SELECT * FROM unnest(ARRAY[1])", "SELECT ARRAY[1]::JSON", "SELECT ARRAY[1]::JSONB",
            "SELECT '[1]'::JSON::INT[]", "SELECT '[1]'::JSONB::INT[]", "SELECT '{}'::INT[][]",
            "CREATE TABLE nested(v INT[][])", "CREATE TABLE vectors(v VECTOR[])", "SELECT '{}'::VECTOR[]",
            "CREATE TABLE domains(v rating[])", "SELECT '{}'::rating[]", "CREATE TABLE enums(v mood[])", "SELECT '{}'::mood[]",
            "CREATE TABLE a(v INT[] CHECK(v IS NOT NULL))", "CREATE TABLE b(v INT[] DEFAULT '{}')",
            "CREATE TABLE c(n INT, v INT[] GENERATED ALWAYS AS (ARRAY[n]) STORED)",
            "CREATE VIEW view_array AS SELECT v FROM sample", "CREATE VIEW view_scalar AS SELECT n FROM sample WHERE v IS NULL",
            "CREATE FUNCTION accept_array(x INT[]) RETURNS INT LANGUAGE SQL RETURN 1",
            "CREATE FUNCTION make_array() RETURNS INT[] LANGUAGE SQL RETURN ARRAY[1]",
            "ALTER TABLE sample ALTER COLUMN n TYPE INT[]", "ALTER TABLE sample ALTER COLUMN v TYPE TEXT",
            "SELECT * FROM INFORMATION_SCHEMA.ELEMENT_TYPES",
        })
        {
            try
            {
                var result = await session.ExecuteAsync(sql);
                if (result is DatabaseResultSet rows)
                {
                    await using (rows) { await foreach (var _ in rows.GetRowsAsync()) { } }
                }
                if (!result.Diagnostics.Any(d => !string.IsNullOrEmpty(d.Code))) { accepted.Add(sql); }
            }
            catch (DatabaseException error) { error.Diagnostics.ShouldContain(d => !string.IsNullOrEmpty(d.Code), sql); }
        }
        accepted.ShouldBeEmpty();
    }
}
