using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlJsonTableTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - JSON_TABLE numbers row items, unions siblings and preserves an unmatched parent")]
    public async Task ExecuteAsync_NestedPaths_ShouldNumberUnionAndExtend()
    {
        await using var engine = SqlDatabaseEngine.Create("jt-nested", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        const string sql = """
            SELECT * FROM JSON_TABLE('[{"k":5,"a":[2,3],"b":[4]},{"k":6,"a":[]},{"k":7,"a":[8]}]', '$[*]' AS r COLUMNS (
                i FOR ORDINALITY, NESTED PATH '$.a[*]' AS aa COLUMNS (j FOR ORDINALITY, x INT PATH '$'),
                k INT, NESTED '$.b[*]' COLUMNS (y INT PATH '$'))) jt
            """;

        var rows = await RowsAsync(session, sql);

        rows.ShouldBe([[1, 5, 1, 2, null], [1, 5, 2, 3, null], [1, 5, null, null, 4],
            [2, 6, null, null, null], [3, 7, 1, 8, null]]);
        Released(session);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Table ERROR ON ERROR leaves each column's own default in force")]
    public async Task ExecuteAsync_TableErrorPolicy_ShouldAffectOnlyRowPaths()
    {
        await using var engine = SqlDatabaseEngine.Create("jt-errors", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        const string sql = """
            SELECT * FROM JSON_TABLE('{"x":"bad","z":3}', '$' COLUMNS (
                x INT, z INT, q JSONB PATH 'strict $.missing', ok BOOLEAN EXISTS PATH 'strict $.missing',
                fallback INT PATH '$.x' DEFAULT 42 ON ERROR) ERROR ON ERROR) jt
            """;

        (await RowsAsync(session, sql)).ShouldBe([[null, 3, null, false, 42]]);
        (await RowsAsync(session, """
            SELECT * FROM JSON_TABLE('[{"x":1},{}]', 'strict $[*].x' COLUMNS (n FOR ORDINALITY))
            """)).ShouldBeEmpty();
        Released(session);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - JSON_TABLE binds context and variables in the preceding FROM namespace")]
    [InlineData("LEFT JOIN LATERAL", " ON TRUE", true)]
    [InlineData("LEFT JOIN", " ON TRUE", true)]
    [InlineData("INNER JOIN", " ON TRUE", false)]
    [InlineData("CROSS JOIN", "", false)]
    [InlineData(",", "", false)]
    public async Task ExecuteAsync_Lateral_ShouldReevaluatePerOuterRow(string join, string on, bool outer)
    {
        await using var engine = SqlDatabaseEngine.Create("jt-lateral", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string sql = "SELECT d.k, jt.i, jt.x FROM (VALUES (1,'[1,2]'), (2,'[]'), (3,'[4,6]')) d(k,doc) " + join +
            " JSON_TABLE(d.doc, '$[*]?(@ > $v)' PASSING d.k AS v COLUMNS (i FOR ORDINALITY, x INT PATH '$ + $v')) jt" +
            on + " ORDER BY d.k, jt.i";

        var rows = await RowsAsync(session, sql);

        if (outer) { rows.ShouldBe([[1, 1, 3], [2, null, null], [3, 1, 7], [3, 2, 9]]); }
        else { rows.ShouldBe([[1, 1, 3], [3, 1, 7], [3, 2, 9]]); }
        Released(session);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - JSON_TABLE reports coded syntax, binding, path and conversion failures")]
    [InlineData("JSON_TABLE('1','$' COLUMNS(x INT) PLAN DEFAULT (OUTER))", "CK00001")]
    [InlineData("JSON_TABLE('1','$' COLUMNS(x INT) PLAN (r OUTER p))", "CK00001")]
    [InlineData("JSON_TABLE('1','$' AS x COLUMNS(x INT))", "CS01097")]
    [InlineData("JSON_TABLE('1','$' COLUMNS(i FOR ORDINALITY,j FOR ORDINALITY))", "CS00003")]
    [InlineData("JSON_TABLE('1','$' COLUMNS(x INT EXISTS ERROR ON EMPTY))", "CS00003")]
    [InlineData("JSON_TABLE('1','$' COLUMNS(x INT) NULL ON ERROR)", "CS00003")]
    [InlineData("JSON_TABLE('{}',@path COLUMNS(x INT))", "CS01068")]
    [InlineData("JSON_TABLE(1,'$' COLUMNS(x INT))", "CS01069")]
    [InlineData("JSON_TABLE('{}','$' COLUMNS(x missing_type))", "CS02010")]
    [InlineData("JSON_TABLE('[]','$[*]' COLUMNS(x INT PATH 'broken'))", "CS02081")]
    [InlineData("JSON_TABLE('[]','$[*]' COLUMNS(NESTED 'broken' COLUMNS (x INT)))", "CS02081")]
    [InlineData("JSON_TABLE('bad','$' COLUMNS(x INT) EMPTY ON ERROR)", "CS02078")]
    [InlineData("JSON_TABLE('{}','strict $.x' COLUMNS(x INT) ERROR ON ERROR)", "CS02082")]
    [InlineData("JSON_TABLE('{}','$' COLUMNS(NESTED 'strict $.x' COLUMNS(y INT)) ERROR ON ERROR)", "CS02082")]
    [InlineData("JSON_TABLE('{}','$' COLUMNS(x INT ERROR ON EMPTY))", "CS02083")]
    [InlineData("JSON_TABLE('{}','$' COLUMNS(x INT PATH '$' ERROR ON ERROR))", "CS05093")]
    [InlineData("JSON_TABLE('{}','$' COLUMNS(x INT DEFAULT (1/0) ON EMPTY DEFAULT 4 ON ERROR))", "CS02001")]
    [InlineData("JSON_TABLE('{}','$' COLUMNS(x INT DEFAULT 'bad' ON ERROR))", "CS02022")]
    [InlineData("JSON_TABLE('{}','$missing' COLUMNS(x INT))", "CS01052")]
    [InlineData("JSON_TABLE('{}','$' COLUMNS(x INT)) jt(a,b)", "CS05013")]
    [InlineData("JSON_TABLE('{}','$' COLUMNS(x INT)) jt(a INT)", "CS01093")]
    [InlineData("JSON_TABLE(v.d,'$' COLUMNS(x INT)), (VALUES ('{}')) v(d)", "CS01015")]
    [InlineData("(VALUES ('{}')) v(d) RIGHT JOIN JSON_TABLE(v.d,'$' COLUMNS(x INT)) jt ON TRUE", "CS01072")]
    [InlineData("(VALUES (2)) v(k) FULL JOIN JSON_TABLE('{}','$' PASSING v.k AS k COLUMNS(x INT)) jt ON TRUE", "CS01072")]
    [InlineData("(VALUES (1)) v(x) CROSS JOIN JSON_TABLE('{}', '$' COLUMNS (n INT DEFAULT v.x ON EMPTY)) jt", "CS01069")]
    [InlineData("JSON_TABLE('{}', '$' COLUMNS (n INT)) WITH ORDINALITY", "CS00003")]
    [InlineData("JSON_TABLE('{}', '$' COLUMNS (n INT)) AS (a INT)", "CS01093")]
    [InlineData("ROWS FROM (JSON_TABLE('{}', '$' COLUMNS (n INT)))", "CS00003")]
    public async Task ExecuteAsync_InvalidSource_ShouldReportDiagnostic(string source, string code)
    {
        await using var engine = SqlDatabaseEngine.Create("jt-refusal", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        (await FailureAsync(session, "SELECT * FROM " + source)).ShouldBe(code, source);
        Released(session);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - JSON_TABLE types use the same input conversions as RETURNING")]
    public async Task ExecuteAsync_DeclaredTypes_ShouldUseScalarConversions()
    {
        await using var engine = SqlDatabaseEngine.Create("jt-types", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        foreach (var (type, input) in new (string, string)[]
        {
            ("BOOLEAN", "true"), ("TINYINT", "1"), ("SMALLINT", "-1"), ("INTEGER", "2"), ("BIGINT", "3"),
            ("REAL", "4.5"), ("DOUBLE PRECISION", "5.5"), ("NUMERIC(5,2)", "2.34"), ("CHAR(4)", "abc"),
            ("VARCHAR(4)", "abc"), ("TEXT", "abc"), ("BINARY(2)", "xy"), ("VARBINARY(4)", "abc"),
            ("BYTEA", "xyz"), ("BLOB", "xyz"), ("DATE", "2024-05-06"), ("TIME", "14:30:00"),
            ("TIMESTAMP", "2024-05-06 14:30:00"), ("TIMESTAMPTZ", "2024-05-06 14:30:00+00:00"),
            ("INTERVAL", "01:02:03"), ("UUID", "11111111-2222-3333-4444-555555555555"), ("INT[]", "{1,2}"),
        })
        {
            string doc = "'\"" + input + "\"'";
            string scalar = $"SELECT JSON_VALUE({doc}, '$' RETURNING {type})";
            string table = $"SELECT * FROM JSON_TABLE({doc}, '$' COLUMNS (x {type} PATH '$')) jt";
            var expected = await RowsAsync(session, scalar);
            (await RowsAsync(session, table)).ShouldBe(expected, type);
        }
        await ExecuteAsync(session, "CREATE DOMAIN document AS JSON");
        await ExecuteAsync(session, "CREATE DOMAIN number_domain AS INTEGER");
        (await RowsAsync(session, """
            SELECT * FROM JSON_TABLE('{"a":[1]}', '$' COLUMNS (a document, b document EMPTY OBJECT ON EMPTY)) jt
            """)).ShouldBe([["[1]", "{}"]]);
        (await FailureAsync(session, "SELECT * FROM JSON_TABLE('{}', '$' COLUMNS (a number_domain EMPTY ON ERROR)) jt"))
            .ShouldBe("CS01069");
        (await FailureAsync(session, "SELECT JSON_TABLE('{}', '$' COLUMNS (a INT))")).ShouldBe("CS01094");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - JSON_TABLE and nested SQL calls persist in views and table functions")]
    public async Task OpenAsync_StoredSources_ShouldRebindAfterReopen()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("jt-reopen", new() { StorageStrategy = storage }))
        {
            var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await ExecuteAsync(session, "CREATE DOMAIN positive AS INT CHECK(VALUE > 0)");
            await ExecuteAsync(session, "CREATE FUNCTION plusone(x INT) RETURNS INT LANGUAGE SQL IMMUTABLE RETURN x+1");
            await ExecuteAsync(session, """
                CREATE VIEW jv AS SELECT * FROM JSON_TABLE('[{"a":[-1,3]}]', '$[*]' AS r
                PASSING plusone(1) AS n COLUMNS (k FOR ORDINALITY, NESTED '$.a[*]' AS s
                COLUMNS (v positive PATH '$' DEFAULT plusone(6) ON ERROR, z INT PATH '$n'))) jt
                """);
            await ExecuteAsync(session, """
                CREATE FUNCTION expand_doc(d TEXT) RETURNS TABLE(x INT) LANGUAGE SQL STABLE BEGIN ATOMIC
                SELECT jt.x FROM JSON_TABLE(d, '$[*]' COLUMNS (x INT PATH '$')) jt; END
                """);
        }

        await using var reopened = SqlDatabaseEngine.Create("jt-reopen", new() { StorageStrategy = storage.CaptureDurableImages() });
        var restored = await reopened.OpenDatabaseAsync("db", CancellationToken.None);
        await using var reader = await restored.CreateSessionAsync(CancellationToken.None);
        (await RowsAsync(reader, "SELECT * FROM jv ORDER BY v")).ShouldBe([[1, 3, 2], [1, 7, 2]]);
        (await RowsAsync(reader, "SELECT x FROM expand_doc('[4,5]')")).ShouldBe([[4], [5]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - JSON_TABLE retains the prepared document and PASSING subqueries")]
    public async Task ExecuteAsync_Subqueries_ShouldRetainPreparedInputs()
    {
        await using var engine = SqlDatabaseEngine.Create("jt-inputs", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        const string sql = """
            SELECT * FROM JSON_TABLE((SELECT '[1,2]'), '$[*]' PASSING (SELECT 3) AS n
                COLUMNS (i FOR ORDINALITY, x INT PATH '$ + $n')) jt
            """;

        (await RowsAsync(session, sql)).ShouldBe([[1, 4], [2, 5]]);
        SqlJsonTableTests.Released(session);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - JSON_TABLE parameters vary without a cached plan")]
    public async Task ExecuteAsync_Parameters_ShouldRemainExecutionInputs()
    {
        await using var engine = SqlDatabaseEngine.Create("jt-cache", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        const string sql = "SELECT x FROM JSON_TABLE(@d, '$' PASSING @n AS n COLUMNS (x INT PATH '$ + $n')) jt";

        foreach (int i in new[] { 1, 2 })
        {
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql,
                new Dictionary<string, object?> { ["d"] = i == 1 ? "2" : "4", ["n"] = i }, CancellationToken.None);
            int count = 0;
            await foreach (var row in result.GetRowsAsync(CancellationToken.None))
            { row.GetValue(0).ShouldBe(i * 3); count++; }
            count.ShouldBe(1);
        }
        database.PlanCache.Count.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - EXPLAIN ANALYZE counts JSON_TABLE lateral scan demand")]
    public async Task ExecuteAsync_Explain_ShouldShowFunctionScan()
    {
        await using var engine = SqlDatabaseEngine.Create("jt-plan", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        var plan = await RowsAsync(session, "EXPLAIN ANALYZE SELECT * FROM (VALUES ('[1,2]'), ('[3]')) v(doc) " +
            "LEFT JOIN JSON_TABLE(doc, '$[*]' COLUMNS(i FOR ORDINALITY)) jt ON TRUE");

        var node = plan.Single(r => Equals(r[2], "FunctionScan"));
        node[7].ShouldBe(3L);
        string.Join(" ", node).ShouldContain("json_table");
        string.Join(" ", node).ShouldContain("executions=2");
        Released(session);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - JSON_TABLE stops at LIMIT before a later column error")]
    public async Task ExecuteAsync_Limit_ShouldCloseSuspendedScans()
    {
        await using var engine = SqlDatabaseEngine.Create("jt-limit", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        const string sql = """
            SELECT a.x, b.y FROM JSON_TABLE('[1,{}]', '$[*]' COLUMNS(x INT PATH '$' ERROR ON ERROR)) a
            CROSS JOIN JSON_TABLE('[2,{}]', '$[*]' COLUMNS(y INT PATH '$' ERROR ON ERROR)) b LIMIT 1
            """;

        (await RowsAsync(session, sql)).ShouldBe([[1, 2]]);
        Released(session);
    }

    private static async Task ExecuteAsync(SqlDatabaseSession session, string sql)
    {
        var result = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
        result.Status.ShouldBe(DatabaseResultStatus.Success, string.Join(", ", result.Diagnostics.Select(d => d.Message)));
    }

    internal static async Task<string?> FailureAsync(SqlDatabaseSession session, string sql)
    {
        try
        {
            var result = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
            if (result is DatabaseResultSet rows)
            {
                await using (rows) { await foreach (var _ in rows.GetRowsAsync(CancellationToken.None)) { } }
            }
            return result.Diagnostics.FirstOrDefault()?.Code;
        }
        catch (DatabaseException error) { return error.Diagnostics[0].Code; }
    }

    internal static void Released(SqlDatabaseSession session)
    {
        var metrics = session.LastStatementMetrics;
        if (metrics is null) { return; }
        metrics.HashMemoryBytes.ShouldBe(0);
        metrics.PlainSelectMemoryBytes.ShouldBe(0);
    }

    internal static Task<List<object?[]>> RowsAsync(SqlDatabaseSession session, string sql)
        => SqlPredicateExecutionTests.RowsAsync(session, sql);
}
