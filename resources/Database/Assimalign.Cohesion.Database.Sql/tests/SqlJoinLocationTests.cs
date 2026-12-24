using System;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlJoinLocationTests
{
    private const string conflict = "Cannot determine the collation of join column 'n' between 'binary' and " +
        "'case_insensitive' (42P22). Write the join condition with ON and use a COLLATE clause on either side to resolve the conflict.";

    [Theory(DisplayName = "Cohesion Test [Sql] - Join diagnostics mark the offending USING name or the NATURAL join (#2275)")]
    [InlineData("SELECT * FROM a JOIN b USING (n)", "CS02101", "n")]
    [InlineData("EXPLAIN SELECT * FROM a JOIN b using (k, k)", "CS01015", "k")]
    [InlineData("CREATE TABLE t AS SELECT * FROM a JOIN b USING (k, \"absent column\")", "CS01015", "\"absent column\"")]
    [InlineData("INSERT INTO a (k) SELECT 1 FROM a JOIN b USING (k, /* USING(x) */\n n)", "CS02101", "n")]
    [InlineData("CREATE VIEW v AS SELECT 1 AS z FROM a JOIN (b JOIN c USING (k)) USING (bad)", "CS01015", "bad")]
    [InlineData("CREATE FUNCTION f() RETURNS INT RETURN (SELECT 1 FROM a JOIN b USING (n))", "CS02101", "n")]
    [InlineData("SELECT 1 FROM a CROSS JOIN c JOIN b USING (k)", "CS01015", "k")]
    [InlineData("SELECT * FROM a JOIN b USING (m)", "CS01015", "m")]
    [InlineData("SELECT * FROM a JOIN b USING (e)", "CS02055", "e")]
    [InlineData("SELECT * FROM a JOIN b USING (g)", "CS05057", "g")]
    [InlineData("SELECT * FROM a NATURAL JOIN names", "CS02101", "NATURAL JOIN names")]
    [InlineData("SELECT * FROM a NATURAL JOIN colors", "CS02055", "NATURAL JOIN colors")]
    [InlineData("SELECT * FROM a NATURAL JOIN places", "CS05057", "NATURAL JOIN places")]
    public async Task ExecuteAsync_JoinColumnFailure_ShouldMarkColumn(string sql, string code, string span)
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("test");
        await using var session = await database.CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TYPE first_enum AS ENUM ('x')");
        await ExecuteAsync(session, "CREATE TYPE second_enum AS ENUM ('x')");
        await ExecuteAsync(session, "CREATE TABLE a (k INT, n TEXT COLLATE binary, m INT, e first_enum, g GEOMETRY)");
        await ExecuteAsync(session, "CREATE TABLE b (k INT, n TEXT COLLATE case_insensitive, m TEXT, e second_enum, g GEOMETRY)");
        await ExecuteAsync(session, "CREATE TABLE c (k INT)");
        await ExecuteAsync(session, "CREATE TABLE names (n TEXT COLLATE case_insensitive)");
        await ExecuteAsync(session, "CREATE TABLE colors (e second_enum)");
        await ExecuteAsync(session, "CREATE TABLE places (g GEOMETRY)");

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, sql));

        // Assert
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(code, failure.Message);
        int start = sql.LastIndexOf(span, StringComparison.Ordinal);
        diagnostic.Start.ShouldBe(start, sql);
        diagnostic.End.ShouldBe(start + span.Length, sql);
        diagnostic.Line.ShouldBe(sql.Contains('\n') ? 2 : 1);
        if (code == "CS02101") { diagnostic.Message.ShouldBe(conflict); }
        if (span == "NATURAL JOIN colors") { diagnostic.Message.ShouldNotBeNull().ShouldContain("column 'e'"); }
        if (span == "NATURAL JOIN places") { diagnostic.Message.ShouldNotBeNull().ShouldContain("column 'g'"); }
    }
}
