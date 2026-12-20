using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Client.Tests;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlParseMemoryLimitTests
{
    private readonly ITestOutputHelper _output;

    public SqlParseMemoryLimitTests(ITestOutputHelper output) { _output = output; }

    private static string Predicate => "SELECT 1 WHERE 1 IN (" + string.Join(',', Enumerable.Repeat("1", 20_000)) + ");";

    [Fact(DisplayName = "Cohesion Test [Sql] - Parse memory: the engine budget controls admission and the session survives refusal")]
    public async Task ExecuteAsync_StatementMemoryBudget_ShouldControlParsing()
    {
        // Arrange
        const int budget = 1024 * 1024;
        string sql = Predicate;
        await using var engine = SqlDatabaseEngine.Create("small", new() { StatementMemoryBudget = budget });
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        var error = await Should.ThrowAsync<DatabaseParseException>(() => session.ExecuteAsync(sql, cancellationToken: CancellationToken.None).AsTask());

        // Assert
        var diagnostic = error.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CS05114");
        diagnostic.Message.ShouldNotBeNull().ShouldContain("1048576");
        await AssertOneAsync(session, "SELECT 1");

        await using var larger = SqlDatabaseEngine.Create("large", new() { StatementMemoryBudget = 4 * budget });
        var other = await larger.CreateDatabaseAsync("db", CancellationToken.None);
        await using var admitted = await other.CreateSessionAsync(CancellationToken.None);
        await AssertOneAsync(admitted, sql);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Parse memory: a budget below 1 MiB still parses an ordinary statement")]
    public async Task ExecuteAsync_BudgetBelowParseFloor_ShouldParseWithTheFloor()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("tiny", new() { StatementMemoryBudget = 8192 });
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string ordinary = "SELECT 1 WHERE 1 IN (" + string.Join(',', Enumerable.Repeat("1", 200)) + ");";

        // Act and assert: the 200-value list needs more than 8,192 bytes to parse.
        await AssertOneAsync(session, ordinary);
        var error = await Should.ThrowAsync<DatabaseParseException>(() => session.ExecuteAsync(Predicate, cancellationToken: CancellationToken.None).AsTask());
        error.Diagnostics.ShouldHaveSingleItem().Message.ShouldNotBeNull().ShouldContain("1048576");
    }

    private static async Task AssertOneAsync(SqlDatabaseSession session, string sql)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
        int count = 0;
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        {
            Convert.ToInt64(row.GetValue(0), System.Globalization.CultureInfo.InvariantCulture).ShouldBe(1L);
            count++;
        }
        count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Parse memory: a SQL client can query again on the same connection")]
    public async Task QueryAsync_PastParseLimit_ShouldKeepConnectionUsable()
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync(configureEngine: options => options.StatementMemoryBudget = 1024 * 1024);
        var token = SqlClientTestHarness.Timeout(30);
        await using var connection = await harness.Client.ConnectAsync(token);

        // Act
        var error = await Should.ThrowAsync<SqlClientException>(async () => await connection.QueryAsync(Predicate, cancellationToken: token));

        // Assert
        error.Kind.ShouldBe(SqlClientErrorKind.ParseFailure);
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05114");
        error.ConnectionUsable.ShouldBeTrue();
        var rows = await connection.QueryAsync("SELECT 1", cancellationToken: token);
        Convert.ToInt64(rows[0][0], System.Globalization.CultureInfo.InvariantCulture).ShouldBe(1L);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Parse memory: a maximum-size frame refuses within 96 MiB")]
    [InlineData("in", "CS05114")]
    [InlineData("values", "CS05114")]
    [InlineData("parentheses", "CS00006")]
    public async Task Parse_MaximumFrame_ShouldBoundAllocation(string shape, string code)
    {
        if (!SqlHeapProcess.IsChild)
        {
            await SqlHeapProcess.RunAsync(_output, 256 * 1024 * 1024, Parse_MaximumFrame_ShouldBoundAllocation, shape, code);
            return;
        }

        // Arrange
        string sql = string.Create((int)ProtocolFrameHeader.MaxPayloadLength, shape, static (text, kind) =>
        {
            if (kind == "parentheses")
            {
                "SELECT ".CopyTo(text);
                int pairs = (text.Length - 8) / 2;
                text.Slice(7, pairs).Fill('(');
                text[7 + pairs] = '1';
                text[(8 + pairs)..].Fill(')');
                return;
            }
            string prefix = kind == "in" ? "SELECT c FROM t WHERE c IN (" : "INSERT INTO t VALUES";
            string item = kind == "in" ? "1," : "(1),";
            prefix.CopyTo(text);
            var tail = text[prefix.Length..];
            while (tail.Length >= item.Length)
            {
                item.CopyTo(tail);
                tail = tail[item.Length..];
            }
            text[text.Length - tail.Length - 1] = kind == "in" ? ')' : ' ';
            tail.Fill(' ');
        });

        AssertBoundedRefusal(shape, sql, code);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Parse memory: repeated units refuse within 96 MiB at the frame limit")]
    // Qualified names, target lists and operators
    [InlineData("dots", "SELECT a", ".a", "")]
    [InlineData("with-spaced-dots", "SELECT a", " . a", "")]
    [InlineData("trailing-dots", "SELECT a.b.c", ".", "")]
    [InlineData("qualified-star", "SELECT t.*", ",t.*", " FROM t", "CS05097")]
    [InlineData("calls", "SELECT f()", ",f()", "", "CS05097")]
    [InlineData("returning", "DELETE FROM t RETURNING a", ",a", "", "CS05097")]
    [InlineData("semicolons", "SELECT 1", ";", "", "CS00003")]
    [InlineData("addition", "SELECT 1", "+1", "", "CS00006")]
    [InlineData("minus", "SELECT ", "- ", "1", "CS00006")]
    [InlineData("casts", "SELECT 1", "::int", "", "CS00006")]
    [InlineData("concat", "SELECT ''", "||''", "", "CS00006")]
    [InlineData("json-arrows", "SELECT a", "->'x'", "", "CS00006")]
    [InlineData("or", "SELECT a", " OR a", "")]
    [InlineData("and", "SELECT a", " AND a", "")]
    [InlineData("or-null", "SELECT NULL", " OR NULL", "")]
    [InlineData("or-params", "SELECT $1", " OR $1", "")]
    [InlineData("or-calls", "SELECT f()", " OR f()", "")]
    [InlineData("or-unknown", "SELECT f()", " OR q()", "")]
    [InlineData("or-query", "SELECT 1", " OR EXISTS(SELECT 1)", "")]
    [InlineData("or-in", "SELECT 1", " OR a IN (1)", "")]
    // IN operands and error recovery
    [InlineData("in-parameters", "SELECT a IN ($1", ",$1", ")")]
    [InlineData("in-columns", "SELECT a IN (a", ",a", ")")]
    [InlineData("in-quoted", "SELECT a IN (\"a\"", ",\"a\"", ")")]
    [InlineData("in-strings", "SELECT a IN ('x'", ",'x'", ")")]
    [InlineData("in-nulls", "SELECT a IN (NULL", ",NULL", ")")]
    [InlineData("in-boolean", "SELECT a IN (TRUE", ",TRUE", ")")]
    [InlineData("in-calls", "SELECT a IN (f()", ",f()", ")")]
    [InlineData("in-args", "SELECT a IN (f(1)", ",f(1)", ")")]
    [InlineData("in-unknown", "SELECT a IN (1", ",q()", ")")]
    [InlineData("in-quoted-call", "SELECT a IN (1", ",\"a\"()", ")")]
    [InlineData("in-aggregate", "SELECT a IN (1", ",count(*)", ")")]
    [InlineData("in-niladic", "SELECT a IN (CURRENT_DATE", ",CURRENT_DATE", ")")]
    [InlineData("in-now", "SELECT a IN (1", ",current_timestamp", ")")]
    [InlineData("in-time", "SELECT a IN (1", ",TIME '00:00:00'", ")")]
    [InlineData("in-typed", "SELECT a IN (1", ",DATE '2020-01-01'", ")")]
    [InlineData("in-case", "SELECT a IN (CASE WHEN a THEN b END", ",CASE WHEN a THEN b END", ")")]
    [InlineData("in-cast", "SELECT a IN (1", ",CAST(1 AS int)", ")")]
    [InlineData("in-rows", "SELECT a IN (ROW(1)", ",ROW(1)", ")")]
    [InlineData("in-json", "SELECT a IN (JSON_ARRAY()", ",JSON_ARRAY()", ")")]
    [InlineData("in-paren", "SELECT a IN ((a)", ",(a)", ")")]
    [InlineData("in-parentheses", "SELECT a IN (((NULL))", ",((NULL))", ")")]
    [InlineData("in-empty", "SELECT a IN (", ",", ")")]
    [InlineData("in-wrong-param", "SELECT a IN (1", ",:arg", ")")]
    [InlineData("in-param-error", "SELECT a IN (1", ",$0", ")")]
    [InlineData("in-mark", "SELECT a IN (? ", ",? ", ")")]
    [InlineData("in-colon", "SELECT a IN (: ", ",: ", ")")]
    [InlineData("scalar-list", "SELECT a IN (1", ",(SELECT 1)", ")")]
    // Arrays, arguments and CASE
    [InlineData("array", "SELECT ARRAY[1", ",1", "]")]
    [InlineData("array-null", "SELECT ARRAY[NULL", ",NULL", "]")]
    [InlineData("array-empty", "SELECT a IN (ARRAY[]", ",ARRAY[]", ")")]
    [InlineData("array-nested", "SELECT ARRAY[[1]", ",[1]", "]")]
    [InlineData("in-values", "SELECT a IN (1", ",ARRAY(VALUES(1))", ")")]
    [InlineData("arguments", "SELECT f(1", ",1", ")")]
    [InlineData("f-columns", "SELECT f(a", ",a", ")")]
    [InlineData("in-empty-args", "SELECT f(", ",", ")")]
    [InlineData("unnest", "SELECT 1 FROM UNNEST(a", ",a", ")")]
    [InlineData("case", "SELECT CASE", " WHEN a THEN 1", " END")]
    [InlineData("case-column", "SELECT CASE", " WHEN a THEN b", " END")]
    [InlineData("case-null", "SELECT CASE", " WHEN 1 THEN NULL", " END")]
    [InlineData("case-arms", "SELECT CASE", " WHEN a THEN f()", " END")]
    // Grouping, ordering and windows
    [InlineData("group", "SELECT 1 FROM t GROUP BY a", ",a", "")]
    [InlineData("group-empty", "SELECT 1 FROM t GROUP BY ()", ",()", "")]
    [InlineData("group-number", "SELECT 1 FROM t GROUP BY 1", ",1", "")]
    [InlineData("group-null", "SELECT 1 GROUP BY NULL", ",NULL", "")]
    [InlineData("group-call", "SELECT 1 GROUP BY f()", ",f()", "")]
    [InlineData("group-composite", "SELECT 1 FROM t GROUP BY (a,b)", ",(a,b)", "")]
    [InlineData("qualified-group", "SELECT 1 GROUP BY a.b", ",a.b", "")]
    [InlineData("grouping-sets", "SELECT 1 FROM t GROUP BY GROUPING SETS (()", ",()", ")")]
    [InlineData("group-integer-sets", "SELECT 1 GROUP BY GROUPING SETS ((a)", ",(a)", ")")]
    [InlineData("group-sets-null", "SELECT 1 GROUP BY GROUPING SETS ((NULL)", ",(NULL)", ")")]
    [InlineData("rollup", "SELECT 1 FROM t GROUP BY ROLLUP(a", ",a", ")")]
    [InlineData("rollup-empty", "SELECT 1 GROUP BY ROLLUP(())", ",ROLLUP(())", "")]
    [InlineData("group-cube", "SELECT 1 GROUP BY CUBE(a", ",a", ")")]
    [InlineData("distinct-on", "SELECT DISTINCT ON (a", ",a", ") a FROM t")]
    [InlineData("order", "SELECT 1 FROM t ORDER BY a", ",a", "")]
    [InlineData("columns-order", "SELECT 1 FROM t ORDER BY t.a", ",t.a", "")]
    [InlineData("qualified-order", "SELECT 1 ORDER BY a.b.c", ",a.b.c", "")]
    [InlineData("order-literals", "SELECT 1 ORDER BY 1", ",1", "")]
    [InlineData("order-null", "SELECT 1 ORDER BY NULL", ",NULL", "")]
    [InlineData("order-quoted", "SELECT 1 ORDER BY \"a\"", ",\"a\"", "")]
    [InlineData("order-calls", "SELECT 1 ORDER BY f()", ",f()", "")]
    [InlineData("aggregate-order", "SELECT sum(a ORDER BY a", ",a", ") FROM t")]
    [InlineData("agg-names", "SELECT sum(a ORDER BY a", ",a", " DESC) FROM t")]
    [InlineData("within-group", "SELECT LISTAGG(a) WITHIN GROUP (ORDER BY b", ",b", ")")]
    [InlineData("window", "SELECT 1 WINDOW w AS ()", ",w AS ()", "")]
    [InlineData("partition", "SELECT sum(a) OVER(PARTITION BY a", ",a", ") FROM t")]
    [InlineData("window-order", "SELECT sum(a) OVER(ORDER BY a", ",a", ") FROM t")]
    [InlineData("window-args", "SELECT a IN (sum(1) OVER()", ",sum(1) OVER()", ")")]
    [InlineData("in-window", "SELECT a IN (f() OVER()", ",f() OVER()", ")")]
    [InlineData("in-over", "SELECT a IN (1", ",f(a) OVER(PARTITION BY a)", ")")]
    // Query sources, joins and set operations
    [InlineData("from", "SELECT 1 FROM t", ",t", "")]
    [InlineData("from-calls", "SELECT 1 FROM f()", ",f()", "")]
    [InlineData("from-select", "SELECT 1 FROM (SELECT 1) d", ",(SELECT 1) d", "")]
    [InlineData("from-subquery", "SELECT 1 FROM (SELECT 1)", ",(SELECT 1)", "")]
    [InlineData("from-values", "SELECT 1 FROM (VALUES(1)) d", ",(VALUES(1)) d", "")]
    [InlineData("from-values-null", "SELECT 1 FROM (VALUES(NULL))", ",(VALUES(NULL))", "")]
    [InlineData("values-table", "SELECT * FROM (VALUES(1)", ",(1)", ") v")]
    [InlineData("source-columns", "SELECT * FROM f() AS t(a", ",a", ")")]
    [InlineData("result-columns", "SELECT * FROM f() AS t(a int", ",a int", ")")]
    [InlineData("derived-columns", "SELECT 1 FROM (SELECT 1) d(a", ",a", ")")]
    [InlineData("joins", "SELECT 1 FROM t", " JOIN u ON a", "")]
    [InlineData("join-using", "SELECT 1 FROM t", " JOIN u USING(a)", "")]
    [InlineData("cross-join", "SELECT 1 FROM t", " CROSS JOIN u", "")]
    [InlineData("left-join", "SELECT 1 FROM t", " LEFT JOIN u ON a=1", "")]
    [InlineData("using", "SELECT 1 FROM t JOIN u USING(a", ",a", ")")]
    [InlineData("lock", "SELECT 1 FROM t FOR UPDATE OF t", ",t", "")]
    [InlineData("cte", "WITH a AS (SELECT 1)", ",a AS (SELECT 1)", " SELECT 1")]
    [InlineData("cte-names", "WITH c(a", ",a", ") AS (SELECT 1) SELECT * FROM c")]
    [InlineData("union", "SELECT 1", " UNION SELECT 1", "", "CS00006")]
    [InlineData("set-intersect", "SELECT 1", " INTERSECT SELECT 1", "", "CS00006")]
    // Writes and COPY
    [InlineData("insert-columns", "INSERT INTO t(a", ",a", ") VALUES(1)")]
    [InlineData("row", "INSERT INTO t VALUES(1", ",1", ")")]
    [InlineData("values-empty", "INSERT INTO t VALUES()", ",()", "")]
    [InlineData("values-null", "INSERT INTO t VALUES(NULL)", ",(NULL)", "")]
    [InlineData("values-call", "INSERT INTO t VALUES(f())", ",(f())", "")]
    [InlineData("set", "UPDATE t SET a=1", ",a=1", "")]
    [InlineData("conflict-target", "INSERT INTO t VALUES(1) ON CONFLICT(a", ",a", ") DO NOTHING")]
    [InlineData("upsert", "INSERT INTO t VALUES(1) ON CONFLICT(a) DO UPDATE SET a=1", ",a=1", "")]
    [InlineData("merge", "MERGE INTO t USING s ON a", " WHEN MATCHED THEN DO NOTHING", "")]
    [InlineData("merge-set", "MERGE INTO t USING s ON a WHEN MATCHED THEN UPDATE SET a=1", ",a=1", "")]
    [InlineData("truncate", "TRUNCATE t", ",t", "")]
    [InlineData("copy", "COPY t(a", ",a", ") TO STDOUT")]
    [InlineData("copy-force", "COPY t TO STDOUT WITH (FORMAT CSV, FORCE_QUOTE (a", ",a", "))")]
    [InlineData("copy-options", "COPY t TO STDOUT WITH (HEADER", ",HEADER", ")")]
    [InlineData("copy-bad", "COPY t TO STDOUT WITH (q", ",q", ")")]
    // Definitions and transaction control
    [InlineData("columns", "CREATE TABLE t(a int", ",a int", ")")]
    [InlineData("constraints", "CREATE TABLE t(a int", ",CHECK(a)", ")")]
    [InlineData("column-checks", "CREATE TABLE t(a int", " CHECK(a)", ")")]
    [InlineData("constraint-default", "CREATE TABLE t(a int", " NOT NULL", ")")]
    [InlineData("unique", "CREATE TABLE t(a int, UNIQUE(a", ",a", "))")]
    [InlineData("constraint-keys", "CREATE TABLE t(a int, FOREIGN KEY(a", ",a", ") REFERENCES u(a))")]
    [InlineData("index", "CREATE INDEX i ON t(a", ",a", ")")]
    [InlineData("index-include", "CREATE INDEX i ON t(a) INCLUDE(b", ",b", ")")]
    [InlineData("view", "CREATE VIEW v(a", ",a", ") AS SELECT 1")]
    [InlineData("ctas", "CREATE TABLE t(a", ",a", ") AS SELECT 1")]
    [InlineData("function-declaration", "CREATE FUNCTION f(a int", ",a int", ") RETURNS int RETURN 1")]
    [InlineData("drop-function", "DROP FUNCTION f(int", ",int", ")")]
    [InlineData("enum", "CREATE TYPE t AS ENUM ('a'", ",'a'", ")")]
    [InlineData("drop-type", "DROP TYPE t", ",t", "")]
    [InlineData("sequence-options", "CREATE SEQUENCE s", " CYCLE", "")]
    [InlineData("drop-sequence", "DROP SEQUENCE s", ",s", "")]
    [InlineData("set-constraints", "SET CONSTRAINTS a", ",a", " DEFERRED")]
    [InlineData("isolation", "BEGIN ISOLATION LEVEL SERIALIZABLE", ", ISOLATION LEVEL SERIALIZABLE", "")]
    // SQL/JSON
    [InlineData("json-array", "SELECT JSON_ARRAY(1", ",1", ")")]
    [InlineData("json-names", "SELECT JSON_ARRAY(a", ",a", ")")]
    [InlineData("json-object", "SELECT JSON_OBJECT('x':1", ",'x':1", ")")]
    [InlineData("json-object-names", "SELECT JSON_OBJECT(a:b", ",a:b", ")")]
    [InlineData("json-array-order", "SELECT JSON_ARRAYAGG(a ORDER BY b", ",b", ")")]
    [InlineData("json-empty", "SELECT a IN (1", ",json_object()", ")")]
    [InlineData("json-empty-array", "SELECT a IN (1", ",json_array()", ")")]
    [InlineData("json-typed", "SELECT a IN (1", ",json_array(1)", ")")]
    [InlineData("json-query", "SELECT a IN (1", ",JSON_ARRAY(SELECT 1)", ")")]
    [InlineData("json-values", "SELECT a IN (1", ",JSON_ARRAY(VALUES(1))", ")")]
    [InlineData("json-passing", "SELECT JSON_VALUE(a,'$' PASSING 1 AS a", ",1 AS a", ")")]
    [InlineData("json-columns", "SELECT * FROM JSON_TABLE(a,'$' COLUMNS (a int", ",a int", ")) j")]
    [InlineData("json-nested", "SELECT * FROM JSON_TABLE(a,'$' COLUMNS (x int", ",NESTED PATH '$' COLUMNS (a int)", ")) j")]
    [InlineData("json-ord", "SELECT * FROM JSON_TABLE(a,'$' COLUMNS (a FOR ORDINALITY", ",a FOR ORDINALITY", ")) j")]
    public async Task Parse_RepeatedUnit_ShouldRefuseWithinAllocationLimit(
        string shape, string prefix, string unit, string suffix, string code = "CS05114")
    {
        if (!SqlHeapProcess.IsChild)
        {
            await SqlHeapProcess.RunAsync(_output, 256 * 1024 * 1024, Parse_RepeatedUnit_ShouldRefuseWithinAllocationLimit,
                shape, prefix, unit, suffix, code);
            return;
        }

        // Arrange a full ASCII frame. Keep the suffix intact so a truncated
        // repeat cannot turn a list into an unrelated lexical error.
        string sql = string.Create((int)ProtocolFrameHeader.MaxPayloadLength, (prefix, unit, suffix), static (text, parts) =>
        {
            parts.prefix.CopyTo(text);
            text = text[parts.prefix.Length..];
            while (text.Length >= parts.unit.Length + parts.suffix.Length)
            {
                parts.unit.CopyTo(text);
                text = text[parts.unit.Length..];
            }
            parts.suffix.CopyTo(text);
            text[parts.suffix.Length..].Fill(' ');
        });

        AssertBoundedRefusal(shape, sql, code);
    }

    private void AssertBoundedRefusal(string shape, string sql, string code)
    {
        GC.GetGCMemoryInfo().TotalAvailableMemoryBytes.ShouldBeLessThanOrEqualTo(256L * 1024 * 1024);
        var parser = new SqlQueryParser();
        parser.Parse("SELECT 1;");

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        var statement = parser.Parse(sql);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        var error = statement.Diagnostics.Single(d => d.Severity == DiagnosticSeverity.Error);
        _output.WriteLine($"{shape} allocated {allocated} bytes and reported {error.Code}");
        error.Code.ShouldBe(code);
        allocated.ShouldBeLessThanOrEqualTo(96L * 1024 * 1024);
    }
}
