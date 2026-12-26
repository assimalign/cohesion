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

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlJsonEvaluationLimitTests
{
    // One value of j takes more than 200 visits to read, one value of numbers holds 300 elements, and the
    // table has 6,000 rows: each statement below takes more than 1,200,000 steps in total.
    private const int rowCount = 6_000;

    private static readonly string _elements = string.Join(',', Enumerable.Range(1, 200));

    [Theory(DisplayName = "Cohesion Test [Sql] - SQL/JSON limit: Should let a statement evaluate cheap expressions for many rows")]
    [InlineData("SELECT COUNT(*) FROM t WHERE JSON_VALUE(j, '$.a' RETURNING INT) = id", 6000L)]
    [InlineData("SELECT COUNT(JSON_QUERY(j, '$.b' RETURNING TEXT)) FROM t", 6000L)]
    [InlineData("SELECT COUNT(*) FROM t WHERE JSON_EXISTS(j, '$.b[*] ? (@ == 200)')", 6000L)]
    [InlineData("SELECT COUNT(*) FROM (SELECT JSON_VALUE(j, '$.a' RETURNING INT) AS a FROM t) x JOIN u ON x.a = u.id", 3000L)]
    [InlineData("SELECT COUNT(*) FROM t JOIN (SELECT id FROM u WHERE id <= 3) v ON JSON_VALUE(t.j, '$.a' RETURNING INT) = v.id", 3L)]
    [InlineData("SELECT COUNT(*) FROM (SELECT 11 AS n) x JOIN t ON JSON_VALUE(t.j, '$.a' RETURNING INT) < x.n", 10L)]
    [InlineData("SELECT COUNT(DISTINCT JSON_VALUE(j, '$.a')) FROM t", 6000L)]
    [InlineData("SELECT MAX(n) FROM (SELECT COUNT(*) AS n FROM t GROUP BY JSON_VALUE(j, '$.b[199]' RETURNING INT)) g", 6000L)]
    [InlineData("SELECT a FROM (SELECT JSON_VALUE(j, '$.a' RETURNING BIGINT) AS a FROM t) s ORDER BY a DESC LIMIT 1", 6000L)]
    [InlineData("SELECT SUM(jt.a) FROM t, JSON_TABLE(t.j, '$' COLUMNS (a INT PATH '$.a')) jt", 18003000L)]
    [InlineData("SELECT COUNT(*) FROM t, JSON_TABLE(t.j, '$' COLUMNS (NESTED '$.b[0 to 4]' COLUMNS (x INT PATH '$'))) jt", 30000L)]
    [InlineData("SELECT COUNT(*) FROM t WHERE jb @> '{\"b\":[200]}'::JSONB", 6000L)]
    [InlineData("SELECT COUNT(*) FROM t WHERE jb ? 'a'", 6000L)]
    [InlineData("SELECT COUNT(*) FROM t WHERE numbers && ARRAY[300, 301]", 6000L)]
    [InlineData("SELECT COUNT(*) FROM t WHERE 300 = ANY(numbers)", 6000L)]
    [InlineData("SELECT COUNT(*) FROM t WHERE array_position(numbers, 300) = 300", 6000L)]
    [InlineData("SELECT COUNT(array_to_string(array_remove(numbers, 1), ',')) FROM t", 6000L)]
    [InlineData("SELECT COUNT(JSON_ARRAY(numbers)) FROM t", 6000L)]
    [InlineData("SELECT SUM(cardinality(x)) FROM (SELECT array_agg(i) AS x FROM generate_series(1, 1200000) s(i) GROUP BY i % 100) g", 1200000L)]
    [InlineData("SELECT COUNT(*) FROM t WHERE EXISTS (SELECT 1 FROM u WHERE u.id = 1 AND JSON_VALUE(t.j, '$.a' RETURNING INT) > 0)", 6000L)]
    public async Task ExecuteAsync_ManyRows_ShouldSucceedAsync(string sql, long expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("json-many-rows", new() { StatementMemoryBudget = 256 * 1024 * 1024 });
        await using var session = await SetupAsync(engine);

        // Act
        var rows = await SqlPredicateExecutionTests.RowsAsync(session, sql);

        // Assert
        Convert.ToInt64(rows.ShouldHaveSingleItem()[0]).ShouldBe(expected);
        SqlJsonTableTests.Released(session);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - SQL/JSON limit: Should let a statement check or write many rows")]
    [InlineData("ALTER TABLE t ADD CONSTRAINT filled CHECK (JSON_EXISTS(j, '$.b[*] ? (@ == 200)'))", null)]
    [InlineData("CREATE INDEX picked ON t (id) WHERE JSON_VALUE(j, '$.a' RETURNING INT) > 0", null)]
    [InlineData("UPDATE t SET note = JSON_VALUE(j, '$.b[199]')", "200")]
    [InlineData("INSERT INTO t (id, note) SELECT id + 10000, JSON_VALUE(j, '$.b[198]') FROM t", "199")]
    [InlineData("DELETE FROM t WHERE JSON_VALUE(j, '$.a' RETURNING INT) < 6000", null)]
    public async Task ExecuteAsync_ManyWrittenRows_ShouldSucceedAsync(string sql, string? note)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("json-many-writes", new() { StatementMemoryBudget = 256 * 1024 * 1024 });
        await using var session = await SetupAsync(engine);

        // Act
        await SqlPredicateExecutionTests.ExecuteAsync(session, sql);

        // Assert
        SqlJsonTableTests.Released(session);
        long count = Convert.ToInt64((await SqlPredicateExecutionTests.RowsAsync(session,
            note is null ? "SELECT COUNT(*) FROM t" : $"SELECT COUNT(*) FROM t WHERE note = '{note}'")).ShouldHaveSingleItem()[0]);
        count.ShouldBe(sql.StartsWith("DELETE", StringComparison.Ordinal) ? 1 : rowCount);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - SQL/JSON limit: Should refuse the one evaluation of a statement that runs away")]
    public async Task ExecuteAsync_OneRunaway_ShouldRefuseAsync()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("json-runaway", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        const string sql = "SELECT s.i, (SELECT array_agg(a) FROM generate_series(1, s.i) x(a)) && " +
            "(SELECT array_agg((-b)::INT) FROM generate_series(1, s.i) y(b)) FROM generate_series(900, {0}, 100) s(i)";

        // Act: 900 by 900 elements stay under the limit, 1,000 by 1,000 go over it.
        var rows = await SqlPredicateExecutionTests.RowsAsync(session, sql.Replace("{0}", "900", StringComparison.Ordinal));
        var failure = await Should.ThrowAsync<DatabaseException>(() =>
            SqlPredicateExecutionTests.RowsAsync(session, sql.Replace("{0}", "1000", StringComparison.Ordinal)));

        // Assert
        rows.ShouldBe([[900, false]]);
        failure.Diagnostics[0].Code.ShouldBe("CS05094");
        failure.Message.ShouldContain("1000000 steps");
        SqlJsonTableTests.Released(session);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - SQL/JSON limit: Should read a document and evaluate each path of JSON_TABLE apart")]
    public async Task ExecuteAsync_LargeJsonTable_ShouldLimitEachPathAsync()
    {
        // Arrange: 500,001 visits to read the document and as many for a path that takes each element.
        await using var engine = SqlDatabaseEngine.Create("json-table-large", new() { StatementMemoryBudget = 256 * 1024 * 1024 });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE large (id INT, j JSON)");
        await SqlPredicateExecutionTests.ExecuteAsync(session,
            "INSERT INTO large SELECT 1, ('[' || string_agg('7', ',') || ']')::JSON FROM generate_series(1, 500000) s(i)");
        await SqlPredicateExecutionTests.ExecuteAsync(session, "INSERT INTO large SELECT 2, j FROM large");

        // Act
        var rows = await SqlPredicateExecutionTests.RowsAsync(session,
            "SELECT COUNT(*) FROM large, JSON_TABLE(large.j, '$[*]' COLUMNS (i FOR ORDINALITY)) jt");
        var twice = await SqlPredicateExecutionTests.RowsAsync(session,
            "SELECT JSON_VALUE(j, '$[0]'), JSON_VALUE(j, '$[1]' PASSING (SELECT s.i FROM generate_series(1, 1) s(i) WHERE s.i = large.id) AS v) FROM large WHERE id = 1");
        string? row = await SqlJsonTableTests.FailureAsync(session,
            "SELECT COUNT(*) FROM large, JSON_TABLE(large.j, '$[*] ? (@ == 8)' COLUMNS (i FOR ORDINALITY) EMPTY ON ERROR) jt");
        string? column = await SqlJsonTableTests.FailureAsync(session,
            "SELECT COUNT(x) FROM large, JSON_TABLE(large.j, '$' COLUMNS (x INT PATH '$[*] ? (@ == 8)' NULL ON ERROR)) jt");

        // Assert
        rows.ShouldBe([[1_000_000L]]);
        twice.ShouldBe([["7", "7"]]);
        row.ShouldBe("CS05094");
        column.ShouldBe("CS05094");
        SqlJsonTableTests.Released(session);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - SQL/JSON limit: Should normalize each JSONB default apart")]
    public void Evaluate_JsonbDefaults_ShouldCountApart()
    {
        // Arrange: binding normalizes the default, so all six are normalized before the first evaluation.
        using var work = new SqlJsonPathExecution();
        work.Enter();
        string large = "[" + string.Join(',', Enumerable.Repeat("7", 200_000)) + "]";
        string expression = $"JSON_VALUE('{{}}', '$.a' RETURNING JSONB DEFAULT '{large}' ON EMPTY)";

        // Act
        object? result = Evaluate(string.Join(" AND ", Enumerable.Repeat(expression + " IS NOT NULL", 6)), new Dictionary<string, object?>());

        // Assert
        result.ShouldBe(true);
        work.Reserved.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - SQL/JSON limit: Should count an evaluation inside another one for itself")]
    public void Evaluate_NestedEvaluation_ShouldCountApart()
    {
        // Arrange: reading the document takes 600,001 visits.
        using var work = new SqlJsonPathExecution();
        work.Enter();
        var parameters = new Dictionary<string, object?> { ["doc"] = "[" + string.Join(',', Enumerable.Repeat("7", 600_000)) + "]" };

        // Act
        object? first = Evaluate("JSON_EXISTS(@doc, '$[0] ? (@ == $v)' PASSING JSON_VALUE(@doc, '$[1]' RETURNING INT) AS v ERROR ON ERROR)", parameters);
        long visits = work.Visits;
        var failure = Should.Throw<DatabaseException>(() => Evaluate(
            "JSON_EXISTS(@doc, '$.**{9}' PASSING JSON_VALUE('[7]', '$[0]' RETURNING INT) AS v FALSE ON ERROR)", parameters));

        // Assert: the outer one goes on where the argument interrupted it. Its path takes 600,001 visits too.
        first.ShouldBe(true);
        visits.ShouldBeInRange(600_001, 600_100);
        failure.Diagnostics[0].Code.ShouldBe("CS05094");
        work.Reserved.ShouldBe(0);
        work.Retained.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - SQL/JSON limit: Should start again after a refused evaluation")]
    public void Evaluate_AfterRefusal_ShouldSucceed()
    {
        // Arrange
        using var work = new SqlJsonPathExecution();
        work.Enter();
        var parameters = new Dictionary<string, object?> { ["doc"] = "[" + string.Join(',', Enumerable.Repeat("7", 1_000_000)) + "]" };

        // Act
        var failure = Should.Throw<DatabaseException>(() => Evaluate("JSON_VALUE(@doc, '$[0]')", parameters));
        object? next = Evaluate("JSON_VALUE('[8]', '$[0]' RETURNING INT ERROR ON ERROR)", parameters);

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CS05094");
        next.ShouldBe(8);
        work.Visits.ShouldBeLessThan(20);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - SQL/JSON limit: Should end a long statement of cheap evaluations by its timeout or its token")]
    [InlineData("SELECT COUNT(*) FROM t a CROSS JOIN t b WHERE JSON_VALUE(a.j, '$.a') = JSON_VALUE(b.j, '$.b[0]' DEFAULT 'x' ON EMPTY)", true)]
    [InlineData("SELECT COUNT(*) FROM t a CROSS JOIN t b WHERE JSON_VALUE(a.j, '$.a') = JSON_VALUE(b.j, '$.b[0]' DEFAULT 'x' ON EMPTY)", false)]
    [InlineData("SELECT COUNT(*) FROM t a CROSS JOIN t b WHERE a.numbers && b.numbers AND a.id < 0 + b.numbers[1] - 1", true)]
    [InlineData("SELECT COUNT(*) FROM t a CROSS JOIN t b, JSON_TABLE(a.j, '$.b[*]' COLUMNS (x INT PATH '$')) jt WHERE jt.x = b.id", false)]
    public async Task ExecuteAsync_LongStatement_ShouldEndByTimeoutOrTokenAsync(string sql, bool timeout)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("json-long", new() { StatementMemoryBudget = 256 * 1024 * 1024 });
        await using var session = await SetupAsync(engine);
        using var source = new CancellationTokenSource();

        // Act: 36,000,000 pairs of rows.
        Exception failure;
        if (timeout)
        {
            session.StatementTimeout = TimeSpan.FromMilliseconds(100);
            failure = await Should.ThrowAsync<SqlTimeoutException>(() => ReadAsync());
        }
        else
        {
            source.CancelAfter(TimeSpan.FromMilliseconds(100));
            failure = await Should.ThrowAsync<OperationCanceledException>(() => ReadAsync());
        }

        // Assert
        failure.ShouldNotBeNull();
        SqlJsonTableTests.Released(session);

        async Task ReadAsync()
        {
            var result = await session.ExecuteAsync(sql, cancellationToken: source.Token);
            await using var rows = result.ShouldBeAssignableTo<DatabaseResultSet>()!;
            await foreach (var _ in rows.GetRowsAsync(source.Token)) { }
        }
    }

    internal static object? Evaluate(string expression, IReadOnlyDictionary<string, object?> parameters)
    {
        var statement = new SqlQueryParser().Parse("SELECT " + expression + ";").ShouldBeOfType<SqlQueryStatement>();
        statement.Diagnostics.Select(diagnostic => diagnostic.Message).ShouldBeEmpty();
        var evaluator = new SqlExpressionEvaluator([], parameters);
        return evaluator.Evaluate(evaluator.Bind(statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>().Columns[0].Expression), []);
    }

    private static async Task<SqlDatabaseSession> SetupAsync(SqlDatabaseEngine engine)
    {
        var database = await engine.CreateDatabaseAsync("db");
        var session = await database.CreateSessionAsync();
        string document = "'{\"a\":' || i::TEXT || ',\"b\":[" + _elements + "]}'";
        await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE t (id INT PRIMARY KEY, note TEXT, j JSON, jb JSONB, numbers INT[])");
        await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE u (id INT PRIMARY KEY)");
        await SqlPredicateExecutionTests.ExecuteAsync(session, "INSERT INTO u SELECT i FROM generate_series(1, 3000) s(i)");
        await SqlPredicateExecutionTests.ExecuteAsync(session, $"INSERT INTO t (id, j, jb, numbers) SELECT i, ({document})::JSON, ({document})::JSONB, " +
            $"(SELECT array_agg(n) FROM generate_series(1, 300) x(n)) FROM generate_series(1, {rowCount}) s(i)");
        return session;
    }
}
