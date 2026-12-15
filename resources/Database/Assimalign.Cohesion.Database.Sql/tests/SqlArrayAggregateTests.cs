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
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlArrayAggregateTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Array reductions distinguish absent rows, nulls and empty arrays")]
    [InlineData("SELECT array_agg(x ORDER BY n)::TEXT FROM (VALUES (1, 3),(2, NULL),(3, 1)) t(n,x)", "{3,NULL,1}")]
    [InlineData("SELECT ARRAY(SELECT 1 WHERE FALSE)::TEXT", "{}")]
    [InlineData("SELECT n::TEXT FROM unnest(ARRAY[5]) WITH ORDINALITY u(x,n)", "1")]
    [InlineData("SELECT COUNT(*)::TEXT FROM unnest(NULL::INT[])", "0")]
    [InlineData("SELECT regexp_match('cat','dog')::TEXT", null)]
    [InlineData("SELECT array_agg(x)::TEXT FROM unnest(ARRAY[]::INT[]) u(x)", null)]
    [InlineData("SELECT array_agg(DISTINCT x)::TEXT FROM unnest(ARRAY[4,NULL,2,2,NULL]) u(x)", "{2,4,NULL}")]
    [InlineData("SELECT ARRAY(SELECT NULL)::TEXT", "{NULL}")]
    [InlineData("SELECT ARRAY(VALUES (1),(NULL),(3))::TEXT", "{1,NULL,3}")]
    [InlineData("SELECT ARRAY(VALUES (1),(4),(3) ORDER BY 1 DESC LIMIT 2)::TEXT", "{4,3}")]
    [InlineData("SELECT ARRAY(SELECT 3 UNION ALL SELECT 1)::TEXT", "{3,1}")]
    [InlineData("SELECT array_agg(CASE WHEN x=1 THEN 1 ELSE 2.5 END ORDER BY x)::TEXT FROM generate_series(1,2) u(x)", "{1,2.5}")]
    [InlineData("SELECT regexp_match('ab','a|ab')::TEXT", "{a}")]
    [InlineData("SELECT m::TEXT FROM regexp_matches('ab','a|ab') t(m)", "{a}")]
    [InlineData("SELECT regexp_split_to_array('ab','a|ab')::TEXT", "{\"\",b}")]
    [InlineData("SELECT regexp_match('b','(a)?(b)')::TEXT", "{NULL,b}")]
    [InlineData("SELECT array_agg((m)[1] ORDER BY id,n)::TEXT FROM (VALUES(1,'ab'),(2,'cd'),(3,NULL)) s(id,v) LEFT JOIN LATERAL regexp_matches(v,'.','g') WITH ORDINALITY u(m,n) ON TRUE", "{a,b,c,d,NULL}")]
    [InlineData("SELECT array_agg(x ORDER BY id,n)::TEXT FROM (VALUES(1,'a,b'),(2,'cd')) s(id,v), regexp_split_to_table(v,',') WITH ORDINALITY u(x,n)", "{a,b,cd}")]
    [InlineData("SELECT regexp_split_to_array('😀b','')::TEXT", "{😀,b}")]
    [InlineData("SELECT ARRAY(SELECT v FROM regexp_split_to_table('ab','a|ab') t(v))::TEXT", "{\"\",b}")]
    public async Task ExecuteAsync_Reduction_ShouldKeepShape(string sql, string? expected)
    {
        await using var engine = SqlDatabaseEngine.Create("array-shape", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        (await RowsAsync(session, sql)).ShouldHaveSingleItem()[0].ShouldBe(expected);
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Array reductions stop at the statement memory boundary")]
    [InlineData("SELECT array_agg(RPAD(id::TEXT,256,'x')) FROM generate_series(1,32) t(id)")]
    [InlineData("SELECT array_agg(DISTINCT RPAD(id::TEXT,256,'x') ORDER BY RPAD(id::TEXT,256,'x')) FROM generate_series(1,32) t(id)")]
    [InlineData("SELECT array_agg(RPAD(id::TEXT,256,'x')) OVER () FROM generate_series(1,8) t(id)")]
    [InlineData("SELECT ARRAY(SELECT RPAD(id::TEXT,256,'x') FROM generate_series(1,32) t(id))")]
    public async Task ExecuteAsync_ArrayMemory_ShouldRefuseAndReleaseAtBoundary(string sql)
    {
        long peak = await Measure(2_000_000, false);
        peak.ShouldBeGreaterThan(2_000);
        await Measure(peak, false);
        await Measure(peak - 1, true);

        async Task<long> Measure(long budget, bool refuse)
        {
            await using var engine = SqlDatabaseEngine.Create("array-memory", new() { StatementMemoryBudget = budget });
            var database = await engine.CreateDatabaseAsync("db");
            await using var session = await database.CreateSessionAsync();
            if (refuse)
            {
                var failure = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, sql));
                failure.Diagnostics[0].Code.ShouldBe("CS05067");
            }
            else { (await RowsAsync(session, sql)).ShouldNotBeEmpty(); }
            var metrics = session.LastStatementMetrics.ShouldNotBeNull();
            metrics.HashMemoryBytes.ShouldBe(0);
            return metrics.PeakHashMemoryBytes;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Array reductions share the statement visit limit with array operators")]
    [InlineData("SELECT array_agg(i) {0}")]
    [InlineData("SELECT ARRAY(SELECT i {0})")]
    public async Task ExecuteAsync_ArrayWork_ShouldShareVisits(string template)
    {
        await using var engine = SqlDatabaseEngine.Create("array-work", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        // Each of 999 searches reaches the final candidate. With one visit
        // per search and 1,000 per candidate list, one visit remains.
        var parameters = new Dictionary<string, object?>
        {
            ["a"] = Enumerable.Range(1, 1000).ToArray(),
            ["b"] = Enumerable.Repeat(1000, 999).ToArray(),
        };
        await Collect(1);
        var failure = await Should.ThrowAsync<DatabaseException>(() => Collect(2));
        failure.Diagnostics[0].Code.ShouldBe("CS05094");
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);

        async Task Collect(int count)
        {
            string source = $"FROM generate_series(1,{count}) s(i) WHERE CASE WHEN i=1 THEN @a @> @b ELSE TRUE END";
            string sql = string.Format(System.Globalization.CultureInfo.InvariantCulture, template, source);
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, parameters);
            await foreach (var row in result.GetRowsAsync()) { row.GetValue(0).ShouldBeOfType<int?[]>().ShouldBe([1]); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Array reductions cap the number of elements")]
    [InlineData("SELECT cardinality(array_agg(i)) FROM generate_series(1,{0}) s(i)")]
    [InlineData("SELECT cardinality(ARRAY(SELECT i FROM generate_series(1,{0}) s(i)))")]
    public async Task ExecuteAsync_ArrayCount_ShouldEnforceLimit(string template)
    {
        await using var engine = SqlDatabaseEngine.Create("array-limit", new() { StatementMemoryBudget = 64 * 1024 * 1024 });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        string Query(int count) => string.Format(System.Globalization.CultureInfo.InvariantCulture, template, count);
        (await RowsAsync(session, Query(65535))).ShouldHaveSingleItem()[0].ShouldBe(65535);
        var failure = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, Query(65536)));
        failure.Diagnostics[0].Code.ShouldBe("CK02007");
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Invalid array and set forms have stable codes")]
    [InlineData("SELECT array_agg(ARRAY[1])", "CS02096")]
    [InlineData("SELECT ARRAY(SELECT ARRAY[1])", "CS02096")]
    [InlineData("SELECT ARRAY(SELECT 1, 2)", "CS05013")]
    [InlineData("SELECT array_agg(NULL)", "CS01006")]
    [InlineData("SELECT array_agg(DISTINCT x ORDER BY y) FROM (VALUES (1,2)) t(x,y)", "CS05032")]
    [InlineData("SELECT array_agg(DISTINCT 1) OVER ()", "CS05032")]
    [InlineData("SELECT array_agg(1 ORDER BY 1) OVER ()", "CS05032")]
    [InlineData("SELECT array_agg(DISTINCT '{}'::JSON)", "CS05032")]
    [InlineData("SELECT array_agg(1 ORDER BY '{}'::JSON)", "CS05032")]
    [InlineData("SELECT * FROM unnest(5)", "CS01095")]
    [InlineData("SELECT * FROM unnest(NULL)", "CS01095")]
    [InlineData("SELECT * FROM unnest()", "CS01095")]
    [InlineData("SELECT * FROM unnest(ARRAY[1],2)", "CS01095")]
    [InlineData("SELECT * FROM unnest(ARRAY[1]) t(a,b)", "CS05013")]
    [InlineData("SELECT * FROM ROWS FROM (unnest(ARRAY[1]))", "CK00001")]
    [InlineData("SELECT unnest(ARRAY[1])", "CS01094")]
    [InlineData("SELECT regexp_matches('a','a')", "CS01094")]
    [InlineData("SELECT regexp_split_to_table('a','a')", "CS01094")]
    [InlineData("SELECT regexp_match('a','a','g')", "CS02089")]
    [InlineData("SELECT regexp_split_to_array('a','a','g')", "CS02089")]
    [InlineData("SELECT * FROM regexp_split_to_table('a','a','g')", "CS02089")]
    [InlineData("SELECT * FROM regexp_matches('a','a','z')", "CS02089")]
    [InlineData("SELECT * FROM regexp_matches('a','(')", "CS02085")]
    [InlineData("SELECT * FROM regexp_split_to_table(1,'a')", "CS01006")]
    [InlineData("SELECT * FROM regexp_matches('a')", "CS01006")]
    [InlineData("SELECT array_agg()", "CS01006")]
    [InlineData("SELECT array_agg(1,2)", "CS01006")]
    [InlineData("SELECT array_agg('value')", "CS01006")]
    [InlineData("SELECT * FROM regexp_matches('a' COLLATE invariant,'a')", "CS02088")]
    [InlineData("SELECT regexp_match('a','a{65535}')", "CS02086")]
    [InlineData("SELECT regexp_split_to_array(RPAD('x',65536,'x'),'')", "CK02007")]
    [InlineData("SELECT * FROM regexp_split_to_table(RPAD('x',100000,'x'),'abcdefghijklmnop')", "CS05099")]
    public async Task ExecuteAsync_InvalidForm_ShouldRefuse(string sql, string code)
    {
        await using var engine = SqlDatabaseEngine.Create("array-errors", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var failure = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, sql));
        failure.Diagnostics.Select(d => d.Code).ShouldContain(code);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Cancelling a long array scan or transition releases the statement grant")]
    [InlineData("SELECT x FROM unnest(@a) t(x) WHERE cancel_at(x)<0")]
    [InlineData("SELECT array_agg(cancel_at(x)) FROM generate_series(1,20000) t(x)")]
    [InlineData("SELECT ARRAY(SELECT cancel_at(x) FROM generate_series(1,20000) t(x))")]
    public async Task ExecuteAsync_CancelDuringInput_ShouldRelease(string sql)
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var builder = SqlDatabaseEngine.CreateBuilder("array-cancel");
        int visits = 0;
        builder.Functions.Add(SqlScalarFunction.Create("cancel_at", (int x) =>
        {
            if (++visits == 1000) { cancel.Cancel(); }
            return x;
        }, SqlFunctionVolatility.Volatile));
        await using var engine = await builder.BuildAsync(cancel.Token);
        var database = await engine.CreateDatabaseAsync("db", cancel.Token);
        await using var session = await database.CreateSessionAsync(cancel.Token);
        var parameters = new Dictionary<string, object?> { ["a"] = Enumerable.Range(1, 20000).ToArray() };
        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, parameters, cancel.Token);
            await foreach (var _ in result.GetRowsAsync(cancel.Token)) { }
        });
        visits.ShouldBe(1000);
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        (await RowsAsync(session, "SELECT 1")).Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - UNNEST parameters bind per execution outside the plan cache")]
    public async Task ExecuteAsync_UnnestParameter_ShouldBypassCache()
    {
        await using var engine = SqlDatabaseEngine.Create("array-cache", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        foreach (int?[] input in new int?[][] { [4, null, 7], [], [1] })
        {
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(
                "SELECT x FROM unnest(@a) t(x)", new Dictionary<string, object?> { ["a"] = input });
            var values = new List<int?>();
            await foreach (var row in result.GetRowsAsync()) { values.Add((int?)row.GetValue(0)); }
            values.ShouldBe(input);
        }
        database.PlanCache.Count.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Array scans report the rows demanded by LIMIT")]
    [InlineData("unnest(ARRAY[1,NULL,2])", "unnest")]
    [InlineData("unnest(ARRAY[1],ARRAY[1,2,3])", "unnest")]
    [InlineData("regexp_matches('abc','.','g')", "regexp_matches")]
    [InlineData("regexp_split_to_table('abc','')", "regexp_split_to_table")]
    public async Task ExecuteAsync_ArrayExplain_ShouldReportDemand(string source, string name)
    {
        await using var engine = SqlDatabaseEngine.Create("array-explain", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var plan = await RowsAsync(session, "EXPLAIN ANALYZE SELECT * FROM " + source + " WITH ORDINALITY LIMIT 2");
        var scan = plan.Single(node => Equals(node[2], "FunctionScan"));
        scan[3].ShouldBe(name);
        scan[7].ShouldBe(2L);
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Array plans keep null-extended rows and require independent index evidence")]
    [InlineData("SELECT array_agg(r.n ORDER BY l.id) FROM l LEFT JOIN r ON l.id=r.id HAVING array_agg(r.n) IS NOT NULL")]
    [InlineData("SELECT l.id FROM l LEFT JOIN r ON l.id=r.id WHERE ARRAY(SELECT r.n) IS NOT NULL")]
    [InlineData("SELECT l.id FROM l LEFT JOIN r ON l.id=r.id LEFT JOIN unnest(r.a) u(x) ON TRUE")]
    [InlineData("SELECT l.id FROM l LEFT JOIN r ON l.id=r.id WHERE regexp_match(r.s,'a') IS NOT NULL")]
    [InlineData("SELECT l.id FROM l LEFT JOIN r ON l.id=r.id WHERE regexp_split_to_array(r.s,',') IS NOT NULL")]
    public async Task ExecuteAsync_ArrayPlan_ShouldNotInferRestrictions(string sql)
    {
        await using var engine = SqlDatabaseEngine.Create("array-joins", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE l(id INT)");
        await ExecuteAsync(session, "CREATE TABLE r(id INT,n INT,a INT[],s TEXT)");
        await ExecuteAsync(session, "CREATE INDEX partial_n ON r(id) WHERE n IS NOT NULL");
        await ExecuteAsync(session, "CREATE INDEX partial_a ON r(id) WHERE a IS NOT NULL");
        await ExecuteAsync(session, "CREATE INDEX partial_s ON r(id) WHERE s IS NOT NULL");
        await ExecuteAsync(session, "INSERT INTO l VALUES(1),(2)");
        await ExecuteAsync(session, "INSERT INTO r VALUES(1,1,ARRAY[1],'a')");
        string plan = string.Join(" ", (await RowsAsync(session, "EXPLAIN " + sql)).SelectMany(row => row));
        plan.ShouldContain("LeftOuter", Case.Sensitive);
        plan.ShouldNotContain("partial_");
        (await RowsAsync(session, sql)).ShouldNotBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Array inputs supply no proof of a partial index predicate")]
    public async Task ExecuteAsync_ArrayInputs_ShouldNeedIndependentProof()
    {
        await using var engine = SqlDatabaseEngine.Create("array-proof", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE r(id INT,n INT,a INT[])");
        await ExecuteAsync(session, "INSERT INTO r VALUES(1,NULL,NULL),(1,2,ARRAY[3])");
        await ExecuteAsync(session, "CREATE INDEX partial_n ON r(id) WHERE n IS NOT NULL");
        await ExecuteAsync(session, "CREATE INDEX partial_a ON r(id) WHERE a IS NOT NULL");
        (await Explain("SELECT n FROM r WHERE id=1 AND n IS NOT NULL")).ShouldContain("partial_n");
        (await Explain("SELECT n FROM r WHERE id=1 AND a IS NOT NULL")).ShouldContain("partial_a");
        (await Explain("SELECT array_agg(n) FROM r WHERE id=1 HAVING array_agg(n) IS NOT NULL")).ShouldNotContain("partial_");
        (await Explain("SELECT n FROM r WHERE id=1 AND ARRAY(SELECT n) IS NOT NULL")).ShouldNotContain("partial_");
        (await Explain("SELECT x FROM r CROSS JOIN unnest(a) AS u(x) WHERE id=1")).ShouldNotContain("partial_");

        async Task<string> Explain(string sql)
            => string.Join(" ", (await RowsAsync(session, "EXPLAIN " + sql)).Select(row => row[4]));
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Array query expressions in INSERT and UPDATE use the owning row")]
    public async Task ExecuteAsync_ArrayQuery_ShouldObserveDmlScope()
    {
        await using var engine = SqlDatabaseEngine.Create("array-dml", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE t(k INT,a INT[])");
        await ExecuteAsync(session, "INSERT INTO t VALUES(2,ARRAY(SELECT 1)),(3,ARRAY(SELECT 1 WHERE FALSE))");
        (await RowsAsync(session, "SELECT a::TEXT FROM t ORDER BY k")).ShouldBe(new object?[][] { ["{1}"], ["{}"] });
        await ExecuteAsync(session, "UPDATE t SET a=ARRAY(SELECT i FROM generate_series(1,k) s(i) ORDER BY i DESC)");
        (await RowsAsync(session, "SELECT a::TEXT FROM t ORDER BY k")).ShouldBe(new object?[][] { ["{2,1}"], ["{3,2,1}"] });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Persisted scalar array expressions reopen in indexes and SQL functions")]
    [InlineData("ARRAY(SELECT s)")]
    [InlineData("regexp_match(s,'(a)')")]
    [InlineData("regexp_split_to_array(s,',')")]
    public async Task OpenAsync_ArrayExpression_ShouldKeepRowLocalDefinitions(string expression)
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        string predicate = "(" + expression + ")[1]='a'";
        await using (var engine = SqlDatabaseEngine.Create("array-definitions", new() { StorageStrategy = storage }))
        {
            var database = await engine.CreateDatabaseAsync("db");
            await using var session = await database.CreateSessionAsync();
            await ExecuteAsync(session, "CREATE TABLE items(id INT,s TEXT)");
            await ExecuteAsync(session, $"CREATE FUNCTION chosen(s TEXT) RETURNS BOOLEAN IMMUTABLE RETURN {predicate}");
            await ExecuteAsync(session, $"CREATE UNIQUE INDEX selected ON items(id) WHERE {predicate}");
            await ExecuteAsync(session, "INSERT INTO items VALUES(1,'a'),(1,'b')");
        }
        await using var reopened = SqlDatabaseEngine.Create("array-definitions", new() { StorageStrategy = storage.CaptureDurableImages() });
        var restored = await reopened.OpenDatabaseAsync("db");
        await using var reader = await restored.CreateSessionAsync();
        (await RowsAsync(reader, "SELECT s FROM items WHERE chosen(s)")).ShouldBe(new object?[][] { ["a"] });
        await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(reader, "INSERT INTO items VALUES(1,'a')"));
        (await RowsAsync(reader, $"SELECT s FROM items WHERE id=1 AND {predicate}")).ShouldBe(new object?[][] { ["a"] });
        reader.LastStatementMetrics!.AccessPath.ShouldNotBe("seek:selected");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Stored array restrictions cover every scalar array form")]
    [InlineData("ARRAY(SELECT 'a'::TEXT)", "CS01075", "CS01076", "CS03087")]
    [InlineData("regexp_match('a','a')", "CK00001", "CK00001", "CK00001")]
    [InlineData("regexp_split_to_array('a',',')", "CK00001", "CK00001", "CK00001")]
    public async Task ExecuteAsync_StoredArray_ShouldRespectContext(string expression, string check, string defaultCode, string generated)
    {
        await using var engine = SqlDatabaseEngine.Create("array-context", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        string length = $"cardinality({expression})";
        await Refuse($"CREATE VIEW array_view AS SELECT {length} AS n", "CK00001");
        await Refuse($"CREATE TABLE c(n INT CHECK ({length}>0))", check);
        await Refuse($"CREATE TABLE d(n INT DEFAULT {length})", defaultCode);
        await Refuse($"CREATE TABLE g(n INT, m INT GENERATED ALWAYS AS ({length}) STORED)", generated);
        async Task Refuse(string sql, string code)
        {
            var failure = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, sql));
            failure.Diagnostics.Select(d => d.Code).ShouldContain(code, sql);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - SQL functions can collect a correlated array while index predicates remain row-local")]
    public async Task ExecuteAsync_ArrayQuery_ShouldKeepTheFunctionScope()
    {
        await using var engine = SqlDatabaseEngine.Create("array-query-body", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE nums(n INT)");
        await ExecuteAsync(session, "INSERT INTO nums VALUES(1),(2),(3)");
        await ExecuteAsync(session, "CREATE FUNCTION upto(k INT) RETURNS INT STABLE RETURN cardinality(ARRAY(SELECT n FROM nums WHERE n<=k))");
        (await RowsAsync(session, "SELECT upto(2)")).ShouldBe(new object?[][] { [2] });
        var failure = await Should.ThrowAsync<DatabaseException>(() =>
            ExecuteAsync(session, "CREATE INDEX bad ON nums(n) WHERE cardinality(ARRAY(SELECT n FROM nums))>0"));
        failure.Diagnostics[0].Code.ShouldBe("CS05091");
    }
}
