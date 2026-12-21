using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlCommonTypeParameterTests
{
    public static IEnumerable<object[]> TransparentSources()
    {
        foreach (bool tcp in new[] { false, true })
        {
            foreach (bool populated in new[] { false, true })
            {
                foreach (string sql in new[]
                {
                    "SELECT COALESCE(ABS(unproved_result(id,NULL)),0) FROM t",
                    "SELECT COALESCE(-unproved_result(id,NULL),0) FROM t",
                    "SELECT COALESCE(+unproved_result(id,NULL),0) FROM t",
                    "SELECT COALESCE(DATE_TRUNC('day',unproved_result(id,NULL)),TIMESTAMP '2001-01-01') FROM t",
                    "SELECT COALESCE(MAX(unproved_result(id,NULL)),0) FROM t",
                    "SELECT COALESCE(MIN(unproved_result(id,NULL)),0) FROM t",
                    "SELECT COALESCE(any_value(NULL) OVER (),0) FROM t",
                    "SELECT COALESCE(any_value(NULL),0) FROM t",
                    "SELECT COALESCE(any_value(NULL) OVER (),0) FROM t GROUP BY id",
                    "SELECT COALESCE(MAX(unproved_result(id,NULL)) OVER (),0) FROM t",
                    "SELECT CASE WHEN TRUE THEN 0 ELSE ABS(-unproved_result(id,NULL)) END FROM t",
                    "SELECT COALESCE(ABS(unproved_result(id,NULL)),0) FROM t GROUP BY ABS(unproved_result(id,NULL))",
                    "SELECT COALESCE(ABS(NULLIF(unproved_result(id,NULL),1)),0) FROM t",
                    "SELECT COALESCE(NULLIF(unproved_result(id,NULL),1),0) FROM t GROUP BY NULLIF(unproved_result(id,NULL),1)",
                }) { yield return [sql, populated, tcp]; }
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - CASE/COALESCE: transparent wrappers retain application-source planning refusals (#1788)")]
    [MemberData(nameof(TransparentSources))]
    public Task Plan_TransparentApplicationSource_ShouldRefuseBeforeRows(string sql, bool populated, bool tcp)
        => RunAsync(tcp, async (session, connection, token) =>
        {
            // Arrange: test empty and populated input independently, including grouped window arguments.
            await session.ExecuteAsync("CREATE TABLE t(id INT)", cancellationToken: token);
            if (populated) { await session.ExecuteAsync("INSERT INTO t VALUES(1)", cancellationToken: token); }

            // Act: ExecuteAsync must refuse before a result set can be read.
            string code = await PlanningFailureAsync(session, connection, sql, null, token);

            // Assert
            code.ShouldBe("CS02080");
        });

    public static IEnumerable<object[]> UnsupportedParameters()
    {
        foreach (bool tcp in new[] { false, true })
        {
            foreach (bool populated in new[] { false, true })
            {
                foreach (string sql in new[]
                {
                    "SELECT COALESCE(ABS(@p),0)",
                    "SELECT COALESCE(ABS(@p),0) FROM t",
                    "SELECT COALESCE(MAX(@p),0) FROM t",
                    "SELECT COALESCE(DATE_TRUNC('day',@p),TIMESTAMP '2001-01-01')",
                    "SELECT COALESCE(DATE_TRUNC('day',@p),TIMESTAMP '2001-01-01') FROM t",
                }) { yield return [sql, populated, tcp]; }
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - CASE/COALESCE: unsupported CLR parameters refuse before rows (#1788)")]
    [MemberData(nameof(UnsupportedParameters))]
    public Task Execute_UnsupportedParameterUnderWrapper_ShouldRefuseBeforeRows(string sql, bool populated, bool tcp)
        => RunAsync(tcp, async (session, connection, token) =>
        {
            // Arrange: an unsupported CLR object has no wire representation.
            await session.ExecuteAsync("CREATE TABLE t(id INT)", cancellationToken: token);
            if (populated) { await session.ExecuteAsync("INSERT INTO t VALUES(1)", cancellationToken: token); }
            var parameters = new Dictionary<string, object?> { ["p"] = new object() };

            // Act / Assert: in-process planning refuses; TCP encoding refuses before sending SQL.
            if (connection is null)
            {
                (await PlanningFailureAsync(session, connection, sql, parameters, token)).ShouldBe("CS02080");
            }
            else
            {
                await Should.ThrowAsync<DatabaseTypeException>(() => connection.QueryAsync(sql, parameters, token).AsTask());
            }
        });

    [Theory(DisplayName = "Cohesion Test [Sql] - CASE/COALESCE: NULL parameter values are untyped until CAST (#1788)")]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public Task Execute_PolymorphicParameter_ShouldUseValueTypeOrCast(bool cast, bool nonNull, bool tcp)
        => RunAsync(tcp, async (session, connection, token) =>
        {
            // Arrange
            string sql = cast ? "SELECT COALESCE(pick(CAST(@p AS BIGINT),1),0)" : "SELECT COALESCE(pick(@p,1),0)";
            var parameters = new Dictionary<string, object?> { ["p"] = nonNull ? 5 : null };

            // Act / Assert
            if (!cast && !nonNull)
            { (await PlanningFailureAsync(session, connection, sql, parameters, token)).ShouldBe("CS02080"); }
            else
            {
                var rows = await ReadAsync(session, connection, sql, parameters, token);
                rows.ShouldBe(new object?[][] { [cast ? (object)(nonNull ? 5L : 0L) : 5] });
            }
        });

    public static IEnumerable<object[]> NullControls()
    {
        foreach (bool tcp in new[] { false, true })
        {
            foreach (string expression in new[]
            {
                "ABS(NULL)", "ABS(NULLIF(NULL,1))", "ABS(@p)", "DATE_TRUNC('day',@p)",
                "-NULL", "+NULL", "MAX(NULL)", "MIN(NULL)", "MAX(NULL) OVER ()",
            }) { yield return [expression, tcp]; }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - CASE/COALESCE: transparent NULL forms keep their values in process and over TCP (#1788)")]
    [MemberData(nameof(NullControls))]
    public Task Execute_TransparentNullControl_ShouldReturnValue(string expression, bool tcp)
        => RunAsync(tcp, async (session, connection, token) =>
        {
            // Arrange
            await session.ExecuteAsync("CREATE TABLE t(id INT)", cancellationToken: token);
            await session.ExecuteAsync("INSERT INTO t VALUES(1)", cancellationToken: token);
            var parameters = new Dictionary<string, object?> { ["p"] = null };
            string fallback = expression.StartsWith("DATE_TRUNC", StringComparison.Ordinal) ? "TIMESTAMP '2001-01-01'" : "2";

            // Act
            var value = await ReadAsync(session, connection, "SELECT " + expression + " FROM t", parameters, token);
            var coalesced = await ReadAsync(session, connection, $"SELECT COALESCE({expression},{fallback}) FROM t", parameters, token);

            // Assert
            value.ShouldBe(new object?[][] { [null] });
            object expected = fallback.StartsWith("TIMESTAMP", StringComparison.Ordinal) ? new DateTime(2001, 1, 1)
                : expression is "ABS(NULL)" or "ABS(@p)" ? 2d : (object)2;
            coalesced.ShouldBe(new object?[][] { [expected] });
        });

    public static IEnumerable<object[]> ApplicationSources()
    {
        foreach (bool tcp in new[] { false, true })
        {
            yield return ["SELECT COALESCE((SELECT unproved_result(1,NULL)),0) FROM t", tcp, 1d];
            yield return ["SELECT COALESCE(v,0) FROM viewed", tcp, 1d];
            yield return ["WITH q AS (SELECT unproved_result(id,NULL) AS v FROM t) SELECT COALESCE(v,0) FROM q", tcp, 1d];
            yield return ["SELECT COALESCE(v,0) FROM (SELECT id,unproved_result(id,NULL) AS v FROM t) q", tcp, 1d];
            yield return ["SELECT unproved_result(id,NULL) AS v FROM t ORDER BY COALESCE(v,0)", tcp, 1d];
            yield return ["SELECT COALESCE(1 IN (SELECT unproved_result(id,NULL) FROM t),FALSE)", tcp, true];
            yield return ["SELECT COALESCE(1 = ANY(SELECT unproved_result(id,NULL) FROM t),FALSE)", tcp, true];
            foreach (var (expression, expected) in new (string, object)[]
            {
                ("unproved_result(id,NULL) + 1", 2m),
                ("unproved_result(id,NULL) + 1.0", 2m),
                ("unproved_result(id,NULL) + unproved_result(id,NULL)", 2m),
                ("ROUND(unproved_result(id,NULL))", 1d),
                ("POWER(unproved_result(id,NULL),2)", 1d),
                ("MOD(unproved_result(id,NULL),2)", 1d),
                ("FLOOR(unproved_result(id,NULL))", 1d),
                ("CEIL(unproved_result(id,NULL))", 1d),
                ("CEILING(unproved_result(id,NULL))", 1d),
            }) { yield return [$"SELECT COALESCE({expression},0) FROM t", tcp, expected]; }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Application results need an element type through computed expressions and query outputs")]
    [MemberData(nameof(ApplicationSources))]
    public Task Plan_ApplicationSource_ShouldRequireElementType(string sql, bool tcp, object expected)
        => RunAsync(tcp, async (session, connection, token) =>
        {
            // Arrange. The function returns DOUBLE when called on a NULL of that type.
            await session.ExecuteAsync("CREATE TABLE t(id INT)", cancellationToken: token);
            if (sql.EndsWith("FROM viewed", StringComparison.Ordinal))
            {
                await session.ExecuteAsync("CREATE VIEW viewed AS SELECT unproved_result(id,NULL) AS v FROM t", cancellationToken: token);
                await session.ExecuteAsync("CREATE VIEW typed AS SELECT unproved_result(id,NULL::DOUBLE PRECISION) AS v FROM t", cancellationToken: token);
            }
            string resolved = sql.Replace("NULL", "NULL::DOUBLE PRECISION", StringComparison.Ordinal)
                .Replace("FROM viewed", "FROM typed", StringComparison.Ordinal);

            // Act / Assert. Empty input distinguishes planning from a failure during materialization.
            (await PlanningFailureAsync(session, connection, sql, null, token)).ShouldBe("CS02080");
            await session.ExecuteAsync("INSERT INTO t VALUES(1)", cancellationToken: token);
            for (int pass = 0; pass < 3; pass++)
            {
                if (pass == 2) { await session.ExecuteAsync("CREATE FUNCTION extra() RETURNS INT RETURN 1", cancellationToken: token); }
                (await PlanningFailureAsync(session, connection, sql, null, token)).ShouldBe("CS02080");
                (await ReadAsync(session, connection, resolved, null, token)).ShouldBe(new object?[][] { [expected] });
            }
        });

    [Fact(DisplayName = "Cohesion Test [Sql] - CASE/COALESCE: Decimal ELSE identity conversion folds to a constant (#1788)")]
    public void Bind_DecimalCaseElse_ShouldFoldConstant()
    {
        // Arrange: inspect the bound tree, since an identity cast need not allocate even when evaluated.
        var syntax = ((SqlSelectExpression)SqlQueryRequest.FromSql("SELECT CASE WHEN flag THEN amount ELSE 0.0 END").Statement.SqlExpression)
            .Columns.Single().Expression;
        var evaluator = new SqlExpressionEvaluator([new SqlCatalogColumn("flag", new(DatabaseType.Boolean)),
            new SqlCatalogColumn("amount", new(DatabaseType.Decimal))], null);

        // Act
        var bound = evaluator.Bind(syntax).ShouldBeOfType<SqlBoundCase>();

        // Assert
        bound.ElseResult.ShouldBeOfType<SqlBoundConstant>().Value.ShouldBe(0m);
    }

    private static async Task RunAsync(bool tcp, Func<SqlDatabaseSession, SqlConnection?, CancellationToken, Task> action)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var builder = SqlDatabaseEngine.CreateBuilder("common-sources");
        builder.Functions.Add(new HashUnprovedResultFunction(true));
        builder.Functions.Add(new CommonTypeAnyValueFunction());
        builder.Functions.Add(new CommonTypePickFunction());
        await using var engine = await builder.BuildAsync(timeout.Token);
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        if (!tcp) { await action(session, null, timeout.Token); return; }
        await using var listener = TcpConnectionListener.Create(options => options.EndPoint = new IPEndPoint(IPAddress.Loopback, 0));
        await using var server = SqlDatabaseServer.Create(engine, new() { Listener = listener });
        await server.StartAsync(timeout.Token);
        await using var client = SqlClient.Create(new()
        {
            Settings = new DatabaseConnectionSettings { Database = "db", Principal = "common-types", EndPoint = listener.EndPoint },
            ConnectionFactory = new TcpConnectionFactory(),
        });
        await using var connection = await client.ConnectAsync(timeout.Token);
        await action(session, connection, timeout.Token);
    }

    private static async Task<string> PlanningFailureAsync(SqlDatabaseSession session, SqlConnection? connection, string sql,
        IReadOnlyDictionary<string, object?>? parameters, CancellationToken token)
    {
        if (connection is not null)
        {
            var failure = await Should.ThrowAsync<SqlClientException>(() => connection.QueryAsync(sql, parameters, token).AsTask());
            return failure.Diagnostics.ShouldHaveSingleItem().Code!;
        }
        var localFailure = await Should.ThrowAsync<DatabaseException>(async () =>
        { await using var rows = (DatabaseResultSet)await session.ExecuteAsync(sql, parameters, token); });
        return localFailure.Diagnostics.ShouldHaveSingleItem().Code!;
    }

    private static async Task<object?[][]> ReadAsync(SqlDatabaseSession session, SqlConnection? connection, string sql,
        IReadOnlyDictionary<string, object?>? parameters, CancellationToken token)
    {
        if (connection is not null)
        {
            var rows = await connection.QueryAsync(sql, parameters, token);
            return rows.Select(row => Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray()).ToArray();
        }
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, parameters, token);
        var values = new List<object?[]>();
        await foreach (var row in result.GetRowsAsync(token))
        { values.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray()); }
        return values.ToArray();
    }
}
