using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlJsonPathMethodsTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - SQL/JSON: method and descent refusals carry codes")]
    [InlineData("""JSON_VALUE('"2024-01-01"', '$.datetime("YYYY-MM-DD")')""", "CS02081")]
    [InlineData("""JSON_EXISTS('{}', '$.**{2147483648}' TRUE ON ERROR)""", "CS02084")]
    [InlineData("""JSON_VALUE('2e-324', '$.double()' ERROR ON ERROR)""", "CS02084")]
    [InlineData("""JSON_VALUE('"1e131072"', '$.number()' ERROR ON ERROR)""", "CS02084")]
    [InlineData("""JSON_VALUE('"1e-16384"', '$.number()' ERROR ON ERROR)""", "CS02084")]
    [InlineData("""JSON_VALUE('1', 'strict $.size()' ERROR ON ERROR)""", "CS02082")]
    [InlineData("""JSON_QUERY('[]', 'strict $.keyvalue()' ERROR ON ERROR)""", "CS02082")]
    [InlineData("""JSON_VALUE('"NaN"', '$.double()' ERROR ON ERROR)""", "CS05093")]
    [InlineData("""JSON_VALUE('"bad"', '$.datetime()' ERROR ON ERROR)""", "CS02094")]
    [InlineData("""JSON_QUERY('"-4714-11-23T23:30:00-01"', '$.datetime()' ERROR ON ERROR)""", "CS02094")]
    [InlineData("""JSON_EXISTS('["2024-01-01"]', '$[*]?((@.datetime() == "2024-01-01T00:00:00+00".datetime()) is unknown)' TRUE ON ERROR)""", "CS02095")]
    [InlineData("""JSON_QUERY('{}', '"12:00:00".datetime() == "12:00:00+00".datetime()' ERROR ON ERROR)""", "CS02095")]
    [InlineData("""JSON_VALUE('"2023-08-15T12:34:56+05:30"', '$.time_tz()' DEFAULT 'fallback' ON ERROR)""", "CS02095")]
    [InlineData("""JSON_VALUE('[]', '$.**{1}.type()' ERROR ON EMPTY)""", "CS02083")]
    public void Evaluate_InvalidMethodOrLevel_ShouldReportCode(string expression, string code)
        => Should.Throw<DatabaseException>(() => Evaluate(expression)).Diagnostics[0].Code.ShouldBe(code);

    [Theory(DisplayName = "Cohesion Test [Sql] - SQL/JSON: PASSING and method operands use path item types")]
    [InlineData("""JSON_VALUE('{}', '($n * -1).abs().integer()' PASSING 42 AS n RETURNING INT ERROR ON ERROR)""", 42)]
    [InlineData("""JSON_QUERY('{}', 'strict $doc.**{1 to 2}?(@.type() == "number" && @.abs() == $raw.number()).abs()' PASSING '{"a":[-3,4]}'::JSON AS doc, '"3"'::JSONB AS raw RETURNING TEXT WITH WRAPPER ERROR ON ERROR)""", "[3]")]
    [InlineData("""JSON_QUERY('{}', '$v[*].number()' PASSING '["001.50", 2]'::JSONB AS v RETURNING TEXT WITH WRAPPER ERROR ON ERROR)""", "[1.50, 2]")]
    [InlineData("""JSON_QUERY('{}', '$v.type()' PASSING '2024-01-01'::DATE AS v RETURNING TEXT ERROR ON ERROR)""", "\"date\"")]
    [InlineData("""JSON_QUERY('{}', '$v == "2024-01-01T00:00:00".datetime()' PASSING '2024-01-01'::DATE AS v RETURNING TEXT ERROR ON ERROR)""", "true")]
    [InlineData("""JSON_VALUE('{"size":7,"double":8}', '$.size + $."double"' RETURNING INT ERROR ON ERROR)""", 15)]
    [InlineData("""JSON_VALUE('[-2,1]', '$.SIZE().TYPE()' ERROR ON ERROR)""", "number")]
    [InlineData("""JSON_QUERY('["bad","2024-01-01"]', '$[*]?((@.datetime() < "2025-01-01".datetime()) is unknown)' RETURNING TEXT WITH WRAPPER ERROR ON ERROR)""", "[\"bad\"]")]
    [InlineData("""JSON_VALUE('"bad"', '$.datetime()' DEFAULT 'fallback' ON ERROR)""", "fallback")]
    [InlineData("""JSON_VALUE('"-4714-11-23T23:30:00-01"', '$.datetime().type()' ERROR ON ERROR)""", "timestamp with time zone")]
    [InlineData("""JSON_VALUE('"-4714-11-23T23:30:00-01"', '$.datetime()' ERROR ON ERROR)""", "4714-11-24 00:30:00+00 BC")]
    [InlineData("""JSON_VALUE('"2024-01-01T01:00:00+01"', '$.datetime()' RETURNING JSON ERROR ON ERROR)""", "\"2024-01-01T01:00:00+01:00\"")]
    public void Evaluate_MethodChainsAndVariables_ShouldPreserveKinds(string expression, object expected)
        => Evaluate(expression).ShouldBe(expected);

    [Fact(DisplayName = "Cohesion Test [Sql] - SQL/JSON: exact number inputs reach the JSONB digit and scale limits")]
    public void Evaluate_NumberMethod_ShouldReachJsonbBounds()
    {
        var magnitude = (string)Evaluate("""JSON_VALUE('"1e131071"', '$.number()' ERROR ON ERROR)""")!;
        var scale = (string)Evaluate("""JSON_VALUE('"1e-16383"', '$.number()' ERROR ON ERROR)""")!;
        magnitude.Length.ShouldBe(131072);
        magnitude[0].ShouldBe('1');
        magnitude.AsSpan(1).ContainsAnyExcept('0').ShouldBeFalse();
        scale.Length.ShouldBe(16385);
        scale.ShouldStartWith("0.");
        scale[^1].ShouldBe('1');
        scale.AsSpan(2, scale.Length - 3).ContainsAnyExcept('0').ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - SQL/JSON: keyvalue ids identify objects within a call")]
    public void Evaluate_KeyValueIds_ShouldIdentifyObjectInstances()
    {
        const string expression = """JSON_QUERY('[{"x":1,"y":2},{"x":1,"y":2}]', 'strict $[0,0,1].keyvalue().id' RETURNING TEXT WITH WRAPPER ERROR ON ERROR)""";
        var ids = JsonElement.Parse((string)Evaluate(expression)!).EnumerateArray().Select(id => id.GetInt64()).ToArray();
        ids.Length.ShouldBe(6);
        ids[..4].ShouldAllBe(id => id == ids[0]);
        ids[4].ShouldBe(ids[5]);
        ids[4].ShouldNotBe(ids[0]);

        Evaluate("""
            JSON_EXISTS('{"a":1}', 'strict $?(@.keyvalue().id == $.keyvalue().id
              && @.keyvalue().id != $v.keyvalue().id && $v.keyvalue().id == $v.keyvalue().id)'
              PASSING '{"a":1}'::JSONB AS v ERROR ON ERROR)
            """).ShouldBe(true);
        string generated = (string)Evaluate("""
            JSON_QUERY('{"a":1,"b":2}', '$.keyvalue().keyvalue()?(@.key == "key").id'
              RETURNING TEXT WITH WRAPPER ERROR ON ERROR)
            """)!;
        JsonElement.Parse(generated).EnumerateArray().Select(id => id.GetInt64()).Distinct().Count().ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - SQL/JSON: descent charges visits outside the requested levels")]
    public void Evaluate_Descent_ShouldStopAtTheVisitLimit()
    {
        using var work = new SqlJsonPathExecution();
        work.Enter();
        // The document alone takes 600,001 visits. The path selects nothing, but it looks at each element.
        var parameters = new Dictionary<string, object?> { ["doc"] = "[" + string.Join(",", Enumerable.Repeat("0", 600_000)) + "]" };

        Should.Throw<DatabaseException>(() => SqlJsonEvaluationLimitTests.Evaluate("JSON_EXISTS(@doc, '$.**{9}' TRUE ON ERROR)", parameters))
            .Diagnostics[0].Code.ShouldBe("CS05094");
        work.Visits.ShouldBe(SqlJsonPathExecution.EvaluationVisitLimit);
        work.Reserved.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - SQL/JSON: method and descent definitions survive reopening")]
    public async Task Open_PersistedMethodsAndDescent_ShouldRoundTripAsync()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        const string match = """strict $.**{1 to last}?(@.type() == "number" && @.abs() == $n)""";
        const string predicate = $"JSON_EXISTS(doc, '{match}' PASSING target AS n ERROR ON ERROR)";
        string?[] definitions;
        await using (var engine = SqlDatabaseEngine.Create("jsonmethods", new() { StorageStrategy = storage }))
        {
            var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await SqlPredicateExecutionTests.ExecuteAsync(session, $"""
                CREATE FUNCTION magnitude(d JSON, n INT) RETURNS INT IMMUTABLE
                RETURN JSON_VALUE(d, '{match}.abs().integer()' PASSING n AS n RETURNING INT ERROR ON ERROR)
                """);
            await SqlPredicateExecutionTests.ExecuteAsync(session, $$"""
                CREATE TABLE j(
                    target INT DEFAULT JSON_VALUE('{}', '($n * -1).abs().integer()' PASSING 2 AS n RETURNING INT ERROR ON ERROR),
                    doc JSON DEFAULT '{"a":[-2,3]}',
                    picked INT GENERATED ALWAYS AS
                        (JSON_VALUE(doc, '{{match}}.abs().integer()' PASSING target AS n RETURNING INT ERROR ON ERROR)) STORED,
                    CHECK ({{predicate}}))
                """);
            await SqlPredicateExecutionTests.ExecuteAsync(session, $"CREATE INDEX j_partial ON j(target) WHERE {predicate}");
            await SqlPredicateExecutionTests.ExecuteAsync(session, """
                CREATE VIEW j_view AS SELECT target, picked, magnitude(doc, target) AS via_function,
                    JSON_QUERY(doc, '$.**{last}.abs().ceiling()' RETURNING TEXT WITH WRAPPER ERROR ON ERROR) AS leaves
                FROM j
                """);
            await SqlPredicateExecutionTests.ExecuteAsync(session, "INSERT INTO j DEFAULT VALUES");
            definitions = Definitions(database);
            definitions.ShouldAllBe(definition => definition != null && definition.Contains('('));
        }

        await using var reopened = SqlDatabaseEngine.Create("jsonmethods", new() { StorageStrategy = storage.CaptureDurableImages() });
        var restored = await reopened.OpenDatabaseAsync("db", CancellationToken.None);
        await using var reader = await restored.CreateSessionAsync(CancellationToken.None);
        Definitions(restored).ShouldBe(definitions);
        await SqlPredicateExecutionTests.ExecuteAsync(reader, "INSERT INTO j DEFAULT VALUES");
        var rows = await SqlPredicateExecutionTests.RowsAsync(reader, "SELECT * FROM j_view");
        rows.Count.ShouldBe(2);
        rows.ShouldAllBe(row => Equals(row[0], 2) && Equals(row[1], 2) && Equals(row[2], 2) && Equals(row[3], "[2, 3]"));
        (await SqlPredicateExecutionTests.RowsAsync(reader, $"SELECT picked FROM j WHERE target=2 AND {predicate}")).Count.ShouldBe(2);
        await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.RowsAsync(reader, "INSERT INTO j(target) VALUES(9)"));

        static string?[] Definitions(SqlDatabase database)
        {
            var table = database.Catalog.Tables.Single();
            return [
                table.FindColumn("target")!.DefaultLiteral,
                table.FindColumn("picked")!.GenerationExpression,
                table.Constraints.Single().CheckExpression,
                database.Catalog.GetIndexes(table.ObjectId).Single().Predicate,
                database.Catalog.Views.Single().Definition,
                database.Catalog.Functions.Single(function => function.Name == "magnitude").Body,
            ];
        }
    }

    internal static object? Evaluate(string expression)
    {
        var statement = new SqlQueryParser().Parse("SELECT " + expression + ";").ShouldBeOfType<SqlQueryStatement>();
        statement.Diagnostics.Select(diagnostic => diagnostic.Message).ShouldBeEmpty();
        var column = statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>().Columns[0].Expression;
        return new SqlExpressionEvaluator([], null).Evaluate(column, []);
    }

    internal static string Quote(string text) => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";
}
