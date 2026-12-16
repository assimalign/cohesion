using System;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

public sealed class SqlArrayOperatorParserTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Array subscripts and slices round-trip")]
    [InlineData("t.a[1 + 2]", false, false, true)]
    [InlineData("a[1:3]", true, true, true)]
    [InlineData("a[:3]", true, false, true)]
    [InlineData("a[1:]", true, true, false)]
    [InlineData("a[:]", true, false, false)]
    [InlineData("\"a[b]\"[i:j]", true, true, true)]
    [InlineData("(ARRAY[1,2]::INT[])[1]", false, false, true)]
    [InlineData("(array_cat(a,b))[:@limit]", true, false, true)]
    [InlineData("(a[1:2])[1]", false, false, true)]
    [InlineData("a[1::INT:2::INT]", true, true, true)]
    public void Parse_Subscript_ShouldRetainItsBounds(string sql, bool slice, bool lower, bool upper)
    {
        var select = Parse("SELECT " + sql + " FROM t");
        var subscript = select.Columns[0].Expression.ShouldBeOfType<SqlArraySubscriptExpression>();
        subscript.IsSlice.ShouldBe(slice);
        (subscript.LowerBound is not null).ShouldBe(lower);
        (subscript.UpperBound is not null).ShouldBe(upper);
        RoundTrip(select);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Array operators share generic binary precedence")]
    public void Parse_ArrayOperators_ShouldAssociateLeftAtTheGenericLevel()
    {
        var select = Parse("SELECT ARRAY[1] || a[:2] @> b && c <@ d = TRUE");
        var equals = select.Columns[0].Expression.ShouldBeOfType<SqlBinaryExpression>();
        equals.Operator.ShouldBe(SqlBinaryOperator.Equal);
        var containedBy = equals.Left.ShouldBeOfType<SqlBinaryExpression>();
        containedBy.Operator.ShouldBe(SqlBinaryOperator.ContainedBy);
        var doubleAmpersand = containedBy.Left.ShouldBeOfType<SqlBinaryExpression>();
        doubleAmpersand.Operator.ShouldBe(SqlBinaryOperator.DoubleAmpersand);
        var contains = doubleAmpersand.Left.ShouldBeOfType<SqlBinaryExpression>();
        contains.Operator.ShouldBe(SqlBinaryOperator.Contains);
        var doublePipe = contains.Left.ShouldBeOfType<SqlBinaryExpression>();
        doublePipe.Operator.ShouldBe(SqlBinaryOperator.DoublePipe);
        doublePipe.Left.ShouldBeOfType<SqlArrayExpression>();
        doublePipe.Right.ShouldBeOfType<SqlArraySubscriptExpression>();
        RoundTrip(select);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Quantified array comparisons retain precedence and operands")]
    [InlineData("=", SqlBinaryOperator.Equal)]
    [InlineData("<>", SqlBinaryOperator.NotEqual)]
    [InlineData("!=", SqlBinaryOperator.NotEqual)]
    [InlineData("<", SqlBinaryOperator.LessThan)]
    [InlineData("<=", SqlBinaryOperator.LessOrEqual)]
    [InlineData(">", SqlBinaryOperator.GreaterThan)]
    [InlineData(">=", SqlBinaryOperator.GreaterOrEqual)]
    public void Parse_Comparison_ShouldRetainTheArrayAndQuantifier(string op, SqlBinaryOperator expected)
    {
        foreach (var quantifier in Enum.GetValues<SqlComparisonQuantifier>())
        {
            var select = Parse($"SELECT NOT a + 1 {op} {quantifier} (b[:] || @p) IS UNKNOWN FROM t");
            var not = select.Columns[0].Expression.ShouldBeOfType<SqlUnaryExpression>();
            var test = not.Operand.ShouldBeOfType<SqlBooleanTestExpression>();
            var comparison = test.Operand.ShouldBeOfType<SqlQuantifiedArrayComparisonExpression>();
            comparison.Operator.ShouldBe(expected);
            comparison.Quantifier.ShouldBe(quantifier);
            comparison.Operand.ShouldBeOfType<SqlBinaryExpression>().Operator.ShouldBe(SqlBinaryOperator.Add);
            comparison.Array.ShouldBeOfType<SqlBinaryExpression>().Operator.ShouldBe(SqlBinaryOperator.DoublePipe);
            RoundTrip(select);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Invalid array syntax reports a stable diagnostic")]
    [InlineData("SELECT a[1][2] FROM t", "CK00001", "multidimensional array subscript")]
    [InlineData("UPDATE t SET a[1] = 2", "CK00001", "subscript assignment")]
    [InlineData("SELECT * FROM ROWS FROM (unnest(ARRAY[1]))", "CK00001", "ROWS FROM")]
    [InlineData("SELECT * FROM ROWS FROM (regexp_matches('a','a'))", "CK00001", "ROWS FROM")]
    [InlineData("SELECT * FROM ROWS FROM (regexp_split_to_table('a',','))", "CK00001", "ROWS FROM")]
    [InlineData("SELECT ARRAY(SELECT 1", "CS00003", null)]
    [InlineData("SELECT a[] FROM t", "CS00003", null)]
    [InlineData("SELECT ARRAY[1,2][1]", "CS00003", null)]
    [InlineData("SELECT a[1", "CS00003", "after the array subscript")]
    [InlineData("SELECT 1 = SOME (1,2)", "CS00003", "after the comparison array")]
    public void Parse_InvalidArraySyntax_ShouldReportTheConstruct(string sql, string code, string? construct)
    {
        var statement = new SqlQueryParser().Parse(sql + ";").ShouldBeOfType<SqlQueryStatement>();
        var errors = statement.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
        errors.ShouldContain(diagnostic => diagnostic.Code == code);
        if (construct is not null)
        {
            errors.Any(diagnostic => diagnostic.Code == code &&
                diagnostic.Message!.Contains(construct, StringComparison.Ordinal)).ShouldBeTrue();
        }
        if (code == "CK00001") { errors.Select(diagnostic => diagnostic.Message).ShouldHaveSingleItem(); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Array queries and function scans round-trip")]
    [InlineData("SELECT ARRAY(SELECT n FROM t ORDER BY n DESC LIMIT 2)")]
    [InlineData("SELECT ARRAY(VALUES (1),(NULL))")]
    [InlineData("SELECT ARRAY(SELECT 1 UNION ALL SELECT 2)")]
    [InlineData("SELECT ARRAY(SELECT array_agg(DISTINCT x ORDER BY x) FILTER (WHERE x > 0) FROM t)")]
    [InlineData("SELECT ARRAY(SELECT x FROM unnest(a,b) WITH ORDINALITY AS u(x,y,n)) FROM t")]
    [InlineData("SELECT ARRAY(SELECT v FROM LATERAL regexp_split_to_table(s, ',') r(v)) FROM t")]
    public void Parse_ArrayQuery_ShouldKeepItsKind(string sql)
    {
        var select = Parse(sql);
        select.Columns[0].Expression.ShouldBeOfType<SqlSubqueryExpression>().IsArray.ShouldBeTrue();
        SqlExpressionRenderer.Render(select).ShouldContain("ARRAY(", Case.Sensitive);
        RoundTrip(select);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Persisted array expressions retain their rendered form")]
    [InlineData("ARRAY[1,NULL,3]::INT[] || '{4}'::INTEGER[]")]
    [InlineData("(regexp_match(s, '(a)'))[1] = ANY (regexp_split_to_array(s, ','))")]
    [InlineData("array_to_json(array_append(a[1:], NULL))")]
    [InlineData("to_json(ARRAY(SELECT v FROM unnest(a) AS u(v) ORDER BY v))")]
    [InlineData("array_agg(v ORDER BY n) FILTER (WHERE v IS NOT NULL)")]
    [InlineData("a[:] @> ARRAY[3] AND a[:2] && '{1}'::INT[]")]
    public void Parse_PersistedArray_ShouldRenderCanonicalSql(string expression)
        => RoundTrip(Parse("SELECT " + expression + " FROM t"));

    private static SqlSelectExpression Parse(string sql)
    {
        var statement = new SqlQueryParser().Parse(sql.TrimEnd(';') + ";").ShouldBeOfType<SqlQueryStatement>();
        statement.Diagnostics.Select(diagnostic => diagnostic.Message).ShouldBeEmpty();
        return statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>();
    }

    private static void RoundTrip(SqlSelectExpression select)
    {
        string rendered = SqlExpressionRenderer.Render(select);
        SqlExpressionRenderer.Render(Parse(rendered)).ShouldBe(rendered);
    }
}
