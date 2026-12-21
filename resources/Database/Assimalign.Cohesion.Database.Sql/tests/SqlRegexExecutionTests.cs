using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlRegexExecutionTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Regex: constant failures precede reads and identify the operator")]
    [InlineData("s ~ '(?=a)'", "~", "CS02085")]
    [InlineData("s !~* '(a)\\1'", "!~*", "CS02085")]
    [InlineData("s ~ ('(' || '?=a)')", "~", "CS02085")]
    [InlineData("s ~ '(?=a)'::TEXT", "~", "CS02085")]
    [InlineData("s ~ 'a{65535}'", "~", "CS02086")]
    [InlineData("s SIMILAR TO '%' ESCAPE 'xx'", "SIMILAR", "CS02034")]
    [InlineData("s SIMILAR TO '%' ESCAPE ('x' || 'x')", "SIMILAR", "CS02034")]
    [InlineData("s ~ 42", "~", "CS02087")]
    [InlineData("1 !~ 'p'", "!~", "CS02087")]
    [InlineData("s SIMILAR TO 'a' ESCAPE 0", "SIMILAR", "CS02087")]
    [InlineData("s ~ ('a'::JSON)", "~", "CS02087")]
    [InlineData("s COLLATE case_insensitive ~ 'a'", "~", "CS02088")]
    [InlineData("s ~ 'a' COLLATE case_insensitive", "~", "CS02088")]
    [InlineData("s SIMILAR TO '%' COLLATE case_accent_insensitive", "SIMILAR", "CS02088")]
    public async Task Execute_InvalidConstant_ShouldRefuseBeforeScanAsync(string expression, string op, string code)
    {
        // Arrange
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE t (s TEXT)");
        await SqlPredicateExecutionTests.ExecuteAsync(session, "INSERT INTO t VALUES ('a')");
        string sql = "SELECT " + expression + " FROM t";

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.RowsAsync(session, sql));

        // Assert
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(code);
        diagnostic.Start.ShouldBe(sql.IndexOf(op, StringComparison.Ordinal));
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(0);
        session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Regex: a row-dependent escape cannot defer the raw pattern length limit")]
    public async Task Execute_ConstantOversizeWithColumnEscape_ShouldRefuseBeforeScanAsync()
    {
        // Arrange
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE t (s TEXT, esc TEXT)");
        await SqlPredicateExecutionTests.ExecuteAsync(session, "INSERT INTO t VALUES ('a','!')");
        string sql = "SELECT s SIMILAR TO '" + new string('a', SqlRegexPattern.MaxLength + 1) + "' ESCAPE esc FROM t";

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.RowsAsync(session, sql));

        // Assert
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CS02086");
        diagnostic.Start.ShouldBe(sql.IndexOf("SIMILAR", StringComparison.Ordinal));
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Regex: explicit binary collation and padded character operands follow PostgreSQL")]
    public async Task Execute_TextCollationsAndPadding_ShouldRespectOperandRolesAsync()
    {
        // Arrange
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE t (s TEXT COLLATE case_insensitive, p TEXT)");
        await SqlPredicateExecutionTests.ExecuteAsync(session, "INSERT INTO t VALUES ('x', '^x$')");

        // Act
        var rows = await SqlPredicateExecutionTests.RowsAsync(session,
            "SELECT s COLLATE binary ~ p, s ~ p COLLATE binary, 'x'::CHAR(4) ~ '^x$', 'x'::CHAR(4) ~ '^x   $', " +
            "'x' ~ 'x'::CHAR(4), 'x'::CHAR(4) SIMILAR TO 'x' FROM t");

        // Assert
        rows.ShouldHaveSingleItem().ShouldBe(new object?[] { true, true, false, true, true, false });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Regex: dynamic pattern hits and failures release the statement's grant")]
    public async Task Execute_DynamicPatterns_ShouldShareOnlyWithinStatementAsync()
    {
        // Arrange
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE t (s TEXT, p TEXT)");
        await SqlPredicateExecutionTests.ExecuteAsync(session, "INSERT INTO t VALUES ('a','a'),('b','a'),('a','a')");

        // Act / Assert
        for (int run = 0; run < 2; run++)
        {
            (await SqlPredicateExecutionTests.RowsAsync(session, "SELECT s ~ p FROM t")).Count.ShouldBe(3);
            var metrics = session.LastStatementMetrics!;
            var cache = SqlJsonPathExecution.RegexCacheFor(metrics).ShouldNotBeNull();
            cache.Compilations.ShouldBe(1);
            cache.Hits.ShouldBe(2);
            cache.Count.ShouldBe(0);
            metrics.HashMemoryBytes.ShouldBe(0);
        }
        await SqlPredicateExecutionTests.ExecuteAsync(session, "INSERT INTO t VALUES ('x','(?=a)')");
        var failure = await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.RowsAsync(session, "SELECT s ~ p FROM t"));
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02085");
        session.LastStatementMetrics!.RecordsExamined.ShouldBeGreaterThan(0);
        session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
        SqlJsonPathExecution.RegexCacheFor(session.LastStatementMetrics)!.Count.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Regex: a refused long subject reports the operator span and releases its matcher")]
    public async Task Execute_OverBudgetSubject_ShouldLocateWorkRefusalAsync()
    {
        // Arrange
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        const string sql = "SELECT @subject !~* 'a'";
        var parameters = new Dictionary<string, object?> { ["subject"] = new string('b', 500001) };

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync(sql, parameters, cancellationToken: CancellationToken.None));

        // Assert
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CS05099");
        diagnostic.Start.ShouldBe(sql.IndexOf("!~*", StringComparison.Ordinal));
        diagnostic.End.ShouldBe(diagnostic.Start + 3);
        var metrics = session.LastStatementMetrics!;
        SqlJsonPathExecution.RegexCacheFor(metrics)!.LastWork.ShouldBeGreaterThan(SqlRegexCache.WorkLimit);
        metrics.HashMemoryBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Regex: cancellation after a match discards the statement cache")]
    public async Task Execute_CancelledMatch_ShouldReleaseStatementGrantAsync()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        var builder = SqlDatabaseEngine.CreateBuilder("regex");
        int calls = 0;
        builder.Functions.Add(SqlScalarFunction.Create<string, string>("observe", value =>
        {
            if (++calls == 2) { cancellation.Cancel(); }
            return value;
        }, SqlFunctionVolatility.Volatile));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE t (s TEXT)");
        await SqlPredicateExecutionTests.ExecuteAsync(session, "INSERT INTO t VALUES ('a'),('b'),('c')");

        // Act
        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await session.ExecuteAsync("SELECT observe(s) ~ 'a' FROM t", cancellationToken: cancellation.Token));

        // Assert
        calls.ShouldBe(2);
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        var cache = SqlJsonPathExecution.RegexCacheFor(session.LastStatementMetrics).ShouldNotBeNull();
        cache.Compilations.ShouldBe(1);
        cache.Count.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Regex: preflight and EXPLAIN release the cache when execution never starts")]
    public async Task Execute_PlanningOnly_ShouldReleaseCompiledPatternsAsync()
    {
        // Arrange
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act / Assert
        await SqlPredicateExecutionTests.RowsAsync(session, "EXPLAIN SELECT 'a' ~ 'a'");
        VerifyReleased();
        var failure = await Should.ThrowAsync<DatabaseException>(() =>
            SqlPredicateExecutionTests.RowsAsync(session, "SELECT 'a' ~ 'a', 'q' ~ '(?=q)'"));
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02085");
        VerifyReleased();

        void VerifyReleased()
        {
            var metrics = session.LastStatementMetrics!;
            metrics.HashMemoryBytes.ShouldBe(0);
            var cache = SqlJsonPathExecution.RegexCacheFor(metrics).ShouldNotBeNull();
            cache.Compilations.ShouldBe(1);
            cache.Count.ShouldBe(0);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Regex: the compiling pattern and transient match buffer share the statement grant")]
    public void Match_GrantBoundaries_ShouldReserveAndReleaseAllBuffers()
    {
        // Arrange
        var probe = SqlRegexPattern.Compile("a", false, null);
        long entry = 384 + 96 + 2 + probe.EstimatedBytes;
        long buffer = 24 + 2 * probe.MatchBufferLength(1);

        // Act / Assert
        Verify(entry - 1, false, false);
        Verify(entry + buffer - 1, true, false);
        Verify(entry + buffer, true, true);

        void Verify(long budget, bool compiles, bool matches)
        {
            var metrics = new SqlStatementMetrics();
            using (var cache = new SqlRegexCache(metrics, budget, default))
            {
                if (compiles)
                {
                    var pattern = cache.Get("a", false, null, Collation.Binary);
                    if (matches) { cache.Match(pattern, "a").ShouldBeTrue(); }
                    else { Should.Throw<DatabaseException>(() => cache.Match(pattern, "a")).Diagnostics[0].Code.ShouldBe("CS05067"); }
                    metrics.HashMemoryBytes.ShouldBe(entry);
                }
                else
                {
                    Should.Throw<DatabaseException>(() => cache.Get("a", false, null, Collation.Binary)).Diagnostics[0].Code.ShouldBe("CS05067");
                    cache.Count.ShouldBe(0);
                }
            }
            metrics.HashMemoryBytes.ShouldBe(0);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Scalar regex argument validation precedes the table scan")]
    [InlineData("regexp_like(s, 'a', 'iz')", "CS02089")]
    [InlineData("regexp_like(s, NULLIF('(', 'x'))", "CS02085")]
    [InlineData("regexp_like(s, 'a', CAST(EXTRACT(YEAR FROM DATE '2000-01-01') AS TEXT))", "CS02089")]
    [InlineData("regexp_like(s, CAST('[\"(\"]' AS JSON) ->> 0)", "CS02085")]
    [InlineData("regexp_replace(s, 'a', '', '2')", "CS02089")]
    [InlineData("regexp_like(s, 'a', 'g')", "CS02089")]
    [InlineData("regexp_count(s, 'a', 1, 'g')", "CS02089")]
    [InlineData("regexp_instr(s, 'a', 1, 1, 0, 'g')", "CS02089")]
    [InlineData("regexp_substr(s, 'a', 1, 1, 'g')", "CS02089")]
    [InlineData("regexp_substr(s, 'a', 1, 1, 'qx')", "CS02085")]
    [InlineData("regexp_count(s, 'a', 1, 'pq')", "CS02085")]
    [InlineData("regexp_replace(s, 'a', 'x', 0)", "CS02090")]
    [InlineData("regexp_replace(s, 'a', 'x', 1, -1)", "CS02090")]
    [InlineData("regexp_instr(s, 'a', 1, 0)", "CS02090")]
    [InlineData("regexp_instr(s, 'a', 1, 1, 2)", "CS02090")]
    [InlineData("regexp_instr(s, 'a', 1, 1, 0, '', -1)", "CS02090")]
    [InlineData("regexp_count(s, 'a', -1)", "CS02090")]
    [InlineData("regexp_substr(s, 'a', 1, 0)", "CS02090")]
    [InlineData("regexp_substr(s, 'a', 1, 1, '', -1)", "CS02090")]
    [InlineData("regexp_like(s COLLATE case_insensitive, 'a')", "CS02088")]
    [InlineData("regexp_count(s, 'a' COLLATE case_insensitive)", "CS02088")]
    [InlineData("regexp_like(s, 'a', 'i' COLLATE case_insensitive)", "CS02088")]
    [InlineData("regexp_replace(s, 'a', 'x' COLLATE case_insensitive)", "CS02088")]
    [InlineData("regexp_like(s)", "CS01006")]
    [InlineData("regexp_count(s, 'a', TRUE)", "CS01006")]
    public async Task Execute_InvalidRegexFunctionArgument_ShouldRefuseBeforeScan(string expression, string code)
    {
        // Arrange
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE t (s TEXT)");
        await SqlPredicateExecutionTests.ExecuteAsync(session, "INSERT INTO t VALUES ('a')");

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() =>
            SqlPredicateExecutionTests.RowsAsync(session, "SELECT " + expression + " FROM t"));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Empty-table regex validation differs from PostgreSQL's empty result")]
    [InlineData("regexp_count(s, '(')", "CS02085")]
    [InlineData("regexp_like(s, 'a', 'z')", "CS02089")]
    [InlineData("regexp_instr(s, 'a', 0)", "CS02090")]
    public async Task Execute_RegexFunctionOverEmptyTable_ShouldValidateConstantArguments(string expression, string expected)
    {
        // PostgreSQL 16.15 returns zero rows for each SELECT over an empty table with a TEXT column.
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE regex_empty (s TEXT)");

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(() =>
            SqlPredicateExecutionTests.RowsAsync(session, "SELECT " + expression + " FROM regex_empty"));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(expected);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Regex functions reject conflicting explicit collations in either order")]
    public async Task Execute_RegexFunctionConflictingCollations_ShouldRejectBothOrders()
    {
        // PostgreSQL 16.15 reports 42P21 for conflicting explicit collations, including "C" and "POSIX".
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        var first = await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.RowsAsync(session,
            "SELECT regexp_like('a' COLLATE binary, 'a' COLLATE case_insensitive)"));
        var second = await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.RowsAsync(session,
            "SELECT regexp_like('a' COLLATE case_insensitive, 'a' COLLATE binary)"));

        // Assert
        first.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02100");
        second.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02100");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - REGEXP_REPLACE admits its exact UTF-16 output ceiling, then refuses before scanning")]
    public async Task Execute_RegexReplacementOutput_ShouldEnforceExactLimit()
    {
        // Arrange
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE t (id INT)");
        await SqlPredicateExecutionTests.ExecuteAsync(session, "INSERT INTO t VALUES (1)");
        const string sql = "SELECT regexp_replace('aa', 'a', @replacement, 'g') FROM t";
        var parameters = new Dictionary<string, object?> { ["replacement"] = new string('x', 524288) };

        // Act / Assert
        await using (var result = (DatabaseResultSet)await session.ExecuteAsync(sql, parameters, cancellationToken: CancellationToken.None))
        {
            await foreach (var row in result.GetRowsAsync(CancellationToken.None))
            {
                ((string)row.GetValue(0)!).Length.ShouldBe(1048576);
            }
        }
        parameters["replacement"] = new string('x', 524289);
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync(sql, parameters, cancellationToken: CancellationToken.None));
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02002");
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(0);
        session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - REGEXP_INSTR positions count scalars in subject and capture")]
    public async Task Execute_RegexFunctionSupplementarySubject_ShouldReturnScalarOffsets()
    {
        // Arrange
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        var rows = await SqlPredicateExecutionTests.RowsAsync(session,
            "SELECT regexp_instr('😀a𐐀', 'a(𐐀)', 2, 1, 0, '', 1), " +
            "regexp_instr('😀a𐐀', 'a(𐐀)', 2, 1, 1, '', 1), regexp_count('😀a𐐀', '', 2)");

        // Assert
        rows.ShouldHaveSingleItem().ShouldBe(new object?[] { 3, 4, 3 });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A row's regex flags determine pattern interpretation and cache identity")]
    public async Task Execute_RegexFlagsColumn_ShouldValidateEachDistinctMode()
    {
        // Arrange
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE t (id INT, flags TEXT)");
        await SqlPredicateExecutionTests.ExecuteAsync(session, "INSERT INTO t VALUES (1, 'q'), (2, 'c'), (3, 'q')");
        const string sql = "SELECT regexp_count('a.b', '.', 1, flags) FROM t ORDER BY id";

        // Act
        var rows = await SqlPredicateExecutionTests.RowsAsync(session, sql);
        var cache = SqlJsonPathExecution.RegexCacheFor(session.LastStatementMetrics!)!;
        await SqlPredicateExecutionTests.ExecuteAsync(session, "INSERT INTO t VALUES (4, 'az')");
        var failure = await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.RowsAsync(session, sql));

        // Assert
        rows.ShouldBe(new object?[][] { [1], [3], [1] });
        cache.Compilations.ShouldBe(2);
        cache.Hits.ShouldBeGreaterThanOrEqualTo(1);
        cache.Count.ShouldBe(0);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02089");
        session.LastStatementMetrics!.RecordsExamined.ShouldBeGreaterThan(0);
        session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Constant oversized regex fails even with flags supplied by the row")]
    public async Task Execute_RegexOversizeAndColumnFlags_ShouldRefuseBeforeScan()
    {
        // Arrange
        await using var engine = SqlPredicateExecutionTests.CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SqlPredicateExecutionTests.ExecuteAsync(session, "CREATE TABLE t (s TEXT, flags TEXT)");
        await SqlPredicateExecutionTests.ExecuteAsync(session, "INSERT INTO t VALUES ('x','q')");
        string sql = "SELECT regexp_like(s, '" + new string('x', SqlRegexPattern.MaxLength + 1) + "', flags) FROM t";

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => SqlPredicateExecutionTests.RowsAsync(session, sql));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02086");
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A regex called by the shared row evaluator propagates statement cancellation")]
    public void Evaluate_RegexWithCanceledStatementGrant_ShouldPropagateCancellation()
    {
        // Arrange
        var function = (SqlRegexpFunction)SqlFunctionCatalog.Standard.GetOverloads("REGEXP_COUNT")[0];
        var call = new SqlBoundRegexpCall(function, [new SqlBoundColumn(0), new SqlBoundConstant(".")],
            new SqlBoundCollation(Collation.Binary), default, default, null, null);
        using var cancel = new CancellationTokenSource();
        using var statement = new SqlJsonPathExecution(cancellationToken: cancel.Token);
        statement.Enter();
        var evaluator = SqlExpressionEvaluator.ForExecution(null);

        // Act
        cancel.Cancel();
        var failure = Should.Throw<OperationCanceledException>(() => evaluator.Evaluate(call, ["abc"]));

        // Assert
        failure.CancellationToken.ShouldBe(cancel.Token);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Regex admission preserves ordinary immutable folding and row-time application casts")]
    public async Task Bind_RegexWithApplicationArguments_ShouldPreserveCallbackTiming()
    {
        // Arrange
        int calls = 0, casts = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("regex-application");
        builder.Functions.Add(SqlScalarFunction.Create<string, string>("app_pattern", value => { calls++; return value; },
            SqlFunctionVolatility.Immutable));
        builder.Types.AddCast(SqlCast.Create<bool, int>(SqlType.Boolean, SqlType.Integer,
            value => { casts++; return value ? 1 : 2; }, SqlCastContext.Explicit));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        await SqlPredicateExecutionTests.ExecuteAsync(session,
            "CREATE TABLE t(s TEXT CHECK (regexp_count(s, app_pattern('a')) > 0))");
        const string query = "SELECT regexp_count(s, 'a', CAST(TRUE AS INTEGER)) FROM t";
        (await SqlPredicateExecutionTests.RowsAsync(session, query)).ShouldBeEmpty();

        // Assert
        // The ordinary immutable call folder evaluates app_pattern('a') once when
        // creating the CHECK. Regex preflight and later inserts reuse its value.
        calls.ShouldBe(1);
        casts.ShouldBe(0);
        await SqlPredicateExecutionTests.ExecuteAsync(session, "INSERT INTO t VALUES ('abc')");
        calls.ShouldBe(1);
        (await SqlPredicateExecutionTests.RowsAsync(session, query)).ShouldHaveSingleItem()[0].ShouldBe(1);
        casts.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Regex: cache separates flags and escapes and evicts the least recently used pattern")]
    public void Get_RepeatedAndEvictedPatterns_ShouldObserveCapacity()
    {
        // Arrange
        var metrics = new SqlStatementMetrics();
        using var cache = new SqlRegexCache(metrics, 64L * 1024 * 1024, default);
        var first = cache.Get("a", false, null, Collation.Binary);

        // Act / Assert
        cache.Get("a", true, null, Collation.Binary).ShouldNotBeSameAs(first);
        cache.Get("a", false, "", Collation.Binary).ShouldNotBeSameAs(first);
        cache.Get("a", false, "!", Collation.Binary).ShouldNotBeSameAs(first);
        for (int i = 4; i < SqlRegexCache.Capacity; i++) { cache.Get("q" + i, false, null, Collation.Binary); }
        cache.Count.ShouldBe(32);
        cache.Evictions.ShouldBe(0);
        cache.Get("a", false, null, Collation.Binary).ShouldBeSameAs(first);
        cache.Get("overflow", false, null, Collation.Binary);
        cache.Evictions.ShouldBe(1);
        cache.Get("a", false, null, Collation.Binary).ShouldBeSameAs(first);
        cache.Get("a", true, null, Collation.Binary);
        cache.Evictions.ShouldBe(2);
        cache.Dispose();
        metrics.HashMemoryBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Regex: work admission charges the same exact product on every evaluation")]
    public void Match_BudgetBoundary_ShouldRecordDeterministicWork()
    {
        // Arrange
        using var cache = new SqlRegexCache(new SqlStatementMetrics(), 64L * 1024 * 1024, default);
        var compiled = cache.Get("x", false, null, Collation.Binary);
        int length = (int)(SqlRegexCache.WorkLimit / compiled.WorkSize) - 1;
        string accepted = new('x', length);

        // Act / Assert
        cache.Match(compiled, accepted).ShouldBeTrue();
        cache.LastWork.ShouldBe((length + 1L) * compiled.WorkSize);
        for (int i = 0; i < 2; i++)
        {
            var failure = Should.Throw<DatabaseException>(() => cache.Match(compiled, accepted + "x"));
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05099");
            cache.LastWork.ShouldBe((length + 2L) * compiled.WorkSize);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Regex: skipping the cache reservation violates the retained-byte invariant")]
    public void Get_CacheChargeMutant_ShouldFailRetainedByteInvariant()
    {
        // Arrange / Act / Assert
        Verify(false);
        Should.Throw<ShouldAssertException>(() => Verify(true));

        static void Verify(bool skip)
        {
            var metrics = new SqlStatementMetrics();
            using var cache = new SqlRegexCache(metrics, 64L * 1024 * 1024, default, skipCacheChargeForTest: skip);
            var compiled = cache.Get("abc", false, "", Collation.Binary);
            metrics.HashMemoryBytes.ShouldBe(384 + 96 + 6 + 32 + compiled.EstimatedBytes);
            cache.Dispose();
            metrics.HashMemoryBytes.ShouldBe(0);
        }
    }
}
