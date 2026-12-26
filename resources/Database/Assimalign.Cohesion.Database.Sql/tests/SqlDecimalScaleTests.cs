using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Tests that a stored decimal comes back with its own digits: the declared scale, or the written scale without one.
/// </summary>
public sealed class SqlDecimalScaleTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Decimal scale: Should return the declared scale from every way to write a column")]
    public async Task Select_DeclaredScale_ShouldReturnExactlyThatScale()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("decimal-declared", new());
        await using var session = await OpenAsync(engine);
        await ExecuteAsync(session, "CREATE DOMAIN price AS NUMERIC(10,3)");
        await ExecuteAsync(session, "CREATE TABLE t (id INT, d DECIMAL(20), e DECIMAL(10,2) DEFAULT 7, p price, a NUMERIC(8,2)[])");

        // Act
        await ExecuteAsync(session, "INSERT INTO t VALUES (1, 7, 0.5, 2, ARRAY[1, 2.345, NULL]), (2, 100, 1.50, '4.5', ARRAY[0]), (3, 0, -0.004, 0, NULL)");
        await ExecuteAsync(session, "INSERT INTO t(id) VALUES (4)");
        await ExecuteAsync(session, "ALTER TABLE t ADD COLUMN late NUMERIC(6,1) DEFAULT 3");
        await ExecuteAsync(session, "UPDATE t SET e = e * 2, late = 4 WHERE id = 2");
        await ExecuteAsync(session, "INSERT INTO t(id, e) SELECT 5, id FROM t WHERE id = 1");

        // Assert: PostgreSQL 16 prints the same.
        (await TextAsync(session, "SELECT d, e, p, a[1], a[2], late FROM t ORDER BY id")).ShouldBe(
        [
            "7|0.50|2.000|1.00|2.35|3.0", "100|3.00|4.500|0.00|null|4.0", "0|0.00|0.000|null|null|3.0",
            "null|7.00|null|null|null|3.0", "null|1.00|null|null|null|3.0",
        ]);
        (await TextAsync(session, "SELECT CAST(d AS TEXT), CAST(e AS TEXT), JSON_OBJECT('e': e), JSON_ARRAY(p) FROM t WHERE id = 1"))
            .ShouldBe(["7|0.50|{\"e\" : 0.50}|[2.000]"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Decimal scale: Should calculate as many digits as PostgreSQL")]
    [InlineData("a + n", "3.000")]
    [InlineData("a - 1", "0.50")]
    [InlineData("a * n", "2.25000")]
    [InlineData("(a - a) * 98765432109876.543", "0.00000")]
    [InlineData("a % 1", "0.50")]
    [InlineData("a % 2.000", "1.500")]
    [InlineData("0 % n", "0.000")]
    [InlineData("MOD(1, n)", "1.000")]
    [InlineData("-a", "-1.50")]
    [InlineData("ABS(n)", "1.500")]
    [InlineData("ROUND(a)", "2")]
    [InlineData("ROUND(a, 1)", "1.5")]
    [InlineData("ROUND(a, 4)", "1.5000")]
    [InlineData("ROUND(n, -1)", "0")]
    [InlineData("CEIL(a)", "2")]
    [InlineData("FLOOR(n)", "1")]
    [InlineData("SUM(a)", "1.50")]
    [InlineData("SUM(a + n)", "3.000")]
    [InlineData("CAST(a AS NUMERIC(8,4))", "1.5000")]
    [InlineData("CAST(n AS NUMERIC(8,1))", "1.5")]
    [InlineData("CAST(n AS NUMERIC)", "1.500")]
    [InlineData("CAST(3 AS NUMERIC(8,2))", "3.00")]
    [InlineData("CAST('2.5' AS NUMERIC(8,2))", "2.50")]
    [InlineData("CAST(CAST(2.5 AS DOUBLE PRECISION) AS NUMERIC(8,2))", "2.50")]
    public async Task Select_Expression_ShouldHaveTheScaleOfItsRule(string expression, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("decimal-expression", new());
        await using var session = await OpenAsync(engine);
        await ExecuteAsync(session, "CREATE TABLE t (a NUMERIC(10,2), n NUMERIC)");
        await ExecuteAsync(session, "INSERT INTO t VALUES (1.5, 1.500)");

        // Act
        string[] rows = await TextAsync(session, $"SELECT {expression} FROM t");

        // Assert
        rows.ShouldBe([expected]);
    }

    // PostgreSQL returns at least 16 significant digits here. The numbers are equal.
    [Theory(DisplayName = "Cohesion Test [Sql] - Decimal scale: Should return the digits that a quotient needs")]
    [InlineData("1.00 / 4", "0.25")]
    [InlineData("7.00 / 7", "1.00")]
    [InlineData("7 / 3.0", "2.3333333333333333333333333333")]
    [InlineData("AVG(a)", "1.50")]
    [InlineData("POWER(a, 2)", "2.2500")]
    [InlineData("POWER(0.00000000000000000000000001, 2)", "0.0000000000000000000000000000")]
    [InlineData("ROUND(a, 40)", "1.5000000000000000000000000000")]
    public async Task Select_Quotient_ShouldHaveNoNeedlessZeros(string expression, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("decimal-quotient", new());
        await using var session = await OpenAsync(engine);
        await ExecuteAsync(session, "CREATE TABLE t (a NUMERIC(10,2))");
        await ExecuteAsync(session, "INSERT INTO t VALUES (1.5)");

        // Act
        string[] rows = await TextAsync(session, $"SELECT {expression} FROM t");

        // Assert
        rows.ShouldBe([expected]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Decimal scale: Should return the written scale when the column declares none")]
    public async Task Select_UndeclaredScale_ShouldReturnWrittenScale()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("decimal-undeclared", new());
        await using var session = await OpenAsync(engine);
        await ExecuteAsync(session, "CREATE TABLE t (id INT, n NUMERIC, a DECIMAL[])");

        // Act
        await ExecuteAsync(session, "INSERT INTO t VALUES (1, 7, ARRAY[1.50, 1.5]), (2, 1.500, ARRAY[7]), (3, 0.00, NULL), (4, '-2.0', NULL), "
            + "(5, '79228162514264337593543950335', NULL), (6, 0.0000000000000000000000000010, NULL)");

        // Assert
        (await TextAsync(session, "SELECT n, a[1], a[2] FROM t ORDER BY id")).ShouldBe(
        [
            "7|1.50|1.5", "1.500|7|null", "0.00|null|null", "-2.0|null|null", "79228162514264337593543950335|null|null",
            "0.0000000000000000000000000010|null|null",
        ]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Decimal scale: Should keep the scale when the database opens again and when a sort spills")]
    public async Task Select_AfterReopenAndSpill_ShouldKeepScale()
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("decimal-reopen", new() { StorageStrategy = storage });
        await using var session = await OpenAsync(engine);
        await ExecuteAsync(session, "CREATE TABLE t (id INT, n NUMERIC, e NUMERIC(9,3), filler TEXT)");
        await ExecuteAsync(session, "INSERT INTO t SELECT id, id * 0.10, id, LPAD('', 200, 'x') FROM GENERATE_SERIES(1, 2000) AS s(id)");
        await ExecuteAsync(session, "CREATE TABLE arrays (n NUMERIC[], e NUMERIC(9,3)[])");
        await ExecuteAsync(session, "INSERT INTO arrays VALUES (ARRAY[1.10, 2], ARRAY[1.10, 2])");
        const string query = "SELECT n, e FROM t ORDER BY filler, id DESC";
        string[] expected = Enumerable.Range(1, 2000).Reverse().Select(id => string.Create(CultureInfo.InvariantCulture,
            $"{id * 0.10m}|{id * 1.000m}")).ToArray();

        string directory = Directory.CreateTempSubdirectory("sql-decimal-").FullName;
        try
        {
            // Act
            await using var reopened = SqlDatabaseEngine.Create("decimal-reopen", new()
            {
                StorageStrategy = storage.CaptureDurableImages(),
                StatementMemoryBudget = 256 << 10,
                StatementTempSpaceQuota = 8 << 20,
                TempDirectory = directory
            });
            await using var recovered = await (await reopened.OpenDatabaseAsync("db", CancellationToken.None)).CreateSessionAsync(CancellationToken.None);

            // Assert
            (await TextAsync(session, query)).ShouldBe(expected);
            (await TextAsync(recovered, query)).ShouldBe(expected);
            SqlSortSpillMetrics.For(recovered.LastStatementMetrics!).ShouldNotBeNull().Runs.ShouldBeGreaterThan(1);
            (await TextAsync(recovered, "SELECT n[1], n[2], e[1], e[2] FROM arrays")).ShouldBe(["1.10|2|1.100|2.000"]);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Decimal scale: Should keep every digit of an array that is stored outside its row")]
    public async Task Select_ArrayOutsideTheRow_ShouldKeepEveryDigit()
    {
        // Arrange: the same number with different digits, both signs, and coefficients of every length.
        decimal[] numbers = [0.00m, 7m, 7.0m, -1.50m, -1.500m, 256m, 4294967296m, 0.0000000000000000000000000010m, -79228162514264337593543950335m];
        var values = Enumerable.Range(0, 6000).Select(index => index % 11 == 0 ? (decimal?)null
            : index % 3 == 0 ? index * 0.10m : numbers[index % numbers.Length]).ToArray();
        static string Text(decimal? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "NULL";
        string literal = "{" + string.Join(',', values.Select(Text)) + "}";
        string root = Directory.CreateTempSubdirectory("sql-decimal-").FullName;
        try
        {
            await using (var database = await LargeValueDatabase.CreateAsync(new() { RootPath = root }))
            {
                await database.ExecuteAsync("CREATE TABLE t (id INT PRIMARY KEY, n NUMERIC[], e NUMERIC(9,3)[])");

                // Act
                await database.ExecuteAsync("INSERT INTO t VALUES (1, CAST(@v AS NUMERIC[]), ARRAY[1.5]), (2, ARRAY[1.50], CAST(@e AS NUMERIC(9,3)[]))",
                    ("v", literal), ("e", "{" + string.Join(',', Enumerable.Range(0, 6000)) + "}"));

                // Assert
                database.Chunks("t").ShouldBeGreaterThan(3);
            }

            await using var reopened = await LargeValueDatabase.OpenAsync(new()
            {
                RootPath = root, StatementMemoryBudget = 1 << 20, TempDirectory = Path.Combine(root, ".temp"),
            });
            var rows = await reopened.RowsAsync("SELECT n, e FROM t ORDER BY id");
            ((Array)rows[0][0]!).Cast<decimal?>().Select(Text).ShouldBe(values.Select(Text));
            ((Array)rows[0][1]!).Cast<decimal?>().Select(Text).ShouldBe(["1.500"]);
            ((Array)rows[1][1]!).Cast<decimal?>().Select(Text).ShouldBe(Enumerable.Range(0, 6000).Select(value => $"{value}.000"));

            // Act: one digit more in one element is a new value, although the arrays are equal.
            await reopened.ExecuteAsync("UPDATE t SET n = CAST(@v AS NUMERIC[]) WHERE id = 1", ("v", literal.Replace(",7,", ",7.00,", StringComparison.Ordinal)));

            // Assert
            var changed = values.Select(value => Text(value) == "7" ? "7.00" : Text(value));
            ((Array)(await reopened.RowsAsync("SELECT n FROM t WHERE id = 1"))[0][0]!).Cast<decimal?>().Select(Text).ShouldBe(changed);
            (await reopened.RowsAsync("SELECT COUNT(*) FROM t WHERE n = CAST(@v AS NUMERIC[])", ("v", literal)))[0][0].ShouldBe(1L);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Decimal scale: Should restore the declared scale from a key and read the row without one")]
    public async Task Select_CoveredKey_ShouldReturnTheRowsDigits()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("decimal-covered", new());
        await using var session = await OpenAsync(engine);
        await ExecuteAsync(session, "CREATE TABLE t (id INT, e NUMERIC(10,2), n NUMERIC, filler TEXT)");
        await ExecuteAsync(session, "INSERT INTO t VALUES (1, 7, 7.0, 'x'), (2, 1.5, 1.50, 'x'), (3, 0, 0.00, 'x'), (4, -100, -100, 'x'), (5, NULL, NULL, 'x')");
        await ExecuteAsync(session, "CREATE INDEX by_e ON t (e DESC, id)");
        await ExecuteAsync(session, "CREATE INDEX by_n ON t (n)");

        // Act
        string[] declared = await TextAsync(session, "SELECT e, id FROM t WHERE e > -1000");
        string declaredPlan = await PlanAsync(session, "SELECT e, id FROM t WHERE e > -1000");
        string[] undeclared = await TextAsync(session, "SELECT n FROM t WHERE n > -1000 ORDER BY n");
        string undeclaredPlan = await PlanAsync(session, "SELECT n FROM t WHERE n > -1000 ORDER BY n");
        await ExecuteAsync(session, "CREATE INDEX by_id ON t (id) INCLUDE (n)");
        string[] included = await TextAsync(session, "SELECT n FROM t WHERE id < 100 ORDER BY id");

        // Assert
        declared.ShouldBe(["7.00|1", "1.50|2", "0.00|3", "-100.00|4"]);
        undeclared.ShouldBe(["-100", "0.00", "1.50", "7.0"]);
        included.ShouldBe(["7.0", "1.50", "0.00", "-100", "null"]);
        declaredPlan.ShouldContain("IndexOnlyScan");
        undeclaredPlan.ShouldNotContain("IndexOnlyScan");
        (await PlanAsync(session, "SELECT n FROM t WHERE id < 100 ORDER BY id")).ShouldContain("IndexOnlyScan");

        // Act: a change of only the digits reaches the row and the index entry that includes it.
        await ExecuteAsync(session, "UPDATE t SET n = 7.000 WHERE id = 1");

        // Assert
        (await TextAsync(session, "SELECT n FROM t WHERE id < 2 ORDER BY id")).ShouldBe(["7.000"]);
        (await TextAsync(session, "SELECT n FROM t WHERE n = 7")).ShouldBe(["7.000"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Decimal scale: Should compare numbers and not their digits")]
    public async Task Execute_EqualNumbersOfDifferentScale_ShouldBeOneKey()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("decimal-equal", new());
        await using var session = await OpenAsync(engine);
        await ExecuteAsync(session, "CREATE TABLE p (n NUMERIC PRIMARY KEY)");
        await ExecuteAsync(session, "CREATE TABLE c (id INT, n NUMERIC REFERENCES p (n) ON UPDATE CASCADE)");
        await ExecuteAsync(session, "INSERT INTO p VALUES (1.50), (2)");
        await ExecuteAsync(session, "INSERT INTO c VALUES (1, 1.5), (2, 2.000), (3, 1.500)");

        // Act
        var duplicate = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, "INSERT INTO p VALUES (1.5)"));
        string[] groups = await TextAsync(session, "SELECT COUNT(*) FROM c GROUP BY n ORDER BY n");
        string[] joined = await TextAsync(session, "SELECT c.id, p.n FROM c JOIN p ON p.n = c.n ORDER BY c.id");
        string[] found = await TextAsync(session, "SELECT n FROM p WHERE n = 1.5000");

        // Assert
        duplicate.Message.ShouldContain("UNIQUE constraint", Case.Sensitive);
        groups.ShouldBe(["2", "1"]);
        joined.ShouldBe(["1|1.50", "2|2", "3|1.50"]);
        found.ShouldBe(["1.50"]);

        // Act: like PostgreSQL, a new scale of a referenced key reaches the rows that reference it.
        await ExecuteAsync(session, "UPDATE p SET n = 1.5 WHERE n = 1.50");
        await ExecuteAsync(session, "UPDATE p SET n = 2 WHERE n = 2");

        // Assert
        (await TextAsync(session, "SELECT n FROM c ORDER BY id")).ShouldBe(["1.5", "2.000", "1.5"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Decimal scale: Should run the ON UPDATE action when only the digits of a key change")]
    [InlineData("CASCADE", "1.50")]
    [InlineData("SET NULL", "null")]
    [InlineData("NO ACTION", "1.500")]
    [InlineData("RESTRICT", null)]
    public async Task Update_ReferencedKeyScale_ShouldActAsPostgreSql(string action, string? child)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("decimal-action", new());
        await using var session = await OpenAsync(engine);
        await ExecuteAsync(session, "CREATE TABLE p (n NUMERIC PRIMARY KEY)");
        await ExecuteAsync(session, $"CREATE TABLE c (id INT, n NUMERIC REFERENCES p (n) ON UPDATE {action})");
        await ExecuteAsync(session, "INSERT INTO p VALUES (1.5)");
        await ExecuteAsync(session, "INSERT INTO c VALUES (1, 1.500)");

        // Act
        Task update = ExecuteAsync(session, "UPDATE p SET n = 1.50");

        // Assert: PostgreSQL 16 does the same.
        if (child is null)
        {
            (await Should.ThrowAsync<DatabaseException>(() => update)).Message.ShouldContain("FOREIGN KEY", Case.Sensitive);
        }
        else
        {
            await update;
        }
        (await TextAsync(session, "SELECT n FROM p")).ShouldBe([child is null ? "1.5" : "1.50"]);
        (await TextAsync(session, "SELECT n FROM c")).ShouldBe([child ?? "1.500"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Decimal scale: Should accept one number from two cascades with different scales")]
    public async Task Update_CascadesOfDifferentScale_ShouldConverge()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("decimal-diamond", new());
        await using var session = await OpenAsync(engine);
        await ExecuteAsync(session, "CREATE TABLE r (n NUMERIC PRIMARY KEY)");
        await ExecuteAsync(session, "CREATE TABLE p (n NUMERIC(10,2) PRIMARY KEY REFERENCES r (n) ON UPDATE CASCADE)");
        await ExecuteAsync(session, "CREATE TABLE q (n NUMERIC(10,1) PRIMARY KEY REFERENCES r (n) ON UPDATE CASCADE)");
        await ExecuteAsync(session, """
            CREATE TABLE c (n NUMERIC, FOREIGN KEY (n) REFERENCES p (n) ON UPDATE CASCADE, FOREIGN KEY (n) REFERENCES q (n) ON UPDATE CASCADE)
            """);
        foreach (string table in new[] { "r", "p", "q", "c" }) { await ExecuteAsync(session, $"INSERT INTO {table} VALUES (1)"); }

        // Act
        await ExecuteAsync(session, "UPDATE r SET n = 1.5");
        var conflict = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, "UPDATE r SET n = 1.25"));

        // Assert: q rounds the second number, so the two cascades differ.
        (await TextAsync(session, "SELECT p.n, q.n FROM p JOIN q ON p.n = q.n JOIN c ON c.n = q.n")).ShouldBe(["1.50|1.5"]);
        (await TextAsync(session, "SELECT n FROM c")).ShouldHaveSingleItem().ShouldBeOneOf("1.5", "1.50");
        conflict.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05085");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Decimal scale: Should measure a result decimal at its encoded length")]
    [InlineData("0.00")]
    [InlineData("-1")]
    [InlineData("2.55")]
    [InlineData("256")]
    [InlineData("4294967295")]
    [InlineData("429496.7296")]
    [InlineData("18446744073709551616")]
    [InlineData("-79228162514264337593543950335")]
    public void DecimalSize_Value_ShouldMatchTheEncodedLength(string text)
    {
        // Arrange
        decimal value = decimal.Parse(text, CultureInfo.InvariantCulture);
        var writer = new DatabaseKeyWriter();
        DatabaseValueCodec.Append(writer, value);

        // Act
        int size = SqlResultPreparation.DecimalSize(value);

        // Assert
        size.ShouldBe(writer.Length);
    }

    private static async Task<SqlDatabaseSession> OpenAsync(SqlDatabaseEngine engine)
        => await (await engine.CreateDatabaseAsync("db", CancellationToken.None)).CreateSessionAsync(CancellationToken.None);

    private static async Task ExecuteAsync(SqlDatabaseSession session, string sql) => await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);

    private static async Task<string[]> TextAsync(SqlDatabaseSession session, string sql)
    {
        object?[][] rows = await SqlPartialIndexTests.Rows(session, sql);
        return rows.Select(row => string.Join('|', row.Select(value => value is null ? "null" : Convert.ToString(value, CultureInfo.InvariantCulture)))).ToArray();
    }

    private static async Task<string> PlanAsync(SqlDatabaseSession session, string sql)
        => string.Join('\n', (await SqlPartialIndexTests.Rows(session, "EXPLAIN " + sql)).Select(row => string.Join(' ', row)));
}
