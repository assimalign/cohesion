using System;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

/// <summary>
/// A text full of lexical errors gets the first 256 of them and one diagnostic that counts the
/// others (#2272), so a pasted binary file does not become a diagnostic per character.
/// </summary>
public sealed class SqlLexicalErrorLimitTests
{
    private const int limit = 256;

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Lexical errors: Should report the first 256 and count the others in one more")]
    [InlineData(limit + 1)]
    [InlineData(limit + 2)]
    [InlineData(100_000)]
    public void Parse_MoreErrorsThanTheLimit_ShouldCountTheOthers(int characters)
    {
        // Arrange
        const string prefix = "SELECT a FROM t ";

        // Act
        var statement = Parse(prefix + new string('§', characters) + ";");

        // Assert
        statement.Diagnostics.Count.ShouldBe(limit + 1);
        var errors = statement.Diagnostics.OrderBy(static error => error.Start).ToArray();
        errors.ShouldAllBe(static error => error.Code == "CS00003" && error.Severity == DiagnosticSeverity.Error);
        for (int i = 0; i < limit; i++)
        {
            errors[i].Start.ShouldBe(prefix.Length + i);
            errors[i].End.ShouldBe(prefix.Length + i + 1);
        }

        errors[limit].Start.ShouldBe(prefix.Length + limit);
        errors[limit].End.ShouldBe(prefix.Length + characters);
        errors[limit].Message.ShouldBe($"Further lexical errors from here on: {characters - limit}.");
        statement.SqlExpression.GetType().ShouldBe(typeof(SqlQueryExpression));
        statement.SqlExpression.CommandType.ShouldBe(SqlQueryCommandType.Select);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Lexical errors: Should report every one up to the limit")]
    public void Parse_AsManyErrorsAsTheLimit_ShouldCountNothing()
    {
        // Act
        var statement = Parse("SELECT a FROM t " + new string('§', limit) + ";");

        // Assert
        statement.Diagnostics.Count.ShouldBe(limit);
        statement.Diagnostics.ShouldAllBe(static error => error.Message!.StartsWith("Unexpected character ", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Lexical errors: Should still report a syntax error before and after the ones that are only counted")]
    public void Parse_SyntaxErrorsAroundTheOmittedOnes_ShouldReportThem()
    {
        // Arrange: a malformed number stays an operand, so the grammar goes on behind each.
        string numbers = string.Join(", ", Enumerable.Repeat("1e", limit + 50));
        string sql = $"SELECT a, , {numbers} FROM t WHERE ;";

        // Act
        var errors = Parse(sql).Diagnostics.OrderBy(static error => error.Start).ToArray();

        // Assert
        errors.Length.ShouldBe(limit + 3);
        errors[0].Start.ShouldBe(sql.IndexOf(", ,", StringComparison.Ordinal) + 2);
        errors[^2].Message.ShouldBe("Further lexical errors from here on: 50.");
        errors[^2].End.ShouldBe(sql.IndexOf(" FROM", StringComparison.Ordinal));
        errors[^1].Start.ShouldBe(sql.Length - 1);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Lexical errors: Should let the counting diagnostic stand for a syntax error between the counted ones")]
    public void Parse_SyntaxErrorAmongTheOmittedOnes_ShouldNotReportIt()
    {
        // Arrange
        string numbers = string.Join(", ", Enumerable.Repeat("1e", limit + 1));

        // Act
        var errors = Parse($"SELECT {numbers}, , 1e FROM t;").Diagnostics;

        // Assert
        errors.Count.ShouldBe(limit + 1);
        errors.Count(static error => error.Message == "Further lexical errors from here on: 2.").ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Lexical errors: Should keep only the command type when an unknown character is counted, not reported")]
    [InlineData("1e", true)]
    [InlineData("§", false)]
    public void Parse_UnknownCharacterAfterTheLimit_ShouldKeepOnlyTheCommandType(string last, bool keepsTree)
    {
        // Arrange: malformed numbers fill the limit, and they leave the tree as it is.
        string numbers = string.Join(", ", Enumerable.Repeat("1e", limit));

        // Act
        var expression = Parse($"SELECT {numbers}, {last} FROM t;").SqlExpression;

        // Assert
        expression.CommandType.ShouldBe(SqlQueryCommandType.Select);
        (expression is SqlSelectExpression).ShouldBe(keepsTree);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Literals: Should keep the digits of an integer as they are written")]
    [InlineData("0")]
    [InlineData("7")]
    [InlineData("00")]
    [InlineData("007")]
    [InlineData("42")]
    [InlineData("042")]
    [InlineData("299")]
    [InlineData("300")]
    [InlineData("999")]
    [InlineData("1000")]
    [InlineData("0000")]
    [InlineData("184467440737095516160")]
    public void Parse_IntegerLiteral_ShouldKeepItsText(string digits)
    {
        // Act
        var select = Parse($"SELECT {digits}, +{digits};").SqlExpression.ShouldBeOfType<SqlSelectExpression>();

        // Assert
        foreach (var column in select.Columns)
        {
            var literal = column.Expression.ShouldBeOfType<SqlLiteralExpression>();
            literal.Value.ShouldBe(digits);
            literal.LiteralType.ShouldBe(SqlLiteralType.Integer);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Literals: Should keep one text for a small number that a statement repeats")]
    public void Parse_SmallIntegerTwice_ShouldShareItsText()
    {
        // Act
        var select = Parse("SELECT 42, +42;").SqlExpression.ShouldBeOfType<SqlSelectExpression>();

        // Assert
        var first = select.Columns[0].Expression.ShouldBeOfType<SqlLiteralExpression>();
        var second = select.Columns[1].Expression.ShouldBeOfType<SqlLiteralExpression>();
        first.Value.ShouldBeSameAs(second.Value);
    }

    private static SqlQueryStatement Parse(string sql) => (SqlQueryStatement)new SqlQueryParser().Parse(sql);
}
