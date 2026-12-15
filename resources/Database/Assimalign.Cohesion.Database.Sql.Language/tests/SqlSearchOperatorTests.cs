using System.Collections.Generic;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

/// <summary>
/// Checks the shared lexer's boundaries and the SQL interpretation of adjacent punctuation.
/// </summary>
public sealed class SqlSearchOperatorTests
{
    /// <summary>
    /// Checks binary operator selection before and after canonical rendering.
    /// </summary>
    /// <param name="expression">The expression to parse.</param>
    /// <param name="tokens">The expected sequence of token values.</param>
    /// <param name="expected">The operator represented in the syntax tree.</param>
    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Search, array and JSON operators preserve token boundaries")]
    [InlineData("a&&b", "a & & b", SqlBinaryOperator.ArrayOverlap)]
    [InlineData("a&b", "a & b", SqlBinaryOperator.BitwiseAnd)]
    [InlineData("a@@q", "a @@ q", SqlBinaryOperator.TextMatch)]
    [InlineData("a@@@p", "a @@ @p", SqlBinaryOperator.TextMatch)]
    [InlineData("a@>b", "a @ > b", SqlBinaryOperator.JsonContains)]
    [InlineData("a<@ b", "a < @ b", SqlBinaryOperator.JsonContainedBy)]
    [InlineData("a<@@p", "a < @ @p", SqlBinaryOperator.JsonContainedBy)]
    [InlineData("a<@p", "a < @p", SqlBinaryOperator.LessThan)]
    [InlineData("a<->b", "a < -> b", SqlBinaryOperator.QueryPhrase)]
    [InlineData("a<b", "a < b", SqlBinaryOperator.LessThan)]
    [InlineData("a<<b", "a < < b", SqlBinaryOperator.ShiftLeft)]
    [InlineData("a||b", "a || b", SqlBinaryOperator.Concat)]
    [InlineData("a->b", "a -> b", SqlBinaryOperator.JsonAccess)]
    [InlineData("a->>b", "a -> > b", SqlBinaryOperator.JsonTextAccess)]
    [InlineData("a?&b", "a ? & b", SqlBinaryOperator.JsonExistsAll)]
    [InlineData("a?|b", "a ? | b", SqlBinaryOperator.JsonExistsAny)]
    public void Parse_AdjacentOperators_ShouldPreserveOperands(string expression, string tokens, SqlBinaryOperator expected)
    {
        TokenValues(expression).ShouldBe(tokens);
        var select = Parse("SELECT " + expression);
        foreach (var tree in new[] { select, Parse(SqlExpressionRenderer.Render(select)) })
        {
            var binary = tree.Columns[0].Expression.ShouldBeOfType<SqlBinaryExpression>();
            binary.Operator.ShouldBe(expected);
            if (expression.EndsWith("@p", System.StringComparison.Ordinal))
            { binary.Right.ShouldBeOfType<SqlParameterExpression>().ParameterName.ShouldBe("@p"); }
            else { binary.Right.ShouldBeOfType<SqlColumnReferenceExpression>(); }
        }
    }

    /// <summary>
    /// Checks that query negation and arithmetic signs stay distinct.
    /// </summary>
    /// <param name="expression">The prefix expression.</param>
    /// <param name="tokens">The expected token values.</param>
    /// <param name="expected">The unary operator.</param>
    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Prefix search and arithmetic operators round trip")]
    [InlineData("!!q", "! ! q", SqlUnaryOperator.QueryNot)]
    [InlineData("-n", "- n", SqlUnaryOperator.Negate)]
    public void Parse_PrefixOperators_ShouldPreserveMeaning(string expression, string tokens, SqlUnaryOperator expected)
    {
        TokenValues(expression).ShouldBe(tokens);
        var select = Parse("SELECT " + expression);
        foreach (var tree in new[] { select, Parse(SqlExpressionRenderer.Render(select)) })
        { tree.Columns[0].Expression.ShouldBeOfType<SqlUnaryExpression>().Operator.ShouldBe(expected); }
    }

    /// <summary>
    /// Ensures that a Boolean function can combine query literals inside its body.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Search literals are expression values inside a SQL function")]
    public void Parse_SearchFunctionBody_ShouldAcceptBothLiteralForms()
    {
        const string sql = "CREATE FUNCTION matches(x TEXT) RETURNS BOOLEAN IMMUTABLE RETURN " +
            "to_tsvector(x) @@ ('cat'::tsquery && tsquery 'dog')";
        new SqlQueryParser().Parse(sql).Diagnostics.ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error);
    }

    private static SqlSelectExpression Parse(string sql)
    {
        var statement = new SqlQueryParser().Parse(sql).ShouldBeOfType<SqlQueryStatement>();
        statement.Diagnostics.ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error);
        return statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>();
    }

    private static string TokenValues(string expression)
    {
        var values = new List<string>();
        var lexer = new TokenLexer(expression, SqlLanguageProfile.Instance.ToLexerOptions());
        foreach (var token in lexer) { values.Add(token.Value.ToString()); }
        return string.Join(' ', values);
    }
}
