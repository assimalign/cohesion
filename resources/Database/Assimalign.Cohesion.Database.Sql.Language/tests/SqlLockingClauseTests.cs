using System;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

public sealed class SqlLockingClauseTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Language] - SELECT locks retain strength, targets and policy")]
    [InlineData("SELECT id FROM t FOR UPDATE;", true, SqlLockWaitPolicy.Wait, "")]
    [InlineData("SELECT id FROM t FOR SHARE;", false, SqlLockWaitPolicy.Wait, "")]
    [InlineData("SELECT id FROM t ORDER BY id LIMIT 1 FOR /* strength */ UPDATE OF t NOWAIT;", true, SqlLockWaitPolicy.NoWait, "t")]
    [InlineData("SELECT * FROM t AS a JOIN u AS \"u v\" USING (id) for share of \"u v\", a skip /* wait */ locked;", false, SqlLockWaitPolicy.SkipLocked, "u v,a")]
    [InlineData("SELECT id FROM t AS \"a\"\"b\" FOR SHARE OF \"a\"\"b\" SKIP LOCKED;", false, SqlLockWaitPolicy.SkipLocked, "a\"b")]
    [InlineData("WITH c AS (SELECT 1) SELECT * FROM t FOR SHARE OF t NOWAIT;", false, SqlLockWaitPolicy.NoWait, "t")]
    [InlineData("SELECT * FROM (t JOIN u ON t.id=u.id) FOR UPDATE OF u, t;", true, SqlLockWaitPolicy.Wait, "u,t")]
    [InlineData("SELECT * FROM t WINDOW w AS (ORDER BY id GROUPS CURRENT ROW) FETCH FIRST ROW ONLY FOR UPDATE;", true, SqlLockWaitPolicy.Wait, "")]
    [InlineData("SELECT id FROM lateral FOR UPDATE SKIP LOCKED;", true, SqlLockWaitPolicy.SkipLocked, "")]
    [InlineData("(SELECT id FROM t FOR SHARE OF t);", false, SqlLockWaitPolicy.Wait, "t")]
    public void Parse_LockingSelect_ShouldRoundTrip(string sql, bool isUpdate, SqlLockWaitPolicy policy, string tables)
    {
        // Arrange / Act
        var query = Parse(sql).ShouldBeOfType<SqlSelectExpression>();
        string rendered = SqlExpressionRenderer.Render(query);
        var roundTrip = Parse(rendered).ShouldBeOfType<SqlSelectExpression>();

        // Assert
        foreach (var select in new[] { query, roundTrip })
        {
            var clause = select.Locking.ShouldNotBeNull();
            clause.IsUpdate.ShouldBe(isUpdate);
            clause.WaitPolicy.ShouldBe(policy);
            clause.Tables.ShouldBe(tables.Split(',', StringSplitOptions.RemoveEmptyEntries));
        }
        SqlExpressionRenderer.Render(roundTrip).ShouldBe(rendered);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - EXPLAIN recognizes a root locking SELECT")]
    public void Parse_Explain_ShouldPreserveLockingClause()
    {
        // Arrange / Act
        var explain = Parse("EXPLAIN ANALYZE WITH q AS (SELECT 1) SELECT id FROM t FOR SHARE SKIP LOCKED;")
            .ShouldBeOfType<SqlExplainExpression>();

        // Assert
        var select = explain.Statement.ShouldBeOfType<SqlSelectExpression>();
        select.Locking.ShouldNotBeNull().WaitPolicy.ShouldBe(SqlLockWaitPolicy.SkipLocked);
        select.CommonTables.Single().Body.ShouldBeOfType<SqlSelectExpression>().Locking.ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Nested locks have one located refusal")]
    [InlineData("SELECT (SELECT id FROM t FOR UPDATE);")]
    [InlineData("SELECT * FROM t WHERE EXISTS (SELECT 1 FROM u FOR SHARE NOWAIT);")]
    [InlineData("SELECT id FROM (SELECT id FROM t FOR UPDATE) d;")]
    [InlineData("WITH r AS (SELECT id FROM t FOR UPDATE) SELECT id FROM r;")]
    [InlineData("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n FROM r FOR UPDATE) SELECT n FROM r;")]
    [InlineData("CREATE VIEW v AS SELECT a FROM t WINDOW w AS (ORDER BY a GROUPS CURRENT ROW) FOR UPDATE;")]
    [InlineData("CREATE VIEW v AS WITH c AS (SELECT 1) SELECT * FROM t FOR SHARE;")]
    [InlineData("CREATE TABLE v AS SELECT * FROM t FOR UPDATE;")]
    [InlineData("INSERT INTO u SELECT * FROM t FOR UPDATE;")]
    [InlineData("EXPLAIN INSERT INTO u WITH c AS (SELECT 1) SELECT * FROM t FOR SHARE;")]
    [InlineData("COPY (SELECT id FROM t FOR UPDATE) TO STDOUT;")]
    [InlineData("COPY (WITH c AS (SELECT 1) SELECT id FROM t FOR SHARE) TO STDOUT;")]
    [InlineData("DECLARE c CURSOR FOR SELECT id FROM t FOR UPDATE;")]
    [InlineData("DECLARE c NO SCROLL CURSOR WITH HOLD FOR SELECT id FROM t FOR SHARE OF t SKIP LOCKED;")]
    [InlineData("DECLARE c CURSOR FOR WITH q AS (SELECT 1) SELECT t.for share FROM t FOR SHARE;")]
    public void Parse_NestedLock_ShouldRefuseAtStrength(string sql)
    {
        // Arrange / Act
        var statement = new SqlQueryParser().Parse(sql);

        // Assert
        var error = statement.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldHaveSingleItem();
        error.Code.ShouldBe("CS01079");
        error.Start.ShouldBe(sql.LastIndexOf("FOR ", StringComparison.Ordinal));
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - FOR as an identifier retains the ordinary cursor refusal")]
    [InlineData("SELECT for share FROM t")]
    [InlineData("SELECT t.for share FROM t")]
    [InlineData("SELECT * FROM for share")]
    [InlineData("SELECT NEXT VALUE FOR share")]
    public void Parse_CursorWithAlias_ShouldKeepUnknownCommand(string query)
    {
        // Arrange / Act
        var statement = new SqlQueryParser().Parse($"DECLARE c CURSOR FOR {query};");

        // Assert
        statement.Diagnostics.ShouldContain(d => d.Code == "CS00002");
        statement.Diagnostics.ShouldNotContain(d => d.Code == "CS01079");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - SELECT locking refusals distinguish unsupported shapes and syntax")]
    [InlineData("SELECT * FROM t FOR UPDATE OF t NOWAIT FOR SHARE;", "CS01080")]
    [InlineData("(SELECT * FROM t FOR SHARE) FOR UPDATE;", "CS01080")]
    [InlineData("SELECT id FROM t UNION SELECT id FROM u FOR SHARE;", "CS01081")]
    [InlineData("(SELECT id FROM t FOR SHARE) EXCEPT SELECT id FROM u;", "CS01081")]
    [InlineData("SELECT id FROM t INTERSECT (SELECT id FROM u FOR UPDATE);", "CS01081")]
    [InlineData("SELECT DISTINCT id FROM t FOR SHARE;", "CS01082")]
    [InlineData("SELECT DISTINCT ON (id) id FROM t FOR UPDATE;", "CS01082")]
    [InlineData("SELECT id FROM t GROUP BY id FOR SHARE;", "CS01083")]
    [InlineData("SELECT id FROM t GROUP BY GROUPING SETS ((id), ()) FOR UPDATE;", "CS01083")]
    [InlineData("SELECT 1 FROM t HAVING TRUE FOR SHARE;", "CS01084")]
    [InlineData("SELECT * FROM t FOR UPDATE OF;", "CS00003")]
    [InlineData("SELECT * FROM t FOR SHARE OF t,;", "CS00003")]
    [InlineData("SELECT * FROM t FOR SHARE OF s.t;", "CS00003")]
    [InlineData("SELECT * FROM t FOR SHARE SKIP;", "CS00003")]
    [InlineData("SELECT * FROM t FOR UPDATE SKIP LOCKED NOWAIT;", "CS00003")]
    [InlineData("SELECT * FROM t FOR SHARE NOWAIT SKIP LOCKED;", "CS00003")]
    [InlineData("SELECT * FROM t FOR UPDATE LIMIT 1;", "CS00003")]
    public void Parse_InvalidLock_ShouldReportOneError(string sql, string code)
    {
        // Arrange / Act
        var statement = new SqlQueryParser().Parse(sql);

        // Assert
        statement.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldHaveSingleItem().Code.ShouldBe(code);
    }

    private static SqlQueryExpression Parse(string sql)
    {
        var statement = new SqlQueryParser().Parse(sql).ShouldBeOfType<SqlQueryStatement>();
        statement.Diagnostics.ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error,
            string.Join(", ", statement.Diagnostics.Select(d => d.Message)));
        return statement.SqlExpression;
    }
}
