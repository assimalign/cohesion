using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// A REAL or DOUBLE that becomes a NUMERIC keeps the digits it prints: in arithmetic, where a
/// column, a domain or a function result takes it, and in a CAST. The runtime's own conversion
/// returns the exact binary value instead, 0.1000000000000000055511151231 for 0.1.
/// </summary>
public sealed class SqlApproximateNumberTests
{
    private const string outOfRange = "CS02002";
    private const string invalidText = "CS02022";

    /// <summary>
    /// Every way a statement assigns 2.675 to the column v of the table stored.
    /// </summary>
    public static TheoryData<string, string, string> Assignments()
    {
        string[] statements =
        [
            "INSERT INTO stored SELECT id, d FROM numbers WHERE id = 2",
            "INSERT INTO stored SELECT id, r FROM numbers WHERE id = 2",
            "INSERT INTO stored VALUES (2, @double)",
            "INSERT INTO stored VALUES (2, @float)",
            "INSERT INTO stored VALUES (2, CAST(2.675 AS DOUBLE PRECISION))",
            "INSERT INTO stored VALUES (1, 0) ON CONFLICT (id) DO UPDATE SET v = @double",
            "UPDATE stored SET v = @double",
            "UPDATE stored SET v = @float",
            "UPDATE stored SET v = (SELECT d FROM numbers WHERE id = 2)",
            "MERGE INTO stored USING numbers AS n ON stored.id = n.id AND n.id = 1 WHEN NOT MATCHED AND n.id = 2 THEN INSERT (id, v) VALUES (n.id, n.r)",
        ];
        var data = new TheoryData<string, string, string>();
        foreach (string statement in statements)
        {
            data.Add(statement, "NUMERIC", "2.675");
            data.Add(statement, "DECIMAL(20, 10)", "2.675");
            data.Add(statement, "DECIMAL(10, 2)", "2.68");
        }

        return data;
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Approximate numbers: arithmetic uses the printed digits of a REAL or DOUBLE")]
    [InlineData("d + 0.2", "0.3")]
    [InlineData("r + 0.2", "0.3")]
    [InlineData("d + r", "0.2")]
    [InlineData("d * 100", "10")]
    [InlineData("r * 10", "1")]
    [InlineData("d - r", "0")]
    [InlineData("d / 3", "0.0333333333333333333333333333")]
    [InlineData("d % 0.03", "0.01")]
    [InlineData("0.3 - d - r", "0.1")]
    [InlineData("@double + 0.2", "2.875")]
    [InlineData("@float * 2", "5.35")]
    [InlineData("SUM(d * 3) / 1", "0.3")]
    [InlineData("SUM(r + 0)", "0.1")]
    public async Task Projection_ApproximateOperand_ShouldComputeWithPrintedDigits(string expression, string expected)
    {
        // Arrange
        await using var engine = CreateEngine();
        await using var session = await SeedAsync(engine);

        // Act
        object? value = await ScalarAsync(session, $"SELECT {expression} FROM numbers WHERE id = 1");

        // Assert
        value.ShouldBeOfType<decimal>().ShouldBe(Number(expected));
        (await ScalarAsync(session, $"SELECT COUNT(*) FROM (SELECT {expression} AS v FROM numbers WHERE id = 1) AS computed WHERE v = {expected}"))
            .ShouldBe(1L);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Approximate numbers: a NUMERIC column stores the printed digits, rounded once to its scale")]
    [MemberData(nameof(Assignments))]
    public async Task Assignment_ApproximateValue_ShouldStorePrintedDigits(string statement, string type, string expected)
    {
        // Arrange
        await using var engine = CreateEngine();
        await using var session = await SeedAsync(engine);
        await ExecuteAsync(session, $"CREATE TABLE stored (id INT PRIMARY KEY, v {type})");
        await ExecuteAsync(session, "INSERT INTO stored VALUES (1, 0)");

        // Act
        await ExecuteAsync(session, statement);

        // Assert
        (await ScalarAsync(session, "SELECT v FROM stored WHERE v <> 0")).ShouldBe(Number(expected));
        (await ScalarAsync(session, $"SELECT COUNT(*) FROM stored WHERE v = {expected}")).ShouldBe(1L);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Approximate numbers: arrays, domains, generated columns, defaults and functions keep the printed digits")]
    [InlineData("CREATE TABLE a (v NUMERIC[]); INSERT INTO a VALUES (ARRAY[@double, 1])", "SELECT v[1] FROM a", "2.675")]
    [InlineData("CREATE TABLE a (v DECIMAL(10, 2)[]); INSERT INTO a SELECT ARRAY[r] FROM numbers WHERE id = 2", "SELECT v[1] FROM a", "2.68")]
    [InlineData("CREATE DOMAIN amount AS NUMERIC(10, 2) CHECK (VALUE = 2.68); CREATE TABLE a (v amount); INSERT INTO a VALUES (@double)", "SELECT v FROM a", "2.68")]
    [InlineData("CREATE TABLE a (d DOUBLE PRECISION, v NUMERIC GENERATED ALWAYS AS (d) STORED); INSERT INTO a (d) VALUES (2.675)", "SELECT v FROM a", "2.675")]
    [InlineData("CREATE TABLE a (r REAL, v NUMERIC(10, 2) GENERATED ALWAYS AS (r) VIRTUAL); INSERT INTO a (r) VALUES (2.675)", "SELECT v FROM a", "2.68")]
    [InlineData("CREATE TABLE a (id INT); INSERT INTO a VALUES (1); ALTER TABLE a ADD COLUMN v NUMERIC DEFAULT CAST(2.675 AS DOUBLE PRECISION)", "SELECT v FROM a", "2.675")]
    [InlineData("CREATE TABLE a (v REAL); INSERT INTO a VALUES (2.675); ALTER TABLE a ALTER COLUMN v TYPE NUMERIC", "SELECT v FROM a", "2.675")]
    [InlineData("CREATE TABLE a (v DOUBLE PRECISION); INSERT INTO a VALUES (2.675); ALTER TABLE a ALTER COLUMN v TYPE NUMERIC(10, 2)", "SELECT v FROM a", "2.68")]
    [InlineData("CREATE FUNCTION exact(x DOUBLE PRECISION) RETURNS NUMERIC RETURN x", "SELECT exact(d) FROM numbers WHERE id = 2", "2.675")]
    [InlineData("CREATE FUNCTION exact(x REAL) RETURNS NUMERIC(10, 2) RETURN x", "SELECT exact(r) FROM numbers WHERE id = 2", "2.68")]
    public async Task Declaration_ApproximateValue_ShouldKeepPrintedDigits(string setup, string query, string expected)
    {
        // Arrange
        await using var engine = CreateEngine();
        await using var session = await SeedAsync(engine);
        foreach (string statement in setup.Split("; "))
        {
            await ExecuteAsync(session, statement);
        }

        // Act
        object? value = await ScalarAsync(session, query);

        // Assert
        value.ShouldBeOfType<decimal>().ShouldBe(Number(expected));
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Approximate numbers: CAST rounds the printed digits once to the declared scale")]
    [InlineData(2.675, "DECIMAL(10, 2)", "2.68")]
    [InlineData(-2.675, "DECIMAL(10, 2)", "-2.68")]
    [InlineData(1.005, "DECIMAL(10, 2)", "1.01")]
    [InlineData(2.5, "DECIMAL(10)", "3")]
    [InlineData(5.551115123125783E-17, "DECIMAL(10, 2)", "0")]
    [InlineData(double.Epsilon, "DECIMAL(28, 28)", "0")]
    [InlineData(4.999999999999999E-21, "DECIMAL(28, 20)", "0")]
    [InlineData(1.4999999999999997E-13, "DECIMAL(28, 13)", "0.0000000000001")]
    [InlineData(1.2345678901234567E-20, "DECIMAL(28, 28)", "0.0000000000000000000123456789")]
    public async Task Cast_DeclaredScale_ShouldRoundPrintedDigits(double value, string type, string expected)
    {
        // Arrange
        await using var engine = CreateEngine();
        await using var session = await SeedAsync(engine);
        await ExecuteAsync(session, $"CREATE TABLE stored (v {type})");
        var parameters = new Dictionary<string, object?> { ["value"] = value };

        // Act
        object? cast = await ScalarAsync(session, $"SELECT CAST(@value AS {type}) FROM numbers WHERE id = 1", parameters);
        await ExecuteAsync(session, "INSERT INTO stored VALUES (@value)", parameters);

        // Assert: an assignment to a column of that type rounds alike.
        cast.ShouldBeOfType<decimal>().ShouldBe(Number(expected));
        (await ScalarAsync(session, "SELECT v FROM stored")).ShouldBe(Number(expected));
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Approximate numbers: a NUMERIC without a scale takes the nearest decimal where CAST refuses to drop digits")]
    public async Task Assignment_DigitsPastTheLastPlace_ShouldRoundWhereCastRefuses()
    {
        // Arrange: the rest that 0.1 + 0.2 - 0.3 leaves in binary.
        await using var engine = CreateEngine();
        await using var session = await SeedAsync(engine);
        await ExecuteAsync(session, "CREATE TABLE stored (v NUMERIC, list NUMERIC[])");
        var parameters = new Dictionary<string, object?> { ["rest"] = 0.1 + 0.2 - 0.3 };

        // Act
        await ExecuteAsync(session, "INSERT INTO stored VALUES (@rest, ARRAY[@rest])", parameters);
        var cast = await Should.ThrowAsync<DatabaseException>(() => ScalarAsync(session, "SELECT CAST(@rest AS NUMERIC) FROM stored", parameters));
        var array = await Should.ThrowAsync<DatabaseException>(() => ScalarAsync(session, "SELECT CAST(ARRAY[@rest] AS NUMERIC[]) FROM stored", parameters));

        // Assert
        (await ScalarAsync(session, "SELECT v FROM stored")).ShouldBe(0.0000000000000000555111512313m);
        (await ScalarAsync(session, "SELECT list[1] FROM stored")).ShouldBe(0.0000000000000000555111512313m);
        cast.ShouldHaveDiagnostic(outOfRange);
        array.ShouldHaveDiagnostic(outOfRange);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Approximate numbers: the conversion for a column refuses under an explicit cast what an assignment rounds")]
    public void CoerceForColumn_DigitsPastTheLastPlace_ShouldRefuseOnlyAnExplicitCast()
    {
        // Arrange
        const double rest = 0.1 + 0.2 - 0.3;
        var column = new SqlCatalogColumn("v", new DatabaseTypeInfo(DatabaseType.Decimal));

        // Act
        object? assigned = SqlPlanExecutor.CoerceForColumn(rest, column);
        var refused = Should.Throw<DatabaseException>(() => SqlPlanExecutor.CoerceForColumn(rest, column, explicitCast: true));

        // Assert
        assigned.ShouldBe(0.0000000000000000555111512313m);
        refused.ShouldHaveDiagnostic(outOfRange);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Approximate numbers: a value no NUMERIC holds keeps its code in arithmetic, assignment and CAST")]
    [InlineData(double.NaN, invalidText)]
    [InlineData(double.PositiveInfinity, invalidText)]
    [InlineData(1e300, outOfRange)]
    [InlineData(-7.922816251426434e28, outOfRange)]
    public async Task Conversion_ValueOutsideRange_ShouldKeepCode(double value, string castCode)
    {
        // Arrange
        await using var engine = CreateEngine();
        await using var session = await SeedAsync(engine);
        await ExecuteAsync(session, "CREATE TABLE stored (v NUMERIC, w DECIMAL(10, 2))");
        var parameters = new Dictionary<string, object?> { ["value"] = value };

        // Act
        var arithmetic = await Should.ThrowAsync<DatabaseException>(() => ScalarAsync(session, "SELECT @value + 1 FROM numbers", parameters));
        var plain = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, "INSERT INTO stored (v) VALUES (@value)", parameters));
        var scaled = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, "INSERT INTO stored (w) VALUES (@value)", parameters));
        var cast = await Should.ThrowAsync<DatabaseException>(() => ScalarAsync(session, "SELECT CAST(@value AS NUMERIC) FROM numbers", parameters));
        var scaledCast = await Should.ThrowAsync<DatabaseException>(() => ScalarAsync(session, "SELECT CAST(@value AS DECIMAL(10, 2)) FROM numbers", parameters));

        // Assert
        arithmetic.ShouldHaveDiagnostic(outOfRange);
        plain.ShouldHaveDiagnostic(outOfRange);
        scaled.ShouldHaveDiagnostic(outOfRange);
        cast.ShouldHaveDiagnostic(castCode);
        scaledCast.ShouldHaveDiagnostic(castCode);
        (await ScalarAsync(session, "SELECT COUNT(*) FROM stored")).ShouldBe(0L);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Approximate numbers: assignment and CAST round random values alike at every scale")]
    public async Task Conversion_RandomValues_ShouldRoundTheirPrintedDigits()
    {
        // Arrange: at most 17 digits from 1e-11 on, so decimal itself reads every printed digit.
        var random = new Random(20261224);
        await using var engine = CreateEngine();
        await using var session = await SeedAsync(engine);

        for (int round = 0; round < 60; round++)
        {
            int scale = random.Next(0, 13);
            double value = (random.Next(2) == 0 ? -1 : 1) * (0.1 + 0.9 * random.NextDouble()) * Math.Pow(10, random.Next(-10, 12));
            float single = (float)value;
            var parameters = new Dictionary<string, object?> { ["double"] = value, ["float"] = single };
            string type = $"DECIMAL(28, {scale})";
            await ExecuteAsync(session, $"CREATE TABLE stored (d {type}, r {type})");

            // Act
            await ExecuteAsync(session, "INSERT INTO stored VALUES (@double, @float)", parameters);
            object?[] stored = await RowAsync(session, "SELECT d, r FROM stored");
            object?[] cast = await RowAsync(session, $"SELECT CAST(@double AS {type}), CAST(@float AS {type}) FROM stored", parameters);
            await ExecuteAsync(session, "DROP TABLE stored");

            // Assert
            object?[] expected =
            [
                decimal.Round(Number(value.ToString("R", CultureInfo.InvariantCulture)), scale, MidpointRounding.AwayFromZero),
                decimal.Round(Number(single.ToString("R", CultureInfo.InvariantCulture)), scale, MidpointRounding.AwayFromZero),
            ];
            stored.ShouldBe(expected);
            cast.ShouldBe(expected);
        }
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Approximate numbers: an index on a NUMERIC column is read at the exact value a REAL or DOUBLE compares by")]
    [InlineData("SELECT n FROM stored WHERE n = @tenth", "n = 0.100000001490116119384765625", "0.100000001490116119384765625")]
    [InlineData("SELECT n FROM stored WHERE n = @large", "n = 1152921504606846976", "1152921504606846976")]
    [InlineData("SELECT n FROM stored WHERE n > @tenth AND n < @large", "n > 0.100000001490116119384765625 AND n < 1152921504606846976", "7")]
    [InlineData("SELECT v FROM stored WHERE v = @tenth AND kind = 1", "v = 0.100000001490116119384765625; partial_predicate=kind = 1", "0.100000001490116119384765625")]
    [InlineData("SELECT stored.n FROM numbers JOIN stored ON stored.n = @tenth WHERE numbers.id = 1", "n = 0.100000001490116119384765625", "0.100000001490116119384765625")]
    [InlineData("SELECT stored.v FROM numbers JOIN stored ON stored.v = CAST('0.1' AS REAL) AND stored.kind = 1 WHERE numbers.id = 1", "v = 0.100000001490116119384765625; partial_predicate=kind = 1", "0.100000001490116119384765625")]
    public async Task Comparison_IndexedColumn_ShouldReadTheExactValue(string query, string bounds, string expected)
    {
        // Arrange: the column holds the printed digits and the exact value of both parameters.
        await using var engine = CreateEngine();
        await using var session = await SeedAsync(engine);
        await ExecuteAsync(session, "CREATE TABLE stored (n NUMERIC PRIMARY KEY, v NUMERIC, kind INT)");
        await ExecuteAsync(session, "INSERT INTO stored VALUES (0.1, 0.1, 1), (0.100000001490116119384765625, 0.100000001490116119384765625, 1)");
        await ExecuteAsync(session, "INSERT INTO stored VALUES (7, 7, 2), (1152921504606846976, 8, 1), (1152921504606847000, 9, 1)");
        await ExecuteAsync(session, "CREATE INDEX of_kind ON stored (v) WHERE kind = 1");
        var parameters = new Dictionary<string, object?> { ["tenth"] = 0.1f, ["large"] = 1152921504606846976d };

        // Act
        object? found = await ScalarAsync(session, query, parameters);
        var plan = await RowsAsync(session, $"EXPLAIN {query};", parameters);

        // Assert
        found.ShouldBe(Number(expected));
        plan.SelectMany(row => row).OfType<string>().ShouldContain(text => text.StartsWith(bounds, StringComparison.Ordinal));
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Approximate numbers: an application aggregate's double or float result converts to the planned NUMERIC by its printed digits")]
    [InlineData("SELECT fixed_double(n) FROM t", "2.675")]
    [InlineData("SELECT fixed_float(n) FROM t", "2.675")]
    [InlineData("SELECT fixed_double(n) OVER () FROM t", "2.675")]
    [InlineData("SELECT fixed_float(n) FROM t GROUP BY id", "2.675")]
    public async Task Aggregate_ApproximateRowTimeResult_ShouldKeepPrintedDigits(string query, string expected)
    {
        // Arrange: the call is planned as NUMERIC, the type of its argument.
        var builder = SqlDatabaseEngine.CreateBuilder("approximate-results");
        builder.Functions.Add(new FixedResultFunction("fixed_double", SqlValue.FromDouble(2.675)));
        builder.Functions.Add(new FixedResultFunction("fixed_float", SqlValue.FromSingle(2.675f)));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("numbers");
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t (id INT, n NUMERIC)");
        await ExecuteAsync(session, "INSERT INTO t VALUES (1, 1)");

        // Act
        object? value = await ScalarAsync(session, query);

        // Assert
        value.ShouldBeOfType<decimal>().ShouldBe(Number(expected));
    }

    private static SqlDatabaseEngine CreateEngine()
    {
        return SqlDatabaseEngine.Create("approximate-numbers", new SqlDatabaseEngineOptions());
    }

    private static async Task<SqlDatabaseSession> SeedAsync(SqlDatabaseEngine engine)
    {
        var database = await engine.CreateDatabaseAsync("numbers");
        var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE numbers (id INT PRIMARY KEY, r REAL, d DOUBLE PRECISION)");
        await ExecuteAsync(session, "INSERT INTO numbers VALUES (1, 0.1, 0.1), (2, 2.675, 2.675)");
        return session;
    }

    private static decimal Number(string text)
    {
        return decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    private static async Task ExecuteAsync(SqlDatabaseSession session, string sql, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        var result = await session.ExecuteAsync(sql, parameters ?? DefaultParameters(), CancellationToken.None);
        result.Status.ShouldBe(DatabaseResultStatus.Success);
    }

    private static async Task<object?> ScalarAsync(SqlDatabaseSession session, string sql, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        return (await RowAsync(session, sql, parameters)).ShouldHaveSingleItem();
    }

    private static async Task<object?[]> RowAsync(SqlDatabaseSession session, string sql, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        return (await RowsAsync(session, sql, parameters)).ShouldHaveSingleItem();
    }

    private static async Task<List<object?[]>> RowsAsync(SqlDatabaseSession session, string sql, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        var result = await session.ExecuteAsync(sql, parameters ?? DefaultParameters(), CancellationToken.None);
        await using var set = result.ShouldBeAssignableTo<DatabaseResultSet>();
        var rows = new List<object?[]>();
        await foreach (var row in set.GetRowsAsync(CancellationToken.None))
        {
            object?[] values = new object?[row.FieldCount];
            for (int index = 0; index < values.Length; index++)
            {
                values[index] = row.GetValue(index);
            }

            rows.Add(values);
        }

        return rows;
    }

    private static Dictionary<string, object?> DefaultParameters()
    {
        return new Dictionary<string, object?> { ["double"] = 2.675, ["float"] = 2.675f };
    }
}
