using System;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlDefinitionLocationTests
{
    private const string view = "CREATE VIEW v AS {0}";
    private const string scalar = "CREATE FUNCTION f() RETURNS INT RETURN ({0})";
    private const string table = "CREATE FUNCTION f() RETURNS TABLE (k INT) BEGIN ATOMIC {0}; END";
    private const string columnQuery = "SELECT k FROM a UNION   SELECT   nope FROM b";
    private const string tableQuery = "SELECT  z.k FROM (SELECT   k FROM missing) AS z";
    private const string conflictQuery = "SELECT  a.k   FROM a JOIN b ON a.n =   b.n";

    [Theory(DisplayName = "Cohesion Test [Sql] - A definition reports the authored query's locations (#2275)")]
    [InlineData(view, columnQuery, "CS01015", "nope")]
    [InlineData(scalar, columnQuery, "CS01015", "nope")]
    [InlineData(table, "SELECT   nope FROM b", "CS01015", "nope")]
    [InlineData(view, tableQuery, "CS01014", tableQuery)]
    [InlineData(scalar, tableQuery, "CS01014", null)]
    [InlineData(table, tableQuery, "CS01014", null)]
    [InlineData(view, conflictQuery, "CS02101", "b.n")]
    [InlineData(scalar, conflictQuery, "CS02101", "b.n")]
    [InlineData(table, conflictQuery, "CS02101", "b.n")]
    [InlineData("CREATE VIEW v (x, y) AS {0}", "SELECT   k FROM a", "CS05013", "SELECT   k FROM a")]
    public async Task ExecuteAsync_BindingFailure_ShouldMarkOriginalText(string definition, string query, string code, string? span)
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("test");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE a (k INT, n TEXT COLLATE binary)");
        await ExecuteAsync(session, "CREATE TABLE b (k INT, n TEXT COLLATE case_insensitive)");
        string sql = string.Format(definition, query);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, sql));

        // Assert
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(code, failure.Message);
        // Table lookup has no token of its own. A view plans the query as a root,
        // while a function binds a subquery and supplies the declaration as fallback.
        span ??= sql;
        sql[diagnostic.Start!.Value..diagnostic.End!.Value].ShouldBe(span);
        diagnostic.Start.ShouldBe(sql.IndexOf(span, StringComparison.Ordinal));
        diagnostic.Line.ShouldBe(1);
    }
}
