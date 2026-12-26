using System.Collections;
using System.Collections.Generic;
using System.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

/// <summary>
/// Proves that each node of a parsed statement has one place in it. The engine finds the plan of a subquery
/// by its node, and a form that repeated its operands would double the work with each level it is nested in.
/// </summary>
public sealed class SqlSyntaxNodeTests
{
    /// <summary>
    /// Parses every form a CHECK accepts.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Nodes: every predicate form uses each of its nodes once")]
    public void Parse_EveryPredicateForm_ShouldUseEachNodeOnce()
    {
        // Arrange
        string[] predicates = [.. SqlExpressionRendererTests.CheckCorpus().Select(form => (string)form[0])];

        // Act
        var repeated = predicates.Where(predicate => FindRepeated(Parse($"SELECT id FROM t WHERE {predicate};")) is not null);

        // Assert
        predicates.ShouldNotBeEmpty();
        repeated.ShouldBeEmpty();
    }

    /// <summary>
    /// Parses statements with the clauses and the subqueries that a CHECK does not have.
    /// </summary>
    /// <param name="sql">The statement.</param>
    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Nodes: a statement uses each of its nodes once")]
    [InlineData("SELECT id FROM t WHERE (SELECT MAX(x) FROM u) BETWEEN SYMMETRIC (SELECT 9) AND (SELECT 1);")]
    [InlineData("SELECT id FROM t WHERE id = ANY (SELECT x FROM u) AND id NOT IN (SELECT x FROM u) AND EXISTS (SELECT 1 FROM u WHERE x = id);")]
    [InlineData("SELECT DISTINCT id, SUM(x) OVER w, RANK() OVER (PARTITION BY x ORDER BY id) FROM t WINDOW w AS (ORDER BY x) ORDER BY 1, x LIMIT 3 OFFSET 1;")]
    [InlineData("SELECT id, x, COUNT(*) FILTER (WHERE x > 1) FROM t GROUP BY ROLLUP (id, x) HAVING COUNT(*) > 1;")]
    [InlineData("SELECT * FROM t JOIN u USING (id) LEFT JOIN LATERAL (SELECT u.x) l ON TRUE, (VALUES (1, 2), (3, 4)) v(a, b);")]
    [InlineData("SELECT j.v FROM JSON_TABLE('[1]', '$[*]' PASSING 1 AS p COLUMNS (v INT PATH '$', NESTED '$.a' COLUMNS (w INT PATH '$'))) j;")]
    [InlineData("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r WHERE n < 3) SELECT n FROM r UNION SELECT 2 ORDER BY 1;")]
    [InlineData("INSERT INTO t (id, x) VALUES (1, 2), (3, (SELECT MAX(x) FROM u)) ON CONFLICT (id) DO UPDATE SET x = EXCLUDED.x WHERE t.x > 1 RETURNING id, x;")]
    [InlineData("UPDATE t SET x = u.x + 1 FROM u WHERE t.id = u.id AND t.x NOT BETWEEN SYMMETRIC u.x AND 1 RETURNING t.id;")]
    [InlineData("MERGE INTO t USING u ON t.id = u.id WHEN MATCHED AND u.x > 1 THEN UPDATE SET x = u.x WHEN NOT MATCHED THEN INSERT (id, x) VALUES (u.id, u.x);")]
    public void Parse_Statement_ShouldUseEachNodeOnce(string sql)
    {
        // Act
        var statement = Parse(sql);

        // Assert
        FindRepeated(statement).ShouldBeNull();
    }

    /// <summary>
    /// Looks at a tree that the parser cannot produce.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Nodes: the search finds a node with two places")]
    public void FindRepeated_SharedOperand_ShouldNameTheNode()
    {
        // Arrange
        var shared = new SqlLiteralExpression("1", SqlLiteralType.Integer, null);
        var tree = new SqlBinaryExpression(shared, SqlBinaryOperator.Add, new SqlUnaryExpression(shared, SqlUnaryOperator.Negate, null), null);

        // Act
        string? repeated = FindRepeated(tree);

        // Assert
        repeated.ShouldBe(nameof(SqlLiteralExpression));
    }

    private static SqlQueryExpression Parse(string sql)
    {
        var statement = (SqlQueryStatement)new SqlQueryParser().Parse(sql);
        statement.Diagnostics.ShouldBeEmpty(sql);
        return statement.SqlExpression;
    }

    // Walks the public properties of every node below a root. JsonTable is another view of the arguments of its call.
    private static string? FindRepeated(object root)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<object>([root]);
        while (pending.TryPop(out object? node))
        {
            if (!seen.Add(node)) { return node.GetType().Name; }
            foreach (var property in node.GetType().GetProperties())
            {
                if (property.Name != nameof(SqlTableFunctionReference.JsonTable)) { Add(property.GetValue(node)); }
            }
        }
        return null;

        void Add(object? value)
        {
            if (value is IEnumerable items and not string)
            {
                foreach (object? item in items) { Add(item); }
            }
            else if (value?.GetType() is { IsClass: true } type && type.Namespace == typeof(SqlExpression).Namespace)
            {
                pending.Push(value);
            }
        }
    }
}
