using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlJsonbOperatorTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - JSONB operator definitions keep canonical SQL across reopen")]
    public async Task OpenAsync_JsonbOperatorDefinitions_ShouldPersistAndExecuteAsync()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        string?[] definitions;
        await using (var engine = SqlDatabaseEngine.Create("jsonb-operators", new() { StorageStrategy = storage }))
        {
            var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await SqlPredicateExecutionTests.ExecuteAsync(session, """
                CREATE TABLE docs(
                    id INT PRIMARY KEY,
                    doc JSONB DEFAULT '{"b":2,"a":1}',
                    required JSONB DEFAULT '{"a":1}',
                    keys JSONB DEFAULT '["a"]',
                    mark BOOLEAN DEFAULT (JSONB '{"a":1}'?'a'),
                    all_keys BOOLEAN GENERATED ALWAYS AS (doc?&keys) STORED,
                    any_key BOOLEAN GENERATED ALWAYS AS (doc?|keys) VIRTUAL,
                    CONSTRAINT admitted CHECK (doc?'a' AND doc@>required AND required <@ doc AND doc?|keys AND doc?&keys))
                """);
            await SqlPredicateExecutionTests.ExecuteAsync(session, """
                CREATE FUNCTION has_required(needle JSONB, document JSONB) RETURNS BOOLEAN IMMUTABLE
                    RETURN needle <@ document
                """);
            await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE needles (required JSONB)");
            await SqlPredicateExecutionTests.ExecuteAsync(session, """INSERT INTO needles VALUES ('{"a":1.0}'), ('{"missing":1}')""");
            await SqlPredicateExecutionTests.ExecuteAsync(session, """CREATE INDEX marked_docs ON docs(mark) WHERE doc@>JSONB '{"a":1}'""");
            await SqlPredicateExecutionTests.ExecuteAsync(session, """
                CREATE VIEW doc_matches AS
                    SELECT d.id, d.mark, d.all_keys, d.any_key, has_required(n.required, d.doc) AS via_function,
                           d.doc?'a' AS has_key
                    FROM docs AS d JOIN needles AS n ON d.doc@>n.required
                    WHERE n.required <@ d.doc
                """);
            await SqlPredicateExecutionTests.ExecuteAsync(session, "INSERT INTO docs(id) VALUES (1)");
            definitions = Definitions(database);
            definitions[0].ShouldContain(" ? 'a'", Case.Sensitive);
            definitions[1].ShouldBe("doc ?& keys");
            definitions[2].ShouldBe("doc ?| keys");
            definitions[3].ShouldContain("doc @> required AND required <@ doc", Case.Sensitive);
            definitions[4].ShouldBe("doc @> CAST('{\"a\":1}' AS JSONB)");
            definitions[5].ShouldContain("d.doc @> n.required", Case.Sensitive);
            definitions[6].ShouldBe("needle <@ document");
            (await SqlPredicateExecutionTests.RowsAsync(session, "SELECT * FROM doc_matches"))
                .ShouldBe(new object?[][] { [1, true, true, true, true, true] });
        }

        await using var reopened = SqlDatabaseEngine.Create("jsonb-operators", new() { StorageStrategy = storage.CaptureDurableImages() });
        var restored = await reopened.OpenDatabaseAsync("db", CancellationToken.None);
        await using var reader = await restored.CreateSessionAsync(CancellationToken.None);

        Definitions(restored).ShouldBe(definitions);
        await SqlPredicateExecutionTests.ExecuteAsync(reader, "INSERT INTO docs(id) VALUES (2)");
        (await SqlPredicateExecutionTests.RowsAsync(reader, "SELECT * FROM doc_matches ORDER BY id")).ShouldBe(new object?[][]
        {
            [1, true, true, true, true, true],
            [2, true, true, true, true, true],
        });
        (await SqlPredicateExecutionTests.RowsAsync(reader, """SELECT id FROM docs WHERE mark=TRUE AND doc @> JSONB '{"a":1}' ORDER BY id"""))
            .ShouldBe(new object?[][] { [1], [2] });
        var failure = await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.ExecuteAsync(reader,
            """INSERT INTO docs(id, doc) VALUES (3, '{"b":2}')"""));
        failure.Diagnostics[0].Code.ShouldBe("CS03038");

        static string?[] Definitions(SqlDatabase database)
        {
            var table = database.Catalog.Tables.Single(table => table.Name == "docs");
            return [
                table.FindColumn("mark")!.DefaultLiteral,
                table.FindColumn("all_keys")!.GenerationExpression,
                table.FindColumn("any_key")!.GenerationExpression,
                table.Constraints.Single(constraint => constraint.CheckExpression is not null).CheckExpression,
                database.Catalog.GetIndexes(table.ObjectId).Single(index => index.Name == "marked_docs").Predicate,
                database.Catalog.Views.Single().Definition,
                database.Catalog.Functions.Single(function => function.Name == "has_required").Body,
            ];
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A JSONB partial-index predicate requires an identical restriction")]
    public async Task ExecuteAsync_ContainmentPartialIndex_ShouldRequireIdentityAndASeekKeyAsync()
    {
        await using var engine = SqlDatabaseEngine.Create("jsonb-proof", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE items (id INT, doc JSONB)");
        await SqlPredicateExecutionTests.ExecuteAsync(session, """
            INSERT INTO items VALUES (1, '{"a":1,"b":2}'), (2, '{"a":1}'), (3, '{"b":2}')
            """);
        await SqlPredicateExecutionTests.ExecuteAsync(session, """CREATE INDEX item_partial ON items(id) WHERE doc @> JSONB '{"a":1}'""");

        const string identical = """SELECT id FROM items WHERE id=1 AND doc @> JSONB '{"a":1}'""";
        (await SqlPredicateExecutionTests.RowsAsync(session, identical)).ShouldBe(new object?[][] { [1] });
        session.LastStatementMetrics!.AccessPath.ShouldBe("seek:item_partial");
        var plan = await SqlPredicateExecutionTests.RowsAsync(session, "EXPLAIN " + identical);
        var rendered = string.Join(" ", plan.SelectMany(row => row));
        rendered.ShouldContain("implied_by=", Case.Sensitive);
        rendered.ShouldContain("doc @>", Case.Sensitive);

        foreach (string restriction in new[] { """doc @> JSONB '{"a":1,"b":2}'""", """JSONB '{"a":1}' <@ doc""" })
        {
            (await SqlPredicateExecutionTests.RowsAsync(session, $"SELECT id FROM items WHERE id=1 AND {restriction}"))
                .ShouldBe(new object?[][] { [1] });
            session.LastStatementMetrics!.AccessPath.ShouldNotBe("seek:item_partial", restriction);
        }
        (await SqlPredicateExecutionTests.RowsAsync(session, """SELECT id FROM items WHERE doc @> JSONB '{"a":1}'"""))
            .ShouldBe(new object?[][] { [1], [2] }, ignoreOrder: true);
        session.LastStatementMetrics!.AccessPath.ShouldNotBe("seek:item_partial", "No independent seek key is present");

        const string parameterized = "SELECT id FROM items WHERE id=1 AND doc @> CAST(@needle AS JSONB)";
        foreach (var (needle, count) in new[] { ("""{"a":1}""", 1), ("""{"a":9}""", 0), ("""{"b":2}""", 1) })
        {
            await using var result = (await session.ExecuteAsync(parameterized, new Dictionary<string, object?> { ["needle"] = needle },
                CancellationToken.None)).ShouldBeAssignableTo<DatabaseResultSet>();
            int observed = 0;
            await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { row.GetValue(0).ShouldBe(1); observed++; }
            observed.ShouldBe(count);
            session.LastStatementMetrics!.AccessPath.ShouldNotBe("seek:item_partial", needle);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A parameterized JSONB operator cannot become an ordinary seek bound")]
    public async Task ExecuteAsync_ContainmentInsideSeekComparand_ShouldEvaluateAsResidualAsync()
    {
        await using var engine = SqlDatabaseEngine.Create("jsonb-residual", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE flags (flag BOOLEAN, marker INT)");
        await SqlPredicateExecutionTests.ExecuteAsync(session, "INSERT INTO flags VALUES (TRUE,1), (FALSE,2)");
        await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE INDEX flag_lookup ON flags(flag)");
        await SqlPredicateExecutionTests.ExecuteAsync(session, """
            CREATE FUNCTION contains_item(doc TEXT) RETURNS BOOLEAN IMMUTABLE
                RETURN CAST(doc AS JSONB) @> JSONB '{"a":1}'
            """);
        await SqlPredicateExecutionTests.ExecuteAsync(session, """
            CREATE FUNCTION matches_item(doc TEXT) RETURNS BOOLEAN IMMUTABLE RETURN contains_item(doc)
            """);
        string[] comparands = ["""CAST(@doc AS JSONB) @> JSONB '{"a":1}'""", "matches_item(@doc)"];

        foreach (string comparand in comparands)
        {
            string sql = $"SELECT marker FROM flags WHERE flag = ({comparand})";
            foreach (var (document, marker) in new[] { ("""{"a":1,"b":2}""", 1), ("""{"a":2}""", 2) })
            {
                await using var result = (await session.ExecuteAsync(sql, new Dictionary<string, object?> { ["doc"] = document },
                    CancellationToken.None)).ShouldBeAssignableTo<DatabaseResultSet>();
                var markers = new List<object?>();
                await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { markers.Add(row.GetValue(0)); }
                markers.ShouldHaveSingleItem().ShouldBe(marker);
                session.LastStatementMetrics!.AccessPath.ShouldNotBe("seek:flag_lookup", comparand);
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - JSONB operators retain coded syntax, cast and type refusals")]
    [InlineData("SELECT JSONB '{}' @> ?", "CS00003")]
    [InlineData("SELECT JSONB '{}' ?| ARRAY[1]", "CS02055")]
    [InlineData("SELECT JSONB '{}' @> @missing", "CS01020")]
    [InlineData("SELECT JSONB '{}' @> 'broken'::JSONB", "CS02022")]
    [InlineData("SELECT JSONB '{}' @> JSONB '1e131072'", "CS02084")]
    [InlineData("SELECT j @> CAST('{}' AS JSON) FROM empty_docs", "CS02055")]
    [InlineData("SELECT CAST('{}' AS JSON) <@ j FROM empty_docs", "CS02055")]
    [InlineData("SELECT '{}' @> JSONB '{}'", "CS02055")]
    [InlineData("SELECT JSONB '{}' <@ '{}'", "CS02055")]
    [InlineData("SELECT '[]' ? 'a'", "CS02055")]
    [InlineData("SELECT JSONB '{}' ? CAST(NULL AS INTEGER)", "CS02055")]
    [InlineData("SELECT JSONB '{}' ? JSONB '\"a\"'", "CS02055")]
    [InlineData("SELECT JSONB '{}' ?| '[\"a\"]'", "CS02055")]
    [InlineData("SELECT JSONB '{}' ?& JSONB '{}'", "CS02055")]
    [InlineData("SELECT JSONB '{}' ?| JSONB 'null'", "CS02055")]
    [InlineData("SELECT JSONB '{\"a\":1}' ?| JSONB '[\"a\",1]'", "CS02055")]
    [InlineData("SELECT JSONB '{}' ?& JSONB '[\"missing\",[\"a\"]]'", "CS02055")]
    public async Task ExecuteAsync_InvalidOperatorInput_ShouldReturnCodeAsync(string sql, string code)
    {
        await using var engine = SqlDatabaseEngine.Create("jsonb-refusals", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE empty_docs(j JSONB)");

        var failure = await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.RowsAsync(session, sql));

        failure.Diagnostics[0].Code.ShouldBe(code);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - JSONB existence compares decoded spelling independently of text collation")]
    public void Evaluate_ExistenceWithCollationAndChar_ShouldCompareOrdinally()
    {
        SqlJsonPathMethodsTests.Evaluate("""JSONB '{"a":1}' ? ('A' COLLATE case_insensitive)""").ShouldBe(false);
        SqlJsonPathMethodsTests.Evaluate("""JSONB '{"a":1}' ? CAST('a' AS CHAR(3))""").ShouldBe(true);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - JSONB key operators accept text arrays")]
    [InlineData("JSONB '{}' ?| ARRAY['a']", false)]
    [InlineData("JSONB '{}' ?& CAST('{}' AS TEXT[])", true)]
    [InlineData("JSONB '{\"a\":1}' ?& ARRAY['a',NULL]", true)]
    [InlineData("JSONB '{}' ?| NULL::TEXT[]", null)]
    public void Evaluate_TextArrayKeys_ShouldSkipNullElements(string sql, bool? expected)
    {
        SqlJsonPathMethodsTests.Evaluate(sql).ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - JSONB comparison reserves memory for its documents")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_OversizeContainment_ShouldRespectStatementMemoryAsync(bool values)
    {
        string document = "[" + string.Join(',', Enumerable.Repeat("1", 2_000)) + "]";
        await using var engine = SqlDatabaseEngine.Create("jsonb-memory", new() { StatementMemoryBudget = 32_768 });
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE docs(doc JSONB)");
        await SqlPredicateExecutionTests.ExecuteAsync(session, $"INSERT INTO docs VALUES ('{document}')");
        string sql = values ? $"SELECT ok FROM (VALUES (JSONB '{document}' @> JSONB '1')) AS v(ok)" : "SELECT doc @> JSONB '1' FROM docs";

        var failure = await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.RowsAsync(session, sql));

        failure.Diagnostics[0].Code.ShouldBe("CS05094");
        (await SqlPredicateExecutionTests.RowsAsync(session, "SELECT JSONB '[1]' @> JSONB '1'")).ShouldBe(new object?[][] { [true] });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - JSONB containment has one work limit for each comparison")]
    public async Task ExecuteAsync_RepeatedContainment_ShouldLimitEachComparisonAsync()
    {
        string expression = Containment(600);
        await using var engine = SqlDatabaseEngine.Create("jsonb-work", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        (await SqlPredicateExecutionTests.RowsAsync(session, $"SELECT ok FROM (VALUES ({expression}), ({expression})) AS v(ok)"))
            .ShouldBe(new object?[][] { [true], [true] });

        var failure = await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.RowsAsync(session,
            $"SELECT ok FROM (VALUES ({Containment(1_100)})) AS v(ok)"));

        failure.Diagnostics[0].Code.ShouldBe("CS05094");

        // Each element of the right side is compared with all elements of the left side.
        static string Containment(int count) => "JSONB '[" + string.Join(',', Enumerable.Repeat("1", count)) + ",2]' @> JSONB '[" +
            string.Join(',', Enumerable.Repeat("2", count)) + "]'";
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - JSONB containment honors cancellation in its execution scope")]
    public void Evaluate_CancelledContainment_ShouldObserveTheStatementToken()
    {
        SqlCatalogColumn[] columns = [new("doc", new(DatabaseType.JsonBinary)), new("required", new(DatabaseType.JsonBinary))];
        var evaluator = new SqlExpressionEvaluator(columns, null);
        var statement = new SqlQueryParser().Parse("SELECT doc @> required;").ShouldBeOfType<SqlQueryStatement>();
        var expression = evaluator.Bind(statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>().Columns[0].Expression);
        object?[] row = [SqlJsonbValue.Normalize("[1,2,3]"), SqlJsonbValue.Normalize("[2]")];
        using var source = new CancellationTokenSource();
        using var work = new SqlJsonPathExecution(cancellationToken: source.Token);
        work.Enter();

        source.Cancel();

        Should.Throw<OperationCanceledException>(() => evaluator.Evaluate(expression, row)).CancellationToken.ShouldBe(source.Token);
        work.Reserved.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - JSONB containment traverses the full admitted depth")]
    public void Evaluate_DeepContainment_ShouldRespectTheJsonbDepthLimit()
    {
        string prefix = new('[', 128), suffix = new(']', 128);

        SqlJsonPathMethodsTests.Evaluate($"JSONB '{prefix}1{suffix}' @> JSONB '{prefix}1.0{suffix}'").ShouldBe(true);
        Should.Throw<DatabaseException>(() => SqlJsonPathMethodsTests.Evaluate($"JSONB '[{prefix}1{suffix}]' @> JSONB '[]'"))
            .Diagnostics[0].Code.ShouldBe("CS02022");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - JSONB operators preserve the reader diagnostic and release work on invalid stored input")]
    public void Evaluate_InvalidStoredJsonb_ShouldReturnReaderCodeAndReleaseMemory()
    {
        var invalid = SqlJsonbValue.FromCanonical("["u8.ToArray());
        var candidate = SqlJsonbValue.Normalize("1");
        using var work = new SqlJsonPathExecution();

        var failure = Should.Throw<DatabaseException>(() =>
            SqlJsonbOperators.Evaluate(SqlBinaryOperator.Contains, invalid, candidate, null, work));

        failure.Diagnostics[0].Code.ShouldBe("CS02078");
        work.Reserved.ShouldBe(0);
    }
}
