using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlLateralScopeTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Lateral scope: binding failures identify the offending column")]
    [InlineData("SELECT * FROM LATERAL (SELECT b.id) a CROSS JOIN t b", "CS01015", "b.id", "FROM-clause")]
    [InlineData("SELECT * FROM LATERAL (SELECT b.id) a RIGHT JOIN t b ON TRUE", "CS01015", "b.id", "FROM-clause")]
    [InlineData("SELECT * FROM LATERAL (SELECT b.id) a FULL JOIN t b ON a.id=b.id", "CS01015", "b.id", "FROM-clause")]
    [InlineData("SELECT * FROM t a RIGHT JOIN LATERAL (SELECT COUNT(a.missing)) d ON TRUE", "CS01072", "a.missing", "The combining JOIN type must be INNER or LEFT")]
    [InlineData("SELECT * FROM t a RIGHT JOIN LATERAL (SELECT a.missing) d ON TRUE", "CS01072", "a.missing", "The combining JOIN type must be INNER or LEFT")]
    [InlineData("SELECT * FROM t a RIGHT JOIN LATERAL (SELECT a.id) d ON TRUE", "CS01072", "a.id", "The combining JOIN type must be INNER or LEFT")]
    [InlineData("SELECT * FROM t a FULL JOIN LATERAL (SELECT a.id) d ON a.id=d.id", "CS01072", "a.id", "The combining JOIN type must be INNER or LEFT")]
    [InlineData("SELECT * FROM t a FULL JOIN LATERAL (SELECT a.*) d ON a.id=d.id", "CS01072", "a.*", "The combining JOIN type must be INNER or LEFT")]
    [InlineData("SELECT * FROM t a RIGHT JOIN ((SELECT 2 AS z) b CROSS JOIN LATERAL (SELECT a.id AS n) d) g ON TRUE", "CS01072", "a.id", "The combining JOIN type must be INNER or LEFT")]
    [InlineData("SELECT * FROM t a RIGHT JOIN (t b CROSS JOIN LATERAL (SELECT a.id) d) ON TRUE", "CS01072", "a.id", "The combining JOIN type must be INNER or LEFT")]
    [InlineData("SELECT * FROM t a RIGHT JOIN (SELECT a.id) d ON TRUE", "CS01073", "a.id", "cannot be referenced from this part of the query.")]
    [InlineData("SELECT * FROM t a, (SELECT a.*) d", "CS01073", "a.*", "To reference that table, you must mark this subquery with LATERAL.")]
    [InlineData("SELECT * FROM t a, (SELECT a.id) d", "CS01073", "a.id", "To reference that table, you must mark this subquery with LATERAL.")]
    [InlineData("SELECT * FROM t a, ((SELECT a.id AS x) d CROSS JOIN LATERAL (SELECT 1 AS y) e) g", "CS01073", "a.id", "To reference that table, you must mark this subquery with LATERAL.")]
    [InlineData("SELECT * FROM t a, (t b JOIN LATERAL (SELECT b.id AS n) d ON a.id=d.n) g", "CS01015", "a.id", "FROM-clause")]
    [InlineData("SELECT * FROM (SELECT 2 AS x) s, ((SELECT 3 AS x) s CROSS JOIN LATERAL (SELECT s.x AS y) l) g", "CS01015", "s.x", "Ambiguous")]
    public async Task Plan_InvalidVisibility_ShouldReportCodeAndLocation(string sql, string code, string span, string message)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("lateral-errors", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE t(id INT)", cancellationToken: CancellationToken.None);

        // Act
        var error = Should.Throw<SqlPlanningException>(() => new SqlPlanner(database.Catalog, null)
            .Plan(SqlQueryRequest.FromSql(sql).Statement.SqlExpression));

        // Assert
        var diagnostic = error.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(code);
        diagnostic.Message!.ShouldContain(message);
        if (code == "CS01073" && sql.Contains("RIGHT JOIN", StringComparison.Ordinal))
        { diagnostic.Message!.ShouldNotContain("mark this subquery"); }
        diagnostic.Start.ShouldBe(sql.IndexOf(span, StringComparison.Ordinal));
        sql[diagnostic.Start!.Value..diagnostic.End!.Value].ShouldBe(span);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Lateral scope: groups, commas and lexical parents preserve column visibility")]
    [InlineData("SELECT d.x FROM (SELECT 2 AS x) a CROSS JOIN LATERAL (SELECT a.*) d", 2)]
    [InlineData("SELECT d.x FROM (SELECT 2 AS x) a CROSS JOIN LATERAL (SELECT a.* FROM (SELECT 3 AS z) b ORDER BY 1) d", 2)]
    [InlineData("SELECT d.x FROM (SELECT 2 AS x) a CROSS JOIN LATERAL (SELECT a.x) d", 2)]
    [InlineData("SELECT d.val FROM ((SELECT 2 AS x) a JOIN (SELECT 3 AS y) b ON TRUE) LEFT JOIN LATERAL (SELECT a.x+b.y AS val) d ON TRUE", 5)]
    [InlineData("SELECT d.val FROM (SELECT 2 AS x) a LEFT JOIN ((SELECT 3 AS y) b JOIN LATERAL (SELECT a.x+b.y AS val) d ON TRUE) ON TRUE", 5)]
    [InlineData("SELECT g.val FROM (SELECT 2 AS x) a, ((SELECT 3 AS y) b JOIN LATERAL (SELECT a.x+b.y AS val) d ON TRUE) g", 5)]
    [InlineData("SELECT g.val FROM (SELECT 2 AS x) a, (LATERAL (SELECT a.x AS val) d CROSS JOIN (SELECT 1 AS y) b) g", 2)]
    [InlineData("SELECT d.val FROM (SELECT 2 AS x) a, ((SELECT 3 AS x) b RIGHT JOIN LATERAL (SELECT a.x AS val) d ON b.x=d.val)", 2)]
    [InlineData("SELECT (SELECT d.val FROM (SELECT 3 AS x) a CROSS JOIN LATERAL (SELECT x+e.x AS val) d) FROM (SELECT 7 AS x) e", 10)]
    [InlineData("SELECT (SELECT d.val FROM LATERAL (SELECT a.x AS val) d CROSS JOIN (SELECT 13 AS x) a) FROM (SELECT 2 AS x) a", 2)]
    [InlineData("SELECT (SELECT g.val FROM (SELECT 3 AS x) a, ((SELECT 7 AS y) b CROSS JOIN LATERAL (SELECT x AS val) d) g) FROM (SELECT 5 AS x) e", 3)]
    [InlineData("SELECT d.val FROM (SELECT 1 AS x) a FULL JOIN (SELECT 3 AS x) b USING(x) CROSS JOIN LATERAL (SELECT x AS val) d WHERE a.x IS NULL", 3)]
    [InlineData("SELECT d.val FROM (SELECT 2 AS x) a NATURAL LEFT JOIN (SELECT 3 AS x) b CROSS JOIN LATERAL (SELECT x AS val) d", 2)]
    public async Task Execute_NestedNamespaces_ShouldResolveNearestVisibleInputs(string sql, int expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("lateral-scope", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        var response = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
        response.Status.ShouldBe(DatabaseResultStatus.Success, string.Join(" ", response.Diagnostics.Select(diagnostic => diagnostic.Message)));
        await using var result = response.ShouldBeAssignableTo<DatabaseResultSet>();
        var rows = new List<object?>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { rows.Add(row.GetValue(0)); }

        // Assert
        Convert.ToInt32(rows.ShouldHaveSingleItem()).ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Lateral planning: grouped steps bind the columns their left subtrees supply")]
    public async Task Plan_RightGroupReadingTwoLevels_ShouldParameterizeBothSteps()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("lateral-steps", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        const string sql = "SELECT d.val FROM (SELECT 2 AS x) a LEFT JOIN ((SELECT 3 AS y) b CROSS JOIN LATERAL (SELECT a.x+b.y AS val) d) ON TRUE";

        // Act
        var plan = new SqlPlanner(database.Catalog, null).Plan(SqlQueryRequest.FromSql(sql).Statement.SqlExpression).ShouldBeOfType<SqlJoinPlan>();

        // Assert
        var tree = plan.Tree.ShouldNotBeNull();
        var outer = tree.Step.ShouldBeOfType<SqlLateralLoopStep>();
        outer.OuterReferences.ShouldBe(new[] { "a.x" });
        var inner = tree.Right!.Step.ShouldBeOfType<SqlLateralLoopStep>();
        inner.OuterReferences.ShouldBe(new[] { "b.y" });
        inner.Hash.ShouldBeNull();
        outer.Access.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Lateral planning: a partial index scans an input while the join buffers it")]
    public async Task Plan_PartialIndexInLateralTree_ShouldKeepOnlyLeafAccess()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("lateral-index", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        foreach (string sql in new[]
        {
            "CREATE TABLE a(id INT)", "CREATE TABLE b(id INT, keep_flag INT)",
            "CREATE INDEX b_kept_id ON b(id) WHERE keep_flag=1",
        })
        {
            var response = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
            response.Status.ShouldBe(DatabaseResultStatus.Success, string.Join(" ", response.Diagnostics.Select(diagnostic => diagnostic.Message)));
        }
        SqlJoinPlan Plan(string source) => new SqlPlanner(database.Catalog, null).Plan(SqlQueryRequest.FromSql(
            "SELECT d.x FROM a JOIN b ON a.id=b.id CROSS JOIN " + source + " d WHERE b.keep_flag=1 AND b.id>=0")
            .Statement.SqlExpression).ShouldBeOfType<SqlJoinPlan>();

        // Act
        var ordinary = Plan("(SELECT 7 AS x)");
        var lateral = Plan("LATERAL (SELECT a.id AS x)");

        // Assert
        ordinary.Steps[0].Access.ShouldBeOfType<SqlPartialJoinIndexPath>();
        lateral.Inputs[1].Access.ShouldBeOfType<SqlPartialIndexSeekPath>().Index.Name.ShouldBe("b_kept_id");
        lateral.Steps.All(step => step.Access is null).ShouldBeTrue();
        lateral.Tree.ShouldNotBeNull().Left!.Step!.Access.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Lateral scope: an aliased join group's implicit projection survives view freezing")]
    public async Task Open_AliasedLateralGroup_ShouldRestoreFrozenProjection()
    {
        // Arrange
        string directory = Path.Combine(Path.GetTempPath(), "lateral-group-view-" + Guid.NewGuid().ToString("N"));
        try
        {
            string definition;
            await using (var engine = SqlDatabaseEngine.Create("views", new() { RootPath = directory }))
            {
                var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
                await using var session = await database.CreateSessionAsync(CancellationToken.None);
                foreach (string sql in new[]
                {
                    "CREATE TABLE t(x INT PRIMARY KEY)", "INSERT INTO t VALUES(7)",
                    "CREATE VIEW v AS SELECT g.* FROM t p, ((SELECT 2 AS y) b CROSS JOIN LATERAL (SELECT p.x+b.y AS n) d) AS g",
                })
                {
                    var command = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
                    command.Status.ShouldBe(DatabaseResultStatus.Success, string.Join(" ", command.Diagnostics.Select(diagnostic => diagnostic.Message)));
                }
                definition = database.Catalog.Views.Single().Definition;
                definition.ShouldContain("CROSS JOIN LATERAL", Case.Sensitive);
                definition.ShouldNotContain("*");
                definition.Split("LATERAL", StringSplitOptions.None).Length.ShouldBe(2);
            }

            // Act
            await using var reopened = SqlDatabaseEngine.Create("views", new() { RootPath = directory });
            var restored = await reopened.OpenDatabaseAsync("db", CancellationToken.None);
            await using var reader = await restored.CreateSessionAsync(CancellationToken.None);
            var response = await reader.ExecuteAsync("SELECT y,n FROM v", cancellationToken: CancellationToken.None);
            response.Status.ShouldBe(DatabaseResultStatus.Success, string.Join(" ", response.Diagnostics.Select(diagnostic => diagnostic.Message)));
            await using var result = response.ShouldBeAssignableTo<DatabaseResultSet>();
            var rows = new List<(int Y, int N)>();
            await foreach (var row in result.GetRowsAsync(CancellationToken.None))
            { rows.Add((Convert.ToInt32(row.GetValue(0)), Convert.ToInt32(row.GetValue(1)))); }

            // Assert
            restored.Catalog.Views.Single().Definition.ShouldBe(definition);
            rows.ShouldHaveSingleItem().ShouldBe((2, 9));
        }
        finally { if (Directory.Exists(directory)) { Directory.Delete(directory, recursive: true); } }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Lateral planning: an independent body has the same physical plan with and without the keyword")]
    [InlineData("(SELECT 8 AS x)")]
    [InlineData("(SELECT y.id FROM t y ORDER BY y.id LIMIT 1)")]
    [InlineData("(SELECT COUNT(*) AS n FROM t y WHERE y.id>0)")]
    [InlineData("(SELECT y.id FROM t y WHERE EXISTS (SELECT 1 FROM t z WHERE z.id=y.id))")]
    [InlineData("(SELECT 1 AS x UNION ALL SELECT 2 AS x)")]
    public async Task Explain_IndependentInput_ShouldMatchOrdinaryDerivedPlan(string body)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("lateral-independent", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY)", cancellationToken: CancellationToken.None);

        // Act
        var ordinary = await Explain("");
        var lateral = await Explain("LATERAL ");

        // Assert
        lateral.ShouldBe(ordinary);

        async Task<string[]> Explain(string prefix)
        {
            var response = await session.ExecuteAsync("EXPLAIN SELECT d.* FROM t x CROSS JOIN " + prefix + body + " d",
                cancellationToken: CancellationToken.None);
            response.Status.ShouldBe(DatabaseResultStatus.Success, string.Join(" ", response.Diagnostics.Select(diagnostic => diagnostic.Message)));
            await using var result = response.ShouldBeAssignableTo<DatabaseResultSet>();
            var rows = new List<string>();
            await foreach (var row in result.GetRowsAsync(CancellationToken.None))
            { rows.Add(string.Join("|", Enumerable.Range(0, row.FieldCount).Select(row.GetValue))); }
            return rows.ToArray();
        }
    }
}
