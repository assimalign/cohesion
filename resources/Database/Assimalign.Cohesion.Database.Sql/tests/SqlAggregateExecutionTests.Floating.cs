using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Client.Tests;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlAggregateExecutionTests
{
    private const string floatingColumns = "SUM(r) AS sr, SUM(d) AS sd, AVG(r) AS ar, AVG(d) AS ad";
    private const string floatingTable = "CREATE TABLE fp (id INT, g INT, r REAL, d DOUBLE PRECISION)";
    private const string floatingRows = """
        INSERT INTO fp VALUES
            (1,1,16777216,9007199254740992), (2,1,1,1), (3,1,-16777216,-9007199254740992),
            (4,2,16777216,CAST('1.0000000000000002' AS DOUBLE PRECISION)), (5,2,16777218,NULL),
            (6,3,CAST('Infinity' AS REAL),CAST('Infinity' AS DOUBLE PRECISION)),
            (7,3,CAST('-Infinity' AS REAL),CAST('-Infinity' AS DOUBLE PRECISION)),
            (8,4,CAST('NaN' AS REAL),CAST('NaN' AS DOUBLE PRECISION)), (9,5,NULL,NULL)
        """;

    private static readonly DatabaseType[] _floatingTypes =
        [DatabaseType.Float32, DatabaseType.Float64, DatabaseType.Float64, DatabaseType.Float64];

    private static object?[][] FloatingGroups() =>
        [
            [0f, 0d, 1d / 3, 0d],
            [33554432f, 1.0000000000000002d, 16777217d, 1.0000000000000002d],
            [float.NaN, double.NaN, double.NaN, double.NaN],
            [float.NaN, double.NaN, double.NaN, double.NaN],
            [null, null, null, null],
        ];

    [Fact(DisplayName = "Cohesion Test [Sql] - SUM and AVG preserve the input precision and exact numeric result families")]
    public async Task Aggregates_FloatingPrecision_ShouldPreserveValuesAndHeaders()
    {
        await using var engine = CreateEngine();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await using var result = (await ExecuteAsync(session, """
            SELECT SUM(CAST(16777216 AS REAL)), SUM(CAST('1.2345678901234567' AS DOUBLE PRECISION)),
                   AVG(CAST(16777216 AS REAL)), AVG(CAST('1.2345678901234567' AS DOUBLE PRECISION)),
                   SUM(CAST(1 AS INT)), AVG(CAST(1 AS INT)), SUM(CAST(2 AS BIGINT)), AVG(CAST(2 AS BIGINT)),
                   SUM(CAST(3.25 AS NUMERIC)), AVG(CAST(3.25 AS NUMERIC))
            """)).ShouldBeAssignableTo<DatabaseResultSet>();

        var row = (await ReadRowsAsync(result)).ShouldHaveSingleItem();
        row[0].ShouldBeOfType<float>();
        row[1].ShouldBeOfType<double>();
        row[2].ShouldBeOfType<double>();
        row[3].ShouldBeOfType<double>();
        row.ShouldBe([16777216f, 1.2345678901234567d, 16777216d, 1.2345678901234567d, 1m, 1m, 2m, 2m, 3.25m, 3.25m]);
        result.Columns.Select(column => column.Type).ShouldBe([.. _floatingTypes, .. Enumerable.Repeat(DatabaseType.Decimal, 6)]);
        result.Columns.ShouldAllBe(column => column.IsNullable);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Floating sums round each addition in order and REAL means use a double sum")]
    public async Task Aggregates_FloatingOrder_ShouldRoundEachAddition()
    {
        await using var engine = CreateEngine();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await ExecuteAsync(session, floatingTable);
        await ExecuteAsync(session, floatingRows);

        CheckRows(await RowsAsync(session, "SELECT " + floatingColumns + " FROM fp WHERE id<=2"),
            [[16777216f, 9007199254740992d, 8388608.5d, 4503599627370496d]]);
        CheckRows(await RowsAsync(session, "SELECT SUM(r ORDER BY id),SUM(d ORDER BY id),SUM(r ORDER BY g,id DESC),SUM(d ORDER BY g,id DESC) FROM fp WHERE g=1"),
            [[0f, 0d, 1f, 1d]]);
        CheckRows(await RowsAsync(session, "SELECT AVG(r) FROM fp WHERE g=2"), [[16777217d]]);
        CheckRows(await RowsAsync(session, "SELECT " + floatingColumns + " FROM fp WHERE id<0"), [[null, null, null, null]]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Floating aggregates preserve IEEE results across grouping, DISTINCT and FILTER")]
    [InlineData("", "GROUP BY g")]
    [InlineData("", "GROUP BY GROUPING SETS ((g),()) HAVING GROUPING(g)=0")]
    [InlineData("DISTINCT ", "GROUP BY g")]
    public async Task Aggregates_FloatingGroups_ShouldHandleNonfiniteAndNullValues(string quantifier, string grouping)
    {
        await using var engine = CreateEngine();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await ExecuteAsync(session, floatingTable);
        await ExecuteAsync(session, floatingRows);
        await ExecuteAsync(session, "INSERT INTO fp VALUES (10,1,CAST('NaN' AS REAL),CAST('NaN' AS DOUBLE PRECISION))");
        if (quantifier.Length != 0) { await ExecuteAsync(session, "INSERT INTO fp VALUES (2,1,1,1)"); }
        string fields = string.Join(", ", new[] { "SUM", "AVG" }.SelectMany(function =>
            new[] { "r", "d" }.Select(column => $"{function}({quantifier}{column}) FILTER(WHERE id<10)")));
        await using var result = (await ExecuteAsync(session, $"SELECT {fields} FROM fp {grouping} ORDER BY g"))
            .ShouldBeAssignableTo<DatabaseResultSet>();

        result.Columns.Select(column => column.Type).ShouldBe(_floatingTypes);
        CheckRows(await ReadRowsAsync(result), FloatingGroups());
        foreach (int id in new[] { 6, 7 })
        {
            float infinity = id == 6 ? float.PositiveInfinity : float.NegativeInfinity;
            CheckRows(await RowsAsync(session, $"SELECT {fields} FROM fp WHERE id={id} {grouping}"),
                [[infinity, (double)infinity, (double)infinity, (double)infinity]]);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Floating sliding frames match a fresh ordered reduction at every row")]
    [InlineData("ROWS")]
    [InlineData("RANGE")]
    [InlineData("GROUPS")]
    public async Task Window_FloatingSlidingFrame_ShouldMatchFreshSum(string mode)
    {
        await using var engine = CreateEngine();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await ExecuteAsync(session, floatingTable);
        await ExecuteAsync(session, floatingRows);
        await ExecuteAsync(session, "INSERT INTO fp VALUES (10,6,1,1),(11,6,2,2)");
        string window = $"WINDOW w AS (ORDER BY id {mode} BETWEEN 1 PRECEDING AND CURRENT ROW)";
        await using var result = (await ExecuteAsync(session, "SELECT SUM(r) OVER w, SUM(d) OVER w, AVG(r) OVER w, AVG(d) OVER w FROM fp " +
            window + " ORDER BY id")).ShouldBeAssignableTo<DatabaseResultSet>();

        result.Columns.Select(column => column.Type).ShouldBe(_floatingTypes);
        var rows = await ReadRowsAsync(result);
        rows.Count.ShouldBe(11);
        for (int index = 0; index < rows.Count; index++)
        {
            var fresh = await RowsAsync(session, "SELECT SUM(r ORDER BY id), SUM(d ORDER BY id), AVG(r ORDER BY id), AVG(d ORDER BY id) " +
                $"FROM fp WHERE id BETWEEN {index} AND {index + 1}");
            rows[index].ShouldBe(fresh.ShouldHaveSingleItem());
        }
        rows[2].ShouldBe([-16777215f, -9007199254740991d, -8388607.5d, -4503599627370495.5d]);
        rows[^1].ShouldBe([3f, 3d, 1.5d, 1.5d]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Floating windows extend prefixes, reuse peer results and restart on exclusion")]
    public async Task Window_FloatingFrames_ShouldRespectPrefixesAndExclusions()
    {
        await using var engine = CreateEngine();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await ExecuteAsync(session, floatingTable);
        await ExecuteAsync(session, floatingRows);

        var rows = await RowsAsync(session, """
            SELECT SUM(r) OVER (ORDER BY id ROWS UNBOUNDED PRECEDING),
                   SUM(d) OVER (ORDER BY g),
                   AVG(r) OVER (),
                   SUM(r) OVER (ORDER BY id ROWS UNBOUNDED PRECEDING EXCLUDE CURRENT ROW),
                   AVG(d) OVER (ORDER BY g GROUPS CURRENT ROW EXCLUDE GROUP),
                   SUM(d) OVER (ORDER BY g RANGE CURRENT ROW EXCLUDE TIES)
            FROM fp WHERE g=1 ORDER BY id
            """);

        CheckRows(rows,
        [
            [16777216f, 0d, 1d / 3, null, null, 9007199254740992d],
            [16777216f, 0d, 1d / 3, 16777216f, null, 1d],
            [0f, 0d, 1d / 3, 16777216f, null, -9007199254740992d],
        ]);

        CheckRows(await RowsAsync(session, """
            SELECT SUM(r ORDER BY id DESC) OVER w, SUM(d ORDER BY id DESC) OVER w, AVG(d ORDER BY id DESC) OVER w
            FROM fp WHERE g=1 WINDOW w AS (ORDER BY id ROWS UNBOUNDED PRECEDING) ORDER BY id
            """),
        [
            [16777216f, 9007199254740992d, 9007199254740992d],
            [16777216f, 9007199254740992d, 4503599627370496d],
            [1f, 1d, 1d / 3],
        ]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Finite inputs overflowing a floating sum report numeric range")]
    public async Task Aggregates_FloatingOverflow_ShouldDistinguishInfinityInputs()
    {
        await using var engine = CreateEngine();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await ExecuteAsync(session, floatingTable);
        await ExecuteAsync(session, "INSERT INTO fp VALUES (1,1,@r,@d),(2,1,@r,@d)",
            new Dictionary<string, object?> { ["r"] = float.MaxValue, ["d"] = double.MaxValue });

        foreach (string expression in new[] { "SUM(r)", "SUM(d)", "AVG(d)", "SUM(r) OVER (ORDER BY id)" })
        {
            var error = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, $"SELECT {expression} FROM fp"));
            error.Diagnostics[0].Code.ShouldBe("CS02002");
        }
        CheckRows(await RowsAsync(session, "SELECT AVG(r) FROM fp"), [[(double)float.MaxValue]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Floating aggregate types flow through CTAS, INSERT SELECT and set operations")]
    public async Task Aggregates_FloatingColumns_ShouldPreserveDerivedTypes()
    {
        await using var engine = CreateEngine();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await ExecuteAsync(session, floatingTable);
        await ExecuteAsync(session, floatingRows);
        const string select = "SELECT " + floatingColumns + " FROM fp WHERE id=4";
        await ExecuteAsync(session, "CREATE TABLE copied AS " + select);
        await ExecuteAsync(session, "CREATE TABLE assigned(sr REAL,sd DOUBLE PRECISION,ar DOUBLE PRECISION,ad DOUBLE PRECISION)");
        await ExecuteAsync(session, "INSERT INTO assigned " + select);

        foreach (string source in new[] { "SELECT * FROM copied", "SELECT * FROM assigned", select + " UNION " + select })
        {
            await using var result = (await ExecuteAsync(session, source)).ShouldBeAssignableTo<DatabaseResultSet>();
            result.Columns.Select(column => column.Type).ShouldBe(_floatingTypes);
            CheckRows(await ReadRowsAsync(result), [[16777216f, 1.0000000000000002d, 16777216d, 1.0000000000000002d]]);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Floating aggregate headers and values survive the SQL wire")]
    public async Task QueryAsync_FloatingAggregates_ShouldPreserveTypesAndSpecialValues()
    {
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: true);
        var token = SqlClientTestHarness.Timeout(30);
        await using var connection = await harness.Client.ConnectAsync(token);
        await connection.ExecuteAsync(floatingTable, cancellationToken: token);
        await connection.ExecuteAsync(floatingRows, cancellationToken: token);

        var result = await connection.QueryAsync("SELECT " + floatingColumns + " FROM fp GROUP BY g ORDER BY g", cancellationToken: token);

        result.Columns.Select(column => column.Type).ShouldBe(_floatingTypes);
        var expected = FloatingGroups();
        result.Count.ShouldBe(expected.Length);
        for (int i = 0; i < result.Count; i++)
        {
            for (int column = 0; column < 4; column++) { result[i][column].ShouldBe(expected[i][column]); }
        }
        var special = await connection.QueryAsync("SELECT " + floatingColumns + " FROM fp WHERE g=3 GROUP BY id ORDER BY id", cancellationToken: token);
        special[0][0].ShouldBe(float.PositiveInfinity);
        special[1][3].ShouldBe(double.NegativeInfinity);
        var empty = await connection.QueryAsync("SELECT " + floatingColumns + " FROM fp WHERE id<0", cancellationToken: token);
        for (int column = 0; column < 4; column++) { empty[0][column].ShouldBeNull(); }
    }
}
