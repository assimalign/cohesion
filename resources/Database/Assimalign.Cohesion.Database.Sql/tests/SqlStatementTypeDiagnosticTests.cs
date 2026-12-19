using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Client.Tests;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlStatementTypeDiagnosticTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Group key matching locates the unknown collation name")]
    [InlineData("SELECT 'x' COLLATE missing GROUP BY 'x' COLLATE binary", "missing")]
    [InlineData("SELECT 'x' COLLATE /* name */ \"Mi\"\"ss\" GROUP BY ROLLUP('x' COLLATE binary)", "\"Mi\"\"ss\"")]
    [InlineData("SELECT SUM(nextval('s'))::text COLLATE binary ORDER BY SUM(nextval('s'))::text COLLATE \"Missing\" DESC", "\"Missing\"")]
    public async Task ExecuteAsync_UnknownGroupKeyCollation_ShouldLocateName(string sql, string name)
    {
        // Arrange
        var token = TestTimeout.Token();
        await using var engine = SqlDatabaseEngine.Create("group-collation", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE SEQUENCE s", cancellationToken: token);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync(sql, cancellationToken: token).AsTask());

        // Assert
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CS01052");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.Location.ShouldBe(DiagnosticLocation.Absolute);
        diagnostic.Start.ShouldBe(sql.IndexOf(name, StringComparison.Ordinal));
        diagnostic.End.ShouldBe(diagnostic.Start + name.Length);
        failure.InnerException.ShouldBeOfType<DatabaseTypeException>();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - An unclassified type failure retains its cause and statement span")]
    public async Task ExecuteAsync_UnclassifiedTypeFailure_ShouldLocateInternalError()
    {
        // Arrange
        var token = TestTimeout.Token();
        await using var engine = SqlDatabaseEngine.Create("type-failure", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        var request = SqlQueryRequest.FromSql("  CREATE TABLE t(id INT)");
        var location = request.Statement.SqlExpression.Location!;
        var cause = new DatabaseTypeException(ErrorMessages.InvalidArray);
        session.ResultPreparation = new SqlResultPreparation(() => throw cause);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync(request, token).AsTask());

        // Assert
        failure.InnerException.ShouldBeSameAs(cause);
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CS05060");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.Location.ShouldBe(DiagnosticLocation.Absolute);
        diagnostic.Start.ShouldBe(location.Start);
        diagnostic.End.ShouldBe(location.End);
        diagnostic.Line.ShouldBe(location.StartLine);
        session.ResultPreparation = null;
        await session.ExecuteAsync(request, token);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - TCP statement type failures keep the same session ready")]
    [InlineData("SELECT DISTINCT bad_text(@id)", "CS05060")]
    [InlineData("SELECT id FROM users ORDER BY bad_text(id)", "CS05060")]
    [InlineData("SELECT name COLLATE missing FROM users GROUP BY name COLLATE binary", "CS01052")]
    [InlineData("COPY (SELECT DISTINCT bad_text(id) FROM users) TO STDOUT", "CS05060")]
    public async Task ExecuteAsync_TypeFailureBeforeDelivery_ShouldKeepTcpSession(string sql, string code)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var builder = SqlDatabaseEngine.CreateBuilder("type-wire");
        builder.Functions.Add(SqlScalarFunction.Create("bad_text", (long id) => id == 1 ? "\ud800" : "valid"));
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: true, engine: builder.Build());
        await using var connection = await harness.Client.ConnectAsync(token);
        var session = harness.Server.Sessions.ShouldHaveSingleItem();

        // Act
        var failure = await Should.ThrowAsync<SqlClientException>(async () =>
        {
            if (sql.StartsWith("COPY", StringComparison.Ordinal)) { await connection.CopyToAsync(sql, Stream.Null, token); }
            else
            {
                var parameters = sql.Contains('@') ? new Dictionary<string, object?> { ["id"] = 1 } : null;
                await connection.QueryAsync(sql, parameters, token);
            }
        });

        // Assert
        failure.Kind.ShouldBe(SqlClientErrorKind.ExecutionFailure);
        failure.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        failure.ConnectionUsable.ShouldBeTrue();
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        (await connection.QueryAsync("SELECT 1", cancellationToken: token))[0][0].ShouldBe(1);
        harness.Server.Sessions.ShouldHaveSingleItem().Id.ShouldBe(session.Id);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Invalid stored values report an input error before writing")]
    [InlineData("TEXT", "INSERT INTO t VALUES (@v)")]
    [InlineData("TEXT[]", "INSERT INTO t VALUES (ARRAY[@v])")]
    [InlineData("CHAR(4) UNIQUE", "INSERT INTO t VALUES (@v) ON CONFLICT DO NOTHING")]
    [InlineData("GEOMETRY", "INSERT INTO t VALUES (@v)")]
    public async Task ExecuteAsync_InvalidStoredValue_ShouldReportInvalidRepresentation(string type, string sql)
    {
        // Arrange
        var token = TestTimeout.Token();
        await using var engine = SqlDatabaseEngine.Create("store-type", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync($"CREATE TABLE t(v {type})", cancellationToken: token);
        object value = type == "GEOMETRY" ? DatabaseGeometry.Create(DatabaseGeometryKind.LineString, [new(0, 0)]) : "\ud800";
        var parameters = new Dictionary<string, object?> { ["v"] = value };

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync(sql, parameters, token).AsTask());

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02022");
        failure.InnerException.ShouldBeOfType<DatabaseTypeException>();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Array binding reports the SQL error for the offending operand")]
    [InlineData("SELECT ST_Point(1,2) = ANY('{}')", "CS05057")]
    [InlineData("SELECT ST_Point(1,2)::geography <> ALL('{}')", "CS05057")]
    [InlineData("SELECT * FROM (VALUES (ARRAY[1]), ('oops')) AS t(v)", "CS02096")]
    [InlineData("SELECT LAG(ARRAY[1],1,'oops') OVER ()", "CS02096")]
    [InlineData("SELECT LEAD('oops',1,ARRAY[1]) OVER ()", "CS02096")]
    public async Task ExecuteAsync_InvalidArrayOperand_ShouldReportSqlDiagnostic(string sql, string code)
    {
        // Arrange
        var token = TestTimeout.Token();
        await using var engine = SqlDatabaseEngine.Create("array-type", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync(sql, cancellationToken: token).AsTask());

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Array coercion retains the element type through projection")]
    [InlineData("SELECT v FROM (VALUES (CASE WHEN TRUE THEN ARRAY[2] END)) AS t(v)")]
    [InlineData("SELECT v FROM (VALUES ('{2}'), (ARRAY[1])) AS t(v) WHERE v[1]=2")]
    [InlineData("SELECT LAG(ARRAY[1],1,'{2}') OVER ()")]
    [InlineData("SELECT LEAD('{1}',1,ARRAY[2]) OVER ()")]
    public async Task QueryAsync_InferredArrayType_ShouldReturnTypedArray(string sql)
    {
        // Arrange
        var token = TestTimeout.Token();
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: true);
        await using var connection = await harness.Client.ConnectAsync(token);

        // Act
        var rows = await connection.QueryAsync(sql, cancellationToken: token);

        // Assert
        rows.Columns[0].ElementType.ShouldBe(DatabaseType.Int32);
        rows.Count.ShouldBe(1);
        rows[0][0].ShouldBeOfType<int?[]>().ShouldBe(new int?[] { 2 });
    }
}
