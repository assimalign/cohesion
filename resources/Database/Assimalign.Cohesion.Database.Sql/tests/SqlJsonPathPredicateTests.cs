using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlJsonPathPredicateTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - SQL/JSON: predicate precedence, grouping and scalar escapes")]
    [InlineData("1 + 2 * 3 == 7 && (9 % 4 == 1 || 1 == 2)", "true")]
    [InlineData("(1 + 2) * 3 == 7", "false")]
    [InlineData("1 == 1 || 2 == 1 && 3 == 1", "true")]
    [InlineData("(1 == 1 || 2 == 1) && 3 == 1", "false")]
    [InlineData("!exists($.missing)", "true")]
    [InlineData("\"\\uD83D\\uDE00\" == \"\\u{1f600}\" && \"\\x61\" == \"a\"", "true")]
    [InlineData("\"a\\vb\" == \"a\\u000bb\"", "true")]
    [InlineData("\"a\\z\" == \"az\"", "true")]
    public void Evaluate_Grammar_ShouldRespectPrecedenceAndEscapes(string path, string expected)
        => Evaluate($"JSON_QUERY('{{}}', '{path}' RETURNING TEXT ERROR ON ERROR)").ShouldBe(expected);

    [Theory(DisplayName = "Cohesion Test [Sql] - SQL/JSON: malformed path tokens have coded offsets")]
    [InlineData("", "CS02081", 0)]
    [InlineData("@", "CS02081", 0)]
    [InlineData("last", "CS02081", 0)]
    [InlineData("$?(true)", "CS02081", 7)]
    [InlineData("$?()", "CS02081", 3)]
    [InlineData("$?(@ == )", "CS02081", 8)]
    [InlineData("$?(@ = 1)", "CS02081", 5)]
    [InlineData("$?(@ == 1", "CS02081", 9)]
    [InlineData("$[0,]", "CS02081", 4)]
    [InlineData("$?(@ || 1)", "CS02081", 5)]
    [InlineData("$?(!@ == 1)", "CS02081", 4)]
    [InlineData("$?(1 == 1 is unknown)", "CS02081", 10)]
    [InlineData("$ == (1 == 1)", "CS02081", 5)]
    [InlineData("$ starts \"x\"", "CS02081", 9)]
    [InlineData("$ starts with 1", "CS02081", 14)]
    [InlineData("$ like_regex 3", "CS02081", 13)]
    [InlineData("$ like_regex \"x\" flag 3", "CS02081", 22)]
    [InlineData("$ like_regex \"x\" flag \"z\"", "CS02089", 22)]
    [InlineData("$ like_regex \"x\" flag \"x\"", "CS02089", 22)]
    [InlineData("$ like_regex \"[\"", "CS02085", 13)]
    [InlineData("$ like_regex \"x{256}\"", "CS02086", 13)]
    [InlineData("$ like_regex \"[a-z-[aeiou]]\"", "CS02085", 13)]
    [InlineData("$.\"x", "CS02081", 2)]
    [InlineData("$ == \"\\u12z4\"", "CS02081", 10)]
    [InlineData("$ == \"\\uD801x\"", "CS02081", 6)]
    [InlineData("$ == \"\\x0z\"", "CS02081", 9)]
    [InlineData("$ == \"\\u0000\"", "CS02081", 6)]
    [InlineData("$ /*", "CS02081", 2)]
    [InlineData("$ == 01", "CS02081", 6)]
    [InlineData("$ == 1e+", "CS02081", 8)]
    [InlineData("$ == 0xQ", "CS02081", 7)]
    [InlineData("$ == 1e131072", "CS02084", 5)]
    [InlineData("$.**{-1}", "CS02081", 5)]
    [InlineData("$.datetime(\"YYYY-MM-DD\")", "CS02081", 2)]
    public void Parse_InvalidPath_ShouldReportCodeAndPosition(string path, string code, int position)
    {
        var diagnostic = Should.Throw<SqlExecutionException>(() => SqlJsonPath.Parse(path)).Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(code);
        diagnostic.Start.ShouldBe(position);
        diagnostic.End.ShouldBe(position == path.Length ? position : position + 1);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - SQL/JSON: path offsets map back through SQL literal quoting")]
    public void Bind_InvalidLiteralPath_ShouldLocateSqlToken()
    {
        const string source = """SELECT JSON_EXISTS('{}', '$?(@ == "it''s" & 1)')""";
        var expression = Parse(source);
        var diagnostic = Should.Throw<SqlExecutionException>(() => new SqlExpressionEvaluator([], null).Bind(expression)).Diagnostics[0];
        diagnostic.Code.ShouldBe("CS02081");
        diagnostic.Start.ShouldBe(source.IndexOf('&'));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - SQL/JSON: PASSING, result wrappers and error boundaries")]
    [InlineData("JSON_VALUE('[1,2,3]', '$[*]?(@ == $x)' PASSING 1 + 1 AS X RETURNING INT)", 2)]
    [InlineData("JSON_VALUE('[1,2,3]', '$[*]?(@ == $x)' PASSING 9 AS x DEFAULT 'empty' ON EMPTY ERROR ON ERROR)", "empty")]
    [InlineData("JSON_VALUE('{}', 'strict $x.a' PASSING '{}'::JSON AS x DEFAULT 'error' ON ERROR)", "error")]
    [InlineData("JSON_VALUE('{}', '$x / 0' PASSING 7 AS x DEFAULT 'error' ON ERROR)", "error")]
    [InlineData("JSON_VALUE('{}', '$x' PASSING NULL AS x DEFAULT 'empty' ON EMPTY ERROR ON ERROR)", null)]
    [InlineData("JSON_VALUE('{}', '$x' PASSING '2025-06-04 02:03:04+02:00'::TIMESTAMPTZ AS x)", "2025-06-04 00:03:04+00")]
    [InlineData("JSON_QUERY('{}', '$x' PASSING NULL AS x RETURNING TEXT EMPTY ARRAY ON EMPTY)", "null")]
    [InlineData("JSON_QUERY('{}', '$x[*]?(@ > 0)' PASSING '[]'::JSONB AS x RETURNING TEXT WITH WRAPPER EMPTY OBJECT ON EMPTY)", "{}")]
    [InlineData("JSON_QUERY('{}', 'strict $x.a' PASSING '{}'::JSONB AS x RETURNING TEXT WITH WRAPPER EMPTY ARRAY ON ERROR)", "[]")]
    [InlineData("JSON_QUERY('{}', '$x[*]' PASSING '[true,false]'::JSONB AS x RETURNING TEXT WITH CONDITIONAL WRAPPER)", "[true, false]")]
    [InlineData("JSON_EXISTS('{}', '$x[*]?(@ == $t)' PASSING '[1,2]'::JSON AS x, 3 AS t)", false)]
    [InlineData("JSON_EXISTS('{}', '$x' PASSING NULL AS x)", true)]
    [InlineData("JSON_EXISTS('{}', 'strict $x[0]' PASSING 3 AS x UNKNOWN ON ERROR)", null)]
    [InlineData("JSON_EXISTS('{}', 'strict $x[0]' PASSING 3 AS x TRUE ON ERROR)", true)]
    [InlineData("JSON_EXISTS('{}', '(($x < $y) is unknown)?(@ == false)' PASSING '2025-06-04'::DATE AS x, '2025-06-04 02:03:04'::TIMESTAMP AS y)", true)]
    [InlineData("JSON_QUERY('{}', '($x == $y) is unknown' PASSING '02:03'::TIME AS x, '2025-06-04'::DATE AS y RETURNING TEXT)", "true")]
    [InlineData("JSON_QUERY('{}', '$x == $y' PASSING '2025-06-04 02:03:04+02:00'::TIMESTAMPTZ AS x, '2025-06-04 00:03:04'::TIMESTAMP AS y RETURNING TEXT)", "true")]
    [InlineData("JSON_QUERY('{}', '$x == $y' PASSING '2025-06-04 02:03:04+02:00'::TIMESTAMPTZ AS x, JSON_VALUE('{}', '$z' PASSING '2025-06-04 02:03:04+02:00'::TIMESTAMPTZ AS z RETURNING TIMESTAMPTZ) AS y RETURNING TEXT)", "true")]
    [InlineData("JSON_QUERY('{}', '$x == \"2025-06-04\"' PASSING '2025-06-04'::DATE AS x RETURNING TEXT)", "null")]
    [InlineData("JSON_VALUE(NULL, '$x' PASSING (1 / 0) AS x ERROR ON ERROR)", null)]
    [InlineData("JSON_EXISTS('{}', '$' PASSING 'x'::CHAR(3) AS unused ERROR ON ERROR)", true)]
    [InlineData("JSON_QUERY('{}', '$x > $y' PASSING ('a' COLLATE case_insensitive) AS x, 'A' AS y RETURNING TEXT)", "true")]
    public void Evaluate_PassingAndBehavior_ShouldSelectTheCorrectBranch(string expression, object? expected)
        => Evaluate(expression).ShouldBe(expected);

    [Theory(DisplayName = "Cohesion Test [Sql] - SQL/JSON: hard refusals bypass ON ERROR and filter unknown")]
    [InlineData("JSON_EXISTS('[1]', '$[*]?(@ == $missing)' TRUE ON ERROR)", "CS01052")]
    [InlineData("JSON_EXISTS('[1]', 'strict $[*]?((@ == $missing) is unknown)' TRUE ON ERROR)", "CS01052")]
    [InlineData("JSON_VALUE('{}', '$X' PASSING 1 AS X DEFAULT 'error' ON ERROR)", "CS01052")]
    [InlineData("JSON_EXISTS('{}', '$x' PASSING 'x'::CHAR(3) AS x TRUE ON ERROR)", "CS02093")]
    [InlineData("JSON_EXISTS('{}', '$x' PASSING 'Infinity'::DOUBLE PRECISION AS x TRUE ON ERROR)", "CS02093")]
    [InlineData("JSON_EXISTS('{}', '$x' PASSING (1 / 0) AS x TRUE ON ERROR)", "CS02001")]
    [InlineData("JSON_VALUE('{}', '$.type(0)' NULL ON ERROR)", "CS02081")]
    [InlineData("JSON_QUERY('{}', '$.**{}' NULL ON ERROR)", "CS02081")]
    public void Evaluate_RefusedPathOrValue_ShouldRetainItsCode(string expression, string code)
        => Should.Throw<DatabaseException>(() => Evaluate(expression)).Diagnostics[0].Code.ShouldBe(code);

    [Theory(DisplayName = "Cohesion Test [Sql] - SQL/JSON: predicate evaluation charges the shared work and memory cap")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Evaluate_FilterOrRegex_ShouldRefuseInsideExecution(bool regex, bool visitLimit)
    {
        string doc, path;
        long budget;
        if (regex)
        {
            string subject = "\"" + new string('a', visitLimit ? 2048 : 4000) + "\"";
            doc = "[" + string.Join(',', Enumerable.Repeat(subject, visitLimit ? 100 : 1)) + "]";
            path = """$[*]?(@ like_regex "^z{20}$")""";
            budget = visitLimit ? 64L * 1024 * 1024 : 62_000;
        }
        else
        {
            doc = "{\"l\":[" + string.Join(',', Enumerable.Repeat("1", 1100)) + "],\"r\":[" +
                string.Join(',', Enumerable.Repeat("2", 1100)) + "]}";
            path = "$?(@.l[*] == @.r[*])";
            budget = visitLimit ? 64L * 1024 * 1024 : 72_000;
        }
        var evaluator = new SqlExpressionEvaluator([], new Dictionary<string, object?> { ["doc"] = doc, ["path"] = path });
        var bound = evaluator.Bind(Parse("SELECT JSON_EXISTS(@doc, @path TRUE ON ERROR)"));
        var control = evaluator.Bind(Parse("SELECT JSON_EXISTS(@doc, '$' ERROR ON ERROR)"));
        using var work = new SqlJsonPathExecution(budget: budget);
        work.Enter();

        evaluator.Evaluate(control, []).ShouldBe(true);
        Should.Throw<SqlExecutionException>(() => evaluator.Evaluate(bound, [])).Diagnostics[0].Code.ShouldBe("CS05094");
        work.Reserved.ShouldBe(0);
        if (visitLimit) { work.Visits.ShouldBeGreaterThan(regex ? 800_000 : 900_000); }
        else if (regex) { work.Visits.ShouldBeInRange(100_000L, 500_000L); }
        else { work.Visits.ShouldBeLessThan(10_000); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - SQL/JSON: regex binding reuses its matcher and charges compilation to the statement")]
    public void Bind_RegexPath_ShouldUseTheStatementGrant()
    {
        var metrics = new SqlStatementMetrics();
        using (SqlJsonPathExecution.BeginPlanning(metrics, 64 * 1024, CancellationToken.None))
        {
            SqlJsonPath.Parse("$?(@ like_regex \"^abc$\")");
            SqlJsonPath.Parse("$?(@ like_regex \"^abc$\")");
        }
        using var cache = SqlJsonPathExecution.RegexCacheFor(metrics).ShouldNotBeNull();
        cache.Compilations.ShouldBe(1);
        cache.Hits.ShouldBe(1);

        using var planning = SqlJsonPathExecution.BeginPlanning(new SqlStatementMetrics(), 128, CancellationToken.None);
        Should.Throw<SqlExecutionException>(() => SqlJsonPath.Parse("$?(@ like_regex \"^abc$\")"))
            .Diagnostics[0].Code.ShouldBe("CS05067");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - SQL/JSON: PASSING evaluates each written argument in order, even with duplicate names")]
    public async Task Execute_PassingVolatileArguments_ShouldEvaluateOnceInOrderAsync()
    {
        var calls = new List<int>();
        var builder = SqlDatabaseEngine.CreateBuilder("passing-order");
        builder.Functions.Add(SqlScalarFunction.Create<int, int>("mark_arg", value => { calls.Add(value); return value; }, SqlFunctionVolatility.Volatile));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE t(doc JSON)");
        await SqlPredicateExecutionTests.ExecuteAsync(session, "INSERT INTO t VALUES (NULL), ('[1,2,3,4]')");

        var rows = await SqlPredicateExecutionTests.RowsAsync(session, """
            SELECT JSON_QUERY(doc, '$[*]?(@ == $x || @ == $y)' PASSING mark_arg(1) AS x,
                (SELECT mark_arg(2) WHERE t.doc IS NOT NULL) AS y, mark_arg(3) AS x RETURNING TEXT WITH WRAPPER)
            FROM t ORDER BY doc IS NOT NULL
            """);
        rows.Select(row => row[0]).ShouldBe(new object?[] { null, "[1, 2]" });
        calls.ShouldBe(new[] { 1, 2, 3 });
        (await SqlPredicateExecutionTests.RowsAsync(session, """
            SELECT JSON_EXISTS(NULL, '$x' PASSING (SELECT mark_arg(8)) AS x),
                JSON_VALUE('{}', '$x + $y' PASSING mark_arg(4) AS x, (SELECT mark_arg(5)) AS y RETURNING INT)
            """)).ShouldHaveSingleItem().ShouldBe(new object?[] { null, 9 });
        (await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.RowsAsync(session, """
            SELECT JSON_EXISTS('invalid JSON', '$x' PASSING (SELECT mark_arg(4) WHERE t.doc IS NOT NULL) AS x)
            FROM t WHERE doc IS NOT NULL
            """))).Diagnostics[0].Code.ShouldBe("CS02078");
        calls.ShouldBe(new[] { 1, 2, 3, 4, 5 });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - SQL/JSON: path and PASSING definitions survive reopening and keep volatility restrictions")]
    public async Task Open_PersistedPassing_ShouldRoundTripAsync()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        const string predicate = """JSON_EXISTS(doc, '$[*]?(@ == $"Target")' PASSING target AS "Target")""";
        string?[] storedDefinitions;
        await using (var engine = SqlDatabaseEngine.Create("jsonpath", new() { StorageStrategy = storage }))
        {
            var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await SqlPredicateExecutionTests.ExecuteAsync(session, """
                CREATE FUNCTION pick_value(d JSON, n INT) RETURNS INT IMMUTABLE
                RETURN JSON_VALUE(d, '$[*]?(@ == $n)' PASSING n AS n RETURNING INT)
                """);
            await SqlPredicateExecutionTests.ExecuteAsync(session, $$"""
                CREATE TABLE j(
                    target INT DEFAULT JSON_VALUE('{}', '$x + 1' PASSING 1 AS x RETURNING INT),
                    doc JSON DEFAULT '[1,2,3]',
                    picked INT GENERATED ALWAYS AS (JSON_VALUE(doc, '$[*]?(@ == $"Target")' PASSING target AS "Target" RETURNING INT)) STORED,
                    CHECK ({{predicate}}))
                """);
            await SqlPredicateExecutionTests.ExecuteAsync(session, $"CREATE INDEX j_partial ON j(target) WHERE {predicate}");
            await SqlPredicateExecutionTests.ExecuteAsync(session, """
                CREATE VIEW j_view AS SELECT picked, pick_value(doc, target) AS via_function,
                    JSON_QUERY(doc, '$[*]?(@ >= $n)' PASSING target AS n RETURNING TEXT WITH WRAPPER) AS matched
                FROM j
                """);
            await SqlPredicateExecutionTests.ExecuteAsync(session, "INSERT INTO j DEFAULT VALUES");
            storedDefinitions = Definitions(database);
            storedDefinitions.ShouldAllBe(definition => definition != null && definition.Contains(" PASSING ", StringComparison.Ordinal));
            await SqlPredicateExecutionTests.ExecuteAsync(session, """
                CREATE FUNCTION passing_stable() RETURNS INT STABLE RETURN 2
                """);
            (await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.RowsAsync(session, """
                CREATE INDEX j_bad ON j(target) WHERE JSON_EXISTS(doc, '$x' PASSING passing_stable() AS x)
                """))).Diagnostics[0].Code.ShouldBe("CS05091");
            await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.RowsAsync(session, """
                CREATE TABLE no_generation(n INT GENERATED ALWAYS AS
                    (JSON_VALUE('{}','$x' PASSING passing_stable() AS x RETURNING INT)) STORED)
                """));
        }

        await using var reopened = SqlDatabaseEngine.Create("jsonpath", new() { StorageStrategy = storage.CaptureDurableImages() });
        var restored = await reopened.OpenDatabaseAsync("db", CancellationToken.None);
        await using var reader = await restored.CreateSessionAsync(CancellationToken.None);
        Definitions(restored).ShouldBe(storedDefinitions);
        await SqlPredicateExecutionTests.ExecuteAsync(reader, "INSERT INTO j DEFAULT VALUES");
        (await SqlPredicateExecutionTests.RowsAsync(reader, "SELECT * FROM j_view")).ShouldAllBe(
            row => Equals(row[0], 2) && Equals(row[1], 2) && Equals(row[2], "[2, 3]"));
        (await SqlPredicateExecutionTests.RowsAsync(reader, $"SELECT picked FROM j WHERE target=2 AND {predicate}")).Count.ShouldBe(2);
        await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.RowsAsync(reader, "INSERT INTO j VALUES (9, '[1,2,3]')"));

        static string?[] Definitions(SqlDatabase database)
        {
            var table = database.Catalog.Tables.Single();
            return [
                table.FindColumn("target")!.DefaultLiteral,
                table.FindColumn("picked")!.GenerationExpression,
                table.Constraints.Single().CheckExpression,
                database.Catalog.GetIndexes(table.ObjectId).Single().Predicate,
                database.Catalog.Views.Single().Definition,
                database.Catalog.Functions.Single(function => function.Name == "pick_value").Body,
            ];
        }
    }

    private static object? Evaluate(string expression) => new SqlExpressionEvaluator([], null).Evaluate(Parse("SELECT " + expression), []);

    private static SqlExpression Parse(string source)
    {
        var statement = new SqlQueryParser().Parse(source + ";").ShouldBeOfType<SqlQueryStatement>();
        statement.Diagnostics.Select(diagnostic => diagnostic.Message).ShouldBeEmpty();
        return statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>().Columns[0].Expression;
    }
}
