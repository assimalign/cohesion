using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlTableFunctionScopeTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Aggregate scope discovery defers lateral binding until the preceding input is available")]
    [InlineData("g.i", "generate_series(1, v.n) g(i)")]
    [InlineData("generate_series", "generate_series(1, v.n)")]
    [InlineData("g", "generate_series(1, v.n) g")]
    [InlineData("g.ordinality", "generate_series(1, v.n) WITH ORDINALITY g(i)")]
    [InlineData("g.pos", "generate_series(1, v.n) WITH ORDINALITY g(i,pos)")]
    [InlineData("g.column2", "LATERAL (VALUES (v.n,1), (v.n,2)) g(i)")]
    public async Task ExecuteAsync_InnerAggregate_ShouldSeeLocalResultNames(string argument, string source)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("aggregate-scope", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string sql = $"SELECT (SELECT SUM({argument}) FROM (VALUES (2)) v(n), {source})";

        // Act
        var results = await ReadAsync(session, sql);

        // Assert
        results.ShouldHaveSingleItem().ShouldBe(3m);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Aggregates can read declared, renamed and record output columns of a lateral SQL function")]
    [InlineData("TABLE(a INT, b INT)", "p, p", "g(first_col)", "g.b")]
    [InlineData("SETOF INT", "p", "g", "g")]
    [InlineData("SETOF record", "p", "g(i INT)", "g.i")]
    public async Task ExecuteAsync_FunctionAggregate_ShouldUseResultShape(string declaration, string projection, string alias, string argument)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("function-scope", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string ddl = $"CREATE FUNCTION f(p INT) RETURNS {declaration} LANGUAGE SQL BEGIN ATOMIC SELECT {projection}; END";
        (await session.ExecuteAsync(ddl, cancellationToken: CancellationToken.None)).Status.ShouldBe(DatabaseResultStatus.Success);
        string sql = $"SELECT (SELECT SUM({argument}) FROM (VALUES (1),(2)) v(n) CROSS JOIN f(v.n) {alias})";

        // Act
        var results = await ReadAsync(session, sql);

        // Assert
        results.ShouldHaveSingleItem().ShouldBe(3m);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - An aggregate with only an outer dependency inside a row source retains its outer level")]
    [InlineData("generate_series(i, i) g(i)")]
    [InlineData("(VALUES (i)) g(i)")]
    [InlineData("LATERAL (VALUES (i)) g(i)")]
    public async Task ExecuteAsync_NestedRowSource_ShouldExcludeItsOwnOutputsFromScope(string source)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("outer-scope", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string sql = $"SELECT (SELECT SUM((SELECT g.i FROM {source}))) FROM (VALUES (2)) t(i)";

        // Act
        var result = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);

        // Assert
        result.Status.ShouldBe(DatabaseResultStatus.Error);
        result.Diagnostics.ShouldNotBeNull().ShouldContain(diagnostic =>
            diagnostic.Code == "CK00001" && diagnostic.Message!.Contains("outer", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<List<object?>> ReadAsync(SqlDatabaseSession session, string sql)
    {
        await using var result = (await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None))
            .ShouldBeAssignableTo<DatabaseResultSet>();
        var values = new List<object?>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { values.Add(row.GetValue(0)); }
        return values;
    }
}
