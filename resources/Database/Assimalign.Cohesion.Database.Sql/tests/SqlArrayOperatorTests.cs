using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlArrayOperatorTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Array boundary conditions retain their specified results")]
    [InlineData("1 = ANY(ARRAY[]::INT[])", false)]
    [InlineData("ARRAY[NULL]::INT[] @> ARRAY[NULL]::INT[]", false)]
    [InlineData("((ARRAY[1,2,3])[1:2])::TEXT", "{1,2}")]
    [InlineData("array_length(ARRAY[]::INT[],1)", null)]
    [InlineData("array_remove(ARRAY[1,NULL,2],NULL)::TEXT", "{1,2}")]
    public void Evaluate_ArrayEdge_ShouldMatchPostgres(string expression, object? expected)
        => SqlJsonPathMethodsTests.Evaluate(expression).ShouldBe(expected);

    [Fact(DisplayName = "Cohesion Test [Sql] - Array expressions bind in queries and keep array result metadata")]
    public async Task ExecuteAsync_ArrayExpressions_ShouldBindAcrossQueryClauses()
    {
        await using var engine = SqlDatabaseEngine.Create("array-query", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE items (id INT, a INT[])");
        await ExecuteAsync(session, "INSERT INTO items VALUES (1,ARRAY[2,1]), (2,ARRAY[1,2]), (3,NULL), (4,ARRAY[2,4])");

        string sql = """
            SELECT x.a[1:1] || ARRAY[5] AS key, COUNT(*)
            FROM items x JOIN items y ON x.id = y.id AND x.a && y.a
            WHERE 2 = SOME (y.a) AND x.a @> ARRAY[2] AND 0 <> ALL (y.a)
            GROUP BY x.a[1:1] || ARRAY[5]
            ORDER BY key[1]
            """;
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);
        result.Columns[0].Type.ShouldBe(DatabaseType.Array);
        result.Columns[0].ElementType.ShouldBe(DatabaseType.Int32);
        var rows = new List<(int?[], long)>();
        await foreach (var row in result.GetRowsAsync())
        { rows.Add((row.GetValue(0).ShouldBeOfType<int?[]>(), row.GetInt64(1))); }
        rows.Count.ShouldBe(2);
        rows[0].Item1.ShouldBe(new int?[] { 1, 5 });
        rows[0].Item2.ShouldBe(1);
        rows[1].Item1.ShouldBe(new int?[] { 2, 5 });
        rows[1].Item2.ShouldBe(2);

        (await RowsAsync(session, "SELECT (SELECT a FROM items WHERE id=1)[2], (CASE WHEN TRUE THEN ARRAY[3] END)[1]"))
            .ShouldBe(new object?[][] { [1, 3] });
        (await RowsAsync(session, "SELECT 2 = ANY ((SELECT a FROM items WHERE id=1)[:])"))
            .ShouldBe(new object?[][] { [true] });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - An array parameter remains a residual over an indexed column")]
    public async Task ExecuteAsync_QuantifiedArray_ShouldUseEachParameterAtExecution()
    {
        await using var engine = SqlDatabaseEngine.Create("array-residual", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE numbers (n INT PRIMARY KEY)");
        await ExecuteAsync(session, "INSERT INTO numbers VALUES (1),(2),(3)");
        const string sql = "SELECT n FROM numbers WHERE n = ANY (@p) ORDER BY n";
        foreach (var (parameter, expected) in new (int?[]?, int[])[]
        {
            ([1, 3, null], [1, 3]), ([], []), ([null], []), (null, []), ([2, 2], [2]),
        })
        {
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql,
                new Dictionary<string, object?> { ["p"] = parameter });
            var values = new List<int>();
            await foreach (var row in result.GetRowsAsync()) { values.Add(row.GetInt32(0)); }
            values.ShouldBe(expected);
            session.LastStatementMetrics!.AccessPath.ShouldNotStartWith("seek:", Case.Sensitive);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Array predicates imply identical partial predicates only")]
    [InlineData("a @> ARRAY[1]", "a @> ARRAY[1,2]")]
    [InlineData("a <@ ARRAY[1,2,3]", "a <@ ARRAY[1,2]")]
    [InlineData("a && ARRAY[1,2]", "a && ARRAY[1]")]
    [InlineData("1 = ANY(a)", "1 = SOME(a)")]
    [InlineData("0 <> ALL(a)", "0 < ALL(a)")]
    [InlineData("a[1] = 1", "a[:1] = ARRAY[1]")]
    [InlineData("cardinality(a || ARRAY[3]) = 3", "cardinality(array_cat(a,ARRAY[3])) = 3")]
    public async Task ExecuteAsync_ArrayRestriction_ShouldUseOnlyIdenticalPartialIndex(string predicate, string different)
    {
        await using var engine = SqlDatabaseEngine.Create("array-index", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE items (id INT, a INT[])");
        await ExecuteAsync(session, "INSERT INTO items VALUES (1,ARRAY[1,2]), (2,NULL), (3,ARRAY[4,5])");
        await ExecuteAsync(session, $"CREATE INDEX limited ON items(id) WHERE {predicate}");

        foreach (var (restriction, matches) in new[] { (predicate, true), (different, false) })
        {
            string sql = $"SELECT id FROM items WHERE id=1 AND {restriction}";
            (await RowsAsync(session, sql)).ShouldBe(new object?[][] { [1] });
            (session.LastStatementMetrics!.AccessPath == "seek:limited").ShouldBe(matches);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A null-rejecting restriction can remove the null extension")]
    [InlineData("r.a @> l.a", "(r.a @> l.a) IS UNKNOWN")]
    [InlineData("r.a <@ l.a", "(r.a <@ l.a) IS UNKNOWN")]
    [InlineData("r.a && l.a", "(r.a && l.a) IS UNKNOWN")]
    [InlineData("r.n = ANY(l.a)", "(r.n = ANY(l.a)) IS UNKNOWN OR l.id=3")]
    [InlineData("r.n = SOME(l.a)", "(r.n = SOME(l.a)) IS UNKNOWN OR l.id=3")]
    [InlineData("l.n <> ALL(r.a)", "r.n <> ALL(l.a)")]
    [InlineData("(r.a || r.a) IS NOT NULL", "(r.a || l.a) IS NOT NULL")]
    [InlineData("r.a[1] IS NOT NULL", "r.a[1] IS NULL")]
    [InlineData("r.a[:] IS NOT NULL", "r.a[:] IS NULL")]
    [InlineData("l.doc ?| r.keys", "(l.doc ?| r.keys) IS UNKNOWN")]
    [InlineData("l.doc ?& r.keys", "(l.doc ?& r.keys) IS UNKNOWN")]
    public async Task ExecuteAsync_ArrayNullRejection_ShouldSimplifyOnlyTheRejectingShape(string strict, string nullable)
    {
        await using var engine = SqlDatabaseEngine.Create("array-outer-join", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE l (id INT, n INT, a INT[], doc JSONB)");
        await ExecuteAsync(session, "CREATE TABLE r (id INT, n INT, a INT[], keys TEXT[])");
        await ExecuteAsync(session, """INSERT INTO l VALUES (1,10,ARRAY[1],JSONB '{"a":1}'),(2,10,ARRAY[2],NULL),(3,10,'{}'::INT[],NULL)""");
        await ExecuteAsync(session, "INSERT INTO r VALUES (1,1,ARRAY[1],ARRAY['a'])");

        string Query(string predicate) => $"SELECT l.id FROM l LEFT JOIN r ON l.id=r.id WHERE {predicate} ORDER BY l.id";
        string Plan(object?[][] rows) => string.Join(" ", rows.SelectMany(row => row));
        var matched = await RowsAsync(session, Query(strict));
        var unmatched = await RowsAsync(session, Query(nullable));
        Plan((await RowsAsync(session, "EXPLAIN " + Query(strict))).ToArray()).ShouldContain("Inner", Case.Sensitive);
        Plan((await RowsAsync(session, "EXPLAIN " + Query(nullable))).ToArray()).ShouldContain("LeftOuter", Case.Sensitive);
        matched.ShouldBe(new object?[][] { [1] });
        unmatched.ShouldContain(row => Equals(row[0], 3));
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Array predicates and scalar SQL function bodies reopen from canonical SQL")]
    public async Task OpenAsync_ArrayExpressions_ShouldRetainCanonicalDefinitions()
    {
        string root = Path.Combine(Path.GetTempPath(), "array-operators-" + Guid.NewGuid().ToString("N"));
        string[] before;
        try
        {
            await using (var engine = SqlDatabaseEngine.Create("array-persisted", new() { RootPath = root }))
            {
                var database = await engine.CreateDatabaseAsync("db");
                await using var session = await database.CreateSessionAsync();
                await ExecuteAsync(session, "CREATE TABLE items (id INT, a INT[])");
                await ExecuteAsync(session, "CREATE FUNCTION picked(n INT) RETURNS BOOLEAN IMMUTABLE RETURN n = ANY ((ARRAY[1,2,3])[2:])");
                await ExecuteAsync(session, "CREATE INDEX limited ON items(id) WHERE picked(a[1]) AND a[:] @> ARRAY[2]");
                await ExecuteAsync(session, "INSERT INTO items VALUES (1,ARRAY[2,3]), (2,ARRAY[1])");
                before = Definitions(database);
            }
            await using var reopened = SqlDatabaseEngine.Create("array-persisted", new() { RootPath = root });
            var reloaded = await reopened.OpenDatabaseAsync("db");
            Definitions(reloaded).ShouldBe(before);
            await using var reader = await reloaded.CreateSessionAsync();
            (await RowsAsync(reader, "SELECT id FROM items WHERE id=1 AND picked(a[1]) AND a[:] @> ARRAY[2]"))
                .ShouldBe(new object?[][] { [1] });
            reader.LastStatementMetrics!.AccessPath.ShouldBe("seek:limited");
            await ExecuteAsync(reader, "UPDATE items SET a = array_prepend(4,a) WHERE id=1");
            (await RowsAsync(reader, "SELECT id FROM items WHERE id=1 AND picked(a[1]) AND a[:] @> ARRAY[2]")).ShouldBeEmpty();
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); } }

        static string[] Definitions(SqlDatabase database) =>
        [
            database.Catalog.Functions.Single(function => function.Name == "picked").Body,
            database.Catalog.GetIndexes(database.Catalog.Tables.Single().ObjectId).Single().Predicate!,
        ];
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Array refusals retain structured diagnostics")]
    [InlineData("SELECT (ARRAY[1])[1][1]", "CK00001")]
    [InlineData("SELECT ARRAY(SELECT ARRAY[1])", "CS02096")]
    [InlineData("SELECT '{}'::INT[][]", "CK00001")]
    [InlineData("SELECT ARRAY[1] || ARRAY[ARRAY[1]]", "CS02096")]
    [InlineData("SELECT '[0:1]={1,2}'::INT[] || 3", "CS02096")]
    [InlineData("SELECT (ARRAY[1])[TRUE]", "CS02055")]
    [InlineData("SELECT (ARRAY[1])[2147483648]", "CS02002")]
    [InlineData("SELECT (1)[1]", "CS02055")]
    [InlineData("SELECT 1 = ANY (2)", "CS02055")]
    [InlineData("SELECT 1 = ALL (ARRAY[TRUE])", "CS02055")]
    [InlineData("SELECT ARRAY[1] && ARRAY[1::BIGINT]", "CS02055")]
    [InlineData("SELECT ARRAY[1] @> JSONB '[1]'", "CS02055")]
    [InlineData("SELECT JSONB '[1]' <@ ARRAY[1]", "CS02055")]
    [InlineData("SELECT ARRAY[1] || TRUE", "CS02055")]
    [InlineData("SELECT array_append(ARRAY[1],ARRAY[2])", "CS02096")]
    [InlineData("SELECT array_position(ARRAY[1],1,NULL)", "CS02099")]
    [InlineData("SELECT array_remove(ARRAY[1])", "CS01006")]
    [InlineData("UPDATE items SET a[1] = 3", "CK00001")]
    [InlineData("CREATE TABLE guarded(a INT[] CHECK (1 = ANY (a)))", "CK00001")]
    [InlineData("CREATE TABLE guarded(n INT DEFAULT cardinality(string_to_array('a',',')))", "CK00001")]
    [InlineData("CREATE TABLE guarded(a INT[], n INT GENERATED ALWAYS AS (a[1]) STORED)", "CK00001")]
    [InlineData("CREATE VIEW array_view AS SELECT string_to_array('a',',') AS a", "CK00001")]
    [InlineData("CREATE FUNCTION new_array(n INT) RETURNS INT[] IMMUTABLE RETURN ARRAY[n] || 1", "CK00001")]
    public async Task ExecuteAsync_UnsupportedArrayExpression_ShouldReportExpectedCode(string sql, string code)
    {
        await using var engine = SqlDatabaseEngine.Create("array-refusals", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE items(a INT[])");
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            if (await session.ExecuteAsync(sql) is not DatabaseResultSet result) { return; }
            await using (result) { await foreach (var _ in result.GetRowsAsync()) { } }
        });
        failure.Diagnostics.Select(error => error.Code).ShouldContain(code);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Array results honor the statement byte and count limits")]
    [InlineData("cardinality(@a || @a)", 3000, 32768, "CS05067")]
    [InlineData("cardinality((@a)[:])", 3000, 32768, "CS05067")]
    [InlineData("cardinality(string_to_array(@s,NULL))", 65536, 16777216, "CK02007")]
    [InlineData("cardinality(@a || @a)", 32768, 16777216, "CK02007")]
    public async Task ExecuteAsync_ArrayResult_ShouldHonorTheSharedBudget(string expression, int size, int budget, string code)
    {
        await using var engine = SqlDatabaseEngine.Create("array-result-budget", new() { StatementMemoryBudget = budget });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            await using var result = (DatabaseResultSet)await session.ExecuteAsync("SELECT " + expression,
                expression.Contains("@s", StringComparison.Ordinal)
                    ? new Dictionary<string, object?> { ["s"] = new string('x', size) }
                    : new Dictionary<string, object?> { ["a"] = new int?[size] });
            await foreach (var _ in result.GetRowsAsync()) { }
        });
        failure.Diagnostics[0].Code.ShouldBe(code);
        (await RowsAsync(session, "SELECT cardinality(ARRAY[1] || ARRAY[2])")).ShouldBe(new object?[][] { [2] });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Array loops observe statement cancellation")]
    [InlineData("a @> a")]
    [InlineData("1 = ANY(a)")]
    [InlineData("a[:]")]
    [InlineData("array_remove(a,NULL)")]
    public void Evaluate_CancelledArrayWork_ShouldReleaseItsGrant(string sql)
    {
        var element = new DatabaseTypeInfo(DatabaseType.Int32);
        var column = new SqlCatalogColumn("a", new(DatabaseType.Array, elementType: element));
        var evaluator = new SqlExpressionEvaluator([column], null);
        var statement = new SqlQueryParser().Parse("SELECT " + sql).ShouldBeOfType<SqlQueryStatement>();
        var expression = evaluator.Bind(statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>().Columns[0].Expression);
        object?[] row = [SqlArray.Create(element, new int?[] { 1, null, 3 })];
        using var source = new CancellationTokenSource();
        using var work = new SqlJsonPathExecution(cancellationToken: source.Token);
        work.Enter();
        source.Cancel();

        Should.Throw<OperationCanceledException>(() => evaluator.Evaluate(expression, row)).CancellationToken.ShouldBe(source.Token);
        work.Reserved.ShouldBe(0);
    }
}
