using System.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

public sealed class SqlTableFunctionParserTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Table functions and VALUES retain expressions, aliases and record types")]
    [InlineData("SELECT * FROM a CROSS JOIN LATERAL f(1) d(v)")]
    [InlineData("SELECT * FROM GENERATE_SERIES(1, 2) WITH ORDINALITY")]
    [InlineData("SELECT * FROM (VALUES (1, NULL), (2, 'x'))")]
    [InlineData("VALUES ('x'::mood), (NULL), ('y') ORDER BY column1 NULLS LAST")]
    [InlineData("SELECT 'x' IN (VALUES ('x'::mood), (NULL))")]
    [InlineData("SELECT * FROM (VALUES (1, NULL), (2, 'x')) v(x) LEFT JOIN generate_series(v.x, 4) g(i) ON TRUE")]
    [InlineData("SELECT * FROM generate_series(1,3) AS g, LATERAL (VALUES (g), (g+1)) AS v(n)")]
    [InlineData("SELECT * FROM (VALUES ((SELECT 1)), (2)) AS v")]
    [InlineData("SELECT * FROM (generate_series(1,2) g LEFT JOIN f(g) f ON TRUE) z")]
    [InlineData("SELECT * FROM f() AS (a INT, b TEXT)")]
    [InlineData("SELECT * FROM f() x(a INT, b NUMERIC(10,2))")]
    [InlineData("SELECT * FROM LATERAL ROWS FROM (f() AS (a INT, b TEXT)) WITH ORDINALITY AS x(i, j, k)")]
    [InlineData("SELECT * FROM \"QuotedFn\"() AS \"TableAlias\"(\"Name\" \"QuotedType\")")]
    [InlineData("SELECT * FROM \"QuotedFn\"() WITH /* comment */ ORDINALITY AS \"Alias\"(\"Name\", \"N\")")]
    public void Render_FromSource_ShouldRoundTrip(string sql)
    {
        // Arrange
        var original = Parse(sql).ShouldBeOfType<SqlSelectExpression>();

        // Act
        string canonical = SqlExpressionRenderer.Render(original);
        var reopened = Parse(canonical).ShouldBeOfType<SqlSelectExpression>();

        // Assert
        SqlTreeDump.Dump(reopened).ShouldBe(SqlTreeDump.Dump(original));
        SqlExpressionRenderer.Render(reopened).ShouldBe(canonical);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Set results retain the declared shape and the complete SELECT body")]
    public void Parse_SetFunction_ShouldKeepTableAndSetOfDistinct()
    {
        // Arrange
        const string body = " LANGUAGE SQL STRICT STABLE BEGIN ATOMIC SELECT x FROM generate_series(1,p) g(x); END";

        // Act
        var table = Parse("CREATE OR REPLACE FUNCTION f(p INT) RETURNS TABLE (X int)" + body)
            .ShouldBeOfType<SqlCreateFunctionExpression>();
        var set = Parse("CREATE FUNCTION g(p INT) RETURNS SETOF \"QuotedDomain\"" + body)
            .ShouldBeOfType<SqlCreateFunctionExpression>();
        var scalar = Parse("CREATE FUNCTION h() RETURNS INT RETURN (SELECT 1)")
            .ShouldBeOfType<SqlCreateFunctionExpression>();

        // Assert
        table.ReturnsSet.ShouldBeTrue();
        table.OrReplace.ShouldBeTrue();
        table.IsStrict.ShouldBeTrue();
        table.Volatility.ShouldBe("STABLE");
        table.ReturnType.ShouldBe("TABLE");
        table.ReturnColumns.ShouldHaveSingleItem().ShouldBe(new SqlFunctionParameter("x", "int"));
        table.Body.ShouldBeOfType<SqlSubqueryExpression>().Select.ShouldBeOfType<SqlSelectExpression>();
        set.ReturnsSet.ShouldBeTrue();
        set.ReturnType.ShouldBe("\"QuotedDomain\"");
        set.ReturnColumns.ShouldBeEmpty();
        scalar.ReturnsSet.ShouldBeFalse();
        scalar.ReturnColumns.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Row source and set function refusals are coded before execution")]
    [InlineData("SELECT * FROM (VALUES ()) v", "CS00003")]
    [InlineData("VALUES (1), (2, 3)", "CS00003")]
    [InlineData("VALUES (DEFAULT)", "CS00003")]
    [InlineData("UPDATE t SET v=s.v FROM (VALUES (1,2)) AS s(id,v) WHERE t.id=s.id", "CS00003")]
    [InlineData("DELETE FROM t USING (VALUES (1,2)) AS s(id,v) WHERE t.id=s.id", "CS00003")]
    [InlineData("MERGE INTO t USING (VALUES (1,2)) AS s(id,v) ON t.id=s.id WHEN MATCHED THEN DELETE", "CS00003")]
    [InlineData("UPDATE t SET v=s.v FROM ((/* source */ VALUES (1,2))) AS s(id,v)", "CS00003")]
    [InlineData("DELETE FROM t USING u JOIN (VALUES (1)) s(id) ON u.id=s.id", "CS00003")]
    [InlineData("MERGE INTO t USING (SELECT 1 UNION ALL VALUES (2)) s(id) ON t.id=s.id WHEN MATCHED THEN DELETE", "CS00003")]
    [InlineData("UPDATE t SET v=(VALUES (1))", "CS00003")]
    [InlineData("DELETE FROM t WHERE id IN (VALUES (1),(2))", "CS00003")]
    [InlineData("INSERT INTO t (VALUES (1,2))", "CS00003")]
    [InlineData("INSERT INTO t(id,v) ((VALUES (1,2)))", "CS00003")]
    [InlineData("INSERT INTO t SELECT 1,2 UNION ALL VALUES (3,4)", "CS00003")]
    [InlineData("WITH s(id) AS (VALUES (1)) SELECT id FROM s", "CS00003")]
    [InlineData("WITH s(id) AS (SELECT 1) VALUES (2)", "CS00003")]
    [InlineData("WITH s(id) AS (VALUES (1)) UPDATE t SET v=s.id FROM s", "CS00003")]
    [InlineData("CREATE TABLE t AS VALUES (1)", "CS00003")]
    [InlineData("CREATE VIEW v AS VALUES (1)", "CS00003")]
    [InlineData("CREATE FUNCTION f() RETURNS INT RETURN (VALUES (1),(2) LIMIT 1)", "CS00003")]
    [InlineData("EXPLAIN VALUES (1)", "CK00001")]
    [InlineData("COPY ((VALUES (1))) TO STDOUT", "CS00003")]
    [InlineData("SELECT * FROM (VALUES (1), (2,3)) v", "CS00003")]
    [InlineData("SELECT * FROM (VALUES (DEFAULT)) v", "CS00003")]
    [InlineData("SELECT * FROM (VALUES (1)) v(i INT)", "CS00003")]
    [InlineData("SELECT * FROM f(1) WITH ORDINALITY AS t(a INT)", "CS01093")]
    [InlineData("SELECT * FROM ROWS FROM (f(1) AS (i INT)) t(a INT)", "CS01093")]
    [InlineData("SELECT * FROM ROWS FROM (f(1), f(2))", "CK00001")]
    [InlineData("CREATE FUNCTION f() RETURNS TABLE () BEGIN ATOMIC SELECT 1; END", "CS00003")]
    [InlineData("CREATE FUNCTION f() RETURNS SETOF INT RETURN (SELECT 1)", "CS00003")]
    [InlineData("CREATE FUNCTION f() RETURNS SETOF INT AS 'SELECT 1' LANGUAGE SQL", "CS00003")]
    [InlineData("CREATE FUNCTION f() RETURNS SETOF INT BEGIN ATOMIC SELECT 1; SELECT 2; END", "CS00003")]
    [InlineData("CREATE FUNCTION f() RETURNS SETOF INT BEGIN ATOMIC SELECT 1 UNION SELECT 2; END", "CK00001")]
    public void Parse_InvalidSource_ShouldRefuse(string sql, string expected)
    {
        // Arrange
        var parser = new SqlQueryParser();

        // Act
        var statement = parser.Parse(sql + ";");

        // Assert
        statement.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == expected);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Row source operands share the statement nesting bound")]
    [InlineData("generate_series(1, {0})")]
    [InlineData("(VALUES (1), ({0})) v")]
    public void Parse_DeepSourceExpression_ShouldReject(string source)
    {
        // Arrange
        string operand = string.Join(" + ", Enumerable.Repeat("1", 33));
        var parser = new SqlQueryParser(new SqlQueryParserOptions { ExpressionNestingLimit = 32 });

        // Act
        var result = parser.Parse("SELECT * FROM " + string.Format(source, operand) + ";");

        // Assert
        result.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS00006");
    }

    private static SqlQueryExpression Parse(string sql)
    {
        var statement = (SqlQueryStatement)new SqlQueryParser().Parse(sql + ";");
        statement.Diagnostics.ShouldBeEmpty(sql);
        return statement.SqlExpression;
    }
}
