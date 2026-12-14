using System;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

public sealed class SqlJsonbOperatorParserTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Language] - JSONB operators preserve parameter and token boundaries")]
    [InlineData("a @> @p", "a @> @p", SqlBinaryOperator.JsonContains)]
    [InlineData("a@>@p", "a @> @p", SqlBinaryOperator.JsonContains)]
    [InlineData("@p @> a", "@p @> a", SqlBinaryOperator.JsonContains)]
    [InlineData("a <@ @p", "a <@ @p", SqlBinaryOperator.JsonContainedBy)]
    [InlineData("@p<@@q", "@p <@ @q", SqlBinaryOperator.JsonContainedBy)]
    [InlineData("a<@p", "a < @p", SqlBinaryOperator.LessThan)]
    [InlineData("a < @1", "a < @1", SqlBinaryOperator.LessThan)]
    [InlineData("a?@p", "a ? @p", SqlBinaryOperator.JsonExists)]
    [InlineData("@p ?/* key */'a'", "@p ? 'a'", SqlBinaryOperator.JsonExists)]
    [InlineData("a?|$1", "a ?| $1", SqlBinaryOperator.JsonExistsAny)]
    [InlineData("a?&$keys", "a ?& $keys", SqlBinaryOperator.JsonExistsAll)]
    [InlineData("a <@'{}'::JSONB", "a <@ CAST('{}' AS JSONB)", SqlBinaryOperator.JsonContainedBy)]
    public void Parse_AdjacentOperatorsAndParameters_ShouldRoundTrip(string sql, string canonical, SqlBinaryOperator op)
    {
        var binary = ParseColumn(sql).ShouldBeOfType<SqlBinaryExpression>();

        binary.Operator.ShouldBe(op);
        SqlExpressionRenderer.Render(binary).ShouldBe(canonical);
        var roundTrip = ParseColumn(canonical).ShouldBeOfType<SqlBinaryExpression>();
        roundTrip.Operator.ShouldBe(op);
        SqlExpressionRenderer.Render(roundTrip.Left).ShouldBe(SqlExpressionRenderer.Render(binary.Left));
        SqlExpressionRenderer.Render(roundTrip.Right).ShouldBe(SqlExpressionRenderer.Render(binary.Right));
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - JSONB operators share the generic operator precedence")]
    [InlineData("a @> b || c", SqlBinaryOperator.Concat, SqlBinaryOperator.JsonContains, false)]
    [InlineData("a || b <@ c", SqlBinaryOperator.JsonContainedBy, SqlBinaryOperator.Concat, false)]
    [InlineData("a ? (b || c)", SqlBinaryOperator.JsonExists, SqlBinaryOperator.Concat, true)]
    [InlineData("a -> 'b' ?| c", SqlBinaryOperator.JsonExistsAny, SqlBinaryOperator.JsonAccess, false)]
    [InlineData("a ?& b + c", SqlBinaryOperator.JsonExistsAll, SqlBinaryOperator.Add, true)]
    [InlineData("a ? b = c", SqlBinaryOperator.Equal, SqlBinaryOperator.JsonExists, false)]
    public void Parse_MixedPrecedence_ShouldPreserveGrouping(string sql, SqlBinaryOperator outer, SqlBinaryOperator inner, bool innerOnRight)
    {
        var binary = ParseColumn(sql).ShouldBeOfType<SqlBinaryExpression>();

        binary.Operator.ShouldBe(outer);
        (innerOnRight ? binary.Right : binary.Left).ShouldBeOfType<SqlBinaryExpression>().Operator.ShouldBe(inner);
        SqlExpressionRenderer.Render(binary).ShouldBe(sql);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Operand question marks and unsupported parameter forms retain their diagnostics")]
    [InlineData("SELECT ?", "?", true)]
    [InlineData("SELECT ?1", "?", true)]
    [InlineData("SELECT a @> ?", "?", true)]
    [InlineData("SELECT a ? ?", "?", true)]
    [InlineData("SELECT ?| a", "?", true)]
    [InlineData("SELECT ?& a", "?", true)]
    [InlineData("SELECT :name", ":name", true)]
    [InlineData("SELECT :1", ":", true)]
    [InlineData("SELECT a ? FROM t", "?", false)]
    [InlineData("SELECT a FROM t ?", "?", false)]
    [InlineData("SELECT a ?12", "?", false)]
    public void Parse_UnsupportedParameter_ShouldRetainCodeAndMessage(string sql, string token, bool operand)
    {
        var statement = new SqlQueryParser().Parse(sql);

        int start = sql.LastIndexOf(token, StringComparison.Ordinal);
        var diagnostic = statement.Diagnostics.Single(item => item.Start == start);
        diagnostic.Code.ShouldBe("CS00003");
        diagnostic.End.ShouldBe(start + token.Length);
        if (operand)
        {
            diagnostic.Message.ShouldBe(QueryDiagnostics.UnsupportedParameterForm("CS00003",
                Location.Create(1, 1, start, start + token.Length)).Message);
        }
        else
        {
            diagnostic.Message.ShouldContain("Unexpected character '?'", Case.Sensitive);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - JSONB operator punctuation must be adjacent")]
    [InlineData("SELECT a @ > @p")]
    [InlineData("SELECT a @/* gap */> @p")]
    [InlineData("SELECT a < /* gap */ @ @p")]
    [InlineData("SELECT a ? | @p")]
    [InlineData("SELECT a ?/* gap */& @p")]
    public void Parse_SplitOperator_ShouldRefuse(string sql)
    {
        var statement = new SqlQueryParser().Parse(sql);

        statement.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS00003");
    }

    private static SqlExpression ParseColumn(string sql)
    {
        var statement = new SqlQueryParser().Parse("SELECT " + sql + ";").ShouldBeOfType<SqlQueryStatement>();
        statement.Diagnostics.Select(diagnostic => diagnostic.Message).ShouldBeEmpty();
        return statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>().Columns.ShouldHaveSingleItem().Expression;
    }
}
