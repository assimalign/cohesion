using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

internal sealed class SqlByteSortCase : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "byte-sort-" + Guid.NewGuid().ToString("N"));
    private readonly SqlDatabaseEngineBuilder _builder;
    private SqlDatabaseEngine _engine = null!;
    internal SqlDatabaseSession Session { get; private set; } = null!;
    internal SqlCatalog Catalog => Session.Database.Catalog;
    internal SqlStatementMetrics Metrics => Session.LastStatementMetrics!;
    internal List<string> Paths { get; } = [];

    internal SqlByteSortCase(bool files, long grant, List<int>? calls = null, long? quota = 64L << 20)
    {
        var builder = SqlDatabaseEngine.CreateBuilder("byte-sort");
        var options = builder.Options;
        options.StatementMemoryBudget = grant;
        if (files)
        {
            options.TempDirectory = _root;
            if (quota is long bytes) { options.StatementTempSpaceQuota = bytes; }
        }
        if (calls is not null)
        {
            builder.Functions.Add(SqlScalarFunction.Create("stamp", (int id) =>
            {
                calls.Add(id);
                return id;
            }, SqlFunctionVolatility.Volatile));
        }
        _builder = builder;
    }

    internal async Task StartAsync()
    {
        _engine = await _builder.BuildAsync();
        SqlExecutionBudget.UseDefaultParseLimit(_engine);
        var db = await _engine.CreateDatabaseAsync("db");
        Session = await db.CreateSessionAsync();
        Catalog.ObserveSortForTest = Paths.Add;
    }

    internal async Task SeedAsync(int count)
    {
        await StartAsync();
        await Session.ExecuteAsync("CREATE TABLE t(id INT,k INT,n NUMERIC(12,2),v TEXT)");
        for (int start = 0; start < count; start += 64)
        {
            await Session.ExecuteAsync("INSERT INTO t SELECT i,CASE WHEN i%7=0 THEN NULL ELSE i%11 END," +
                "CAST((i*71)%37-19 AS NUMERIC(12,2))/4,CASE i%9 WHEN 0 THEN NULL WHEN 1 THEN '' " +
                "WHEN 2 THEN 'É' WHEN 3 THEN 'e' WHEN 4 THEN '𐐀' WHEN 5 THEN '𐐨' ELSE " +
                "RPAD('a',60,'a') || CAST(i%29 AS TEXT) END " +
                $"FROM generate_series({start},{Math.Min(start + 63, count - 1)}) g(i)");
        }
    }

    internal async Task<Result> RunAsync(string sql, bool force = false, CancellationToken token = default)
    {
        Catalog.ForceValueSortForTest = force;
        Paths.Clear();
        try
        {
            var values = new List<object?[]>();
            await using var result = (DatabaseResultSet)await Session.ExecuteAsync(sql, cancellationToken: token);
            await foreach (var row in result.GetRowsAsync(token))
            { values.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray()); }
            return new(values, null, SqlSortSpillMetrics.For(Metrics)?.PhysicalBytes ?? 0);
        }
        catch (DatabaseException error) { return new([], error.Diagnostics[0].Code, 0); }
        finally
        {
            Metrics.HashMemoryBytes.ShouldBe(0, sql);
            Metrics.PlainSelectMemoryBytes.ShouldBe(0, sql);
            AssertClean();
        }
    }

    internal void AssertClean()
    {
        if (_engine.TempSpace is { } space && Directory.Exists(space.DirectoryPath))
        { Directory.GetFiles(space.DirectoryPath, "*.ctmp").ShouldBeEmpty(); }
    }

    internal sealed record Result(List<object?[]> Rows, string? Code, long Written)
    {
        internal void Matches(Result expected, string sql)
        {
            Code.ShouldBe(expected.Code, sql);
            Rows.Count.ShouldBe(expected.Rows.Count, sql);
            for (int i = 0; i < Rows.Count; i++) { Rows[i].ShouldBe(expected.Rows[i], sql); }
        }
    }

    internal static SqlBoundOrdering Key(DatabaseType type, bool descending = false, bool first = true,
        Collation? collation = null, int slot = 0)
        => new(new SqlBoundSlot(slot), descending, first, new SqlBoundCollation(collation ?? Collation.Binary), type, slot);

    internal static IEnumerable<(DatabaseType Type, object?[] Values)> Values()
    {
        var stamp = DateTimeOffset.UnixEpoch;
        var label = SqlEnumDefinition.Create("colour", ["red", "green", "blue"]);
        string common = new string('Ü', 57) + "\0𐐀";
        string ascii = new('z', 17);
        yield return (DatabaseType.Int8, [null, sbyte.MinValue, (sbyte)0, (sbyte)1, sbyte.MaxValue]);
        yield return (DatabaseType.Int16, [null, short.MinValue, (short)0, short.MaxValue]);
        yield return (DatabaseType.Int32, [null, int.MinValue, -2, 0, 1, int.MaxValue]);
        yield return (DatabaseType.Int64, [null, long.MinValue, -2L, 0L, 1L, long.MaxValue]);
        yield return (DatabaseType.Float32, [null, -0f, 0f, -1f, float.NegativeInfinity, float.NaN, float.PositiveInfinity]);
        yield return (DatabaseType.Float64, [null, -0d, 0d, -1d, double.Epsilon, double.PositiveInfinity,
            double.NegativeInfinity, double.NaN, BitConverter.Int64BitsToDouble(0x7ff0000000000001)]);
        yield return (DatabaseType.Decimal, [null, decimal.MinValue, decimal.MaxValue, -1.01m, -1m, -0.10m, -0m, 0m, 1.0m, 1.000m, 1.01m]);
        yield return (DatabaseType.Boolean, [null, true, false]);
        yield return (DatabaseType.String, [null, "", "a", "A", "á", "à", "e\u0301", "é", "\0", common, common + "ß", common + "Ø",
            ascii, ascii + "\0\0b"]);
        yield return (DatabaseType.String, [null, label.Find("red"), label.Find("green"), label.Find("blue")]);
        yield return (DatabaseType.Character, [null, new SqlCharacter(" "), new SqlCharacter("A "), new SqlCharacter("A"), new SqlCharacter("a")]);
        yield return (DatabaseType.Binary, [null, new byte[] { 0, 0 }, new byte[] { 1 }, Array.Empty<byte>(), new byte[60]]);
        yield return (DatabaseType.Json, [null, "{}", "true", "[1]", "0"]);
        yield return (DatabaseType.JsonBinary, [null, SqlJsonbValue.Normalize("1"), SqlJsonbValue.Normalize("1.00"), SqlJsonbValue.Normalize("[1]")]);
        yield return (DatabaseType.Guid, [null, Guid.Empty, Guid.Parse("7fffffff-0000-0031-1034-004455667788"), Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff")]);
        yield return (DatabaseType.Date, [null, DateOnly.MaxValue, DateOnly.MinValue]);
        yield return (DatabaseType.Time, [null, TimeOnly.MaxValue, TimeOnly.MinValue]);
        yield return (DatabaseType.DateTime, [null, DateTime.MaxValue, DateTime.UnixEpoch, DateTime.MinValue]);
        yield return (DatabaseType.DateTimeOffset, [null, stamp, stamp.ToOffset(TimeSpan.FromMinutes(45)), stamp.AddTicks(-1)]);
        yield return (DatabaseType.TimeSpan, [null, TimeSpan.MinValue, TimeSpan.Zero, TimeSpan.MaxValue]);
        yield return (DatabaseType.Array, [null, SqlArray.FromParameter(Array.Empty<double>()),
            SqlArray.FromParameter(new[] { -0d }), SqlArray.FromParameter(new[] { 0d, double.NaN }),
            SqlArray.FromParameter(new[] { 0d, double.PositiveInfinity }),
            SqlArray.Create(new DatabaseTypeInfo(DatabaseType.Float64), new object?[] { 0d, null })]);
        yield return (DatabaseType.Array, [null, SqlArray.FromParameter(new[] { common }), SqlArray.FromParameter(new[] { common, "" }),
            SqlArray.FromParameter(new[] { common, "a" }), SqlArray.FromParameter(new[] { common, "Á" })]);
    }

    public async ValueTask DisposeAsync()
    {
        if (Session is not null) { await Session.DisposeAsync(); }
        if (_engine is not null) { await _engine.DisposeAsync(); }
        if (Directory.Exists(_root)) { Directory.Delete(_root, true); }
    }
}
