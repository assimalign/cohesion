using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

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
    [InlineData("s COLLATE invariant ~ 'a'", "~", "CS02088")]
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
