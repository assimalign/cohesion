using System;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

public sealed class SqlParseMemoryLimitTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Parse memory: the parser refuses nonpositive limits")]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_NonpositiveParseMemoryLimit_ShouldRefuse(long limit)
    {
        var options = new SqlQueryParserOptions { ParseMemoryLimit = limit };

        var error = Should.Throw<ArgumentOutOfRangeException>(() => new SqlQueryParser(options));

        error.ActualValue.ShouldBe(limit);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Parse memory: refusal locates the item or scope that crossed the limit")]
    [InlineData("SELECT 1 IN (1,2,3,4,5);", 1231, 21)] // Fifth item grows the backing array.
    [InlineData("INSERT INTO t VALUES(1),(2),(3);", 1116, 28)] // Third row's slot.
    [InlineData("SELECT (((((((((1)))))))));", 561, 15)] // Ninth parenthesis grows the scope stack.
    public void Parse_PastMemoryLimit_ShouldLocateCrossingToken(string sql, long limit, int position)
    {
        // Arrange
        var parser = new SqlQueryParser(new() { ParseMemoryLimit = limit });

        // Act
        var statement = (SqlQueryStatement)parser.Parse(sql);

        // Assert
        var error = statement.Diagnostics.ShouldHaveSingleItem();
        error.Code.ShouldBe("CS05114");
        error.Message.ShouldNotBeNull().ShouldContain(limit.ToString(System.Globalization.CultureInfo.CurrentCulture));
        error.Severity.ShouldBe(DiagnosticSeverity.Error);
        error.Location.ShouldBe(DiagnosticLocation.Absolute);
        error.Start.ShouldBe(position);
        error.End.ShouldBe(position + 1);
        statement.SqlExpression.ShouldBeOfType<SqlQueryExpression>();
        parser.Parse("SELECT 1;").Diagnostics.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Parse memory: the captured byte limit is inclusive")]
    public void Parse_ExactMemoryLimit_ShouldAcceptUntilOneByteLess()
    {
        // Arrange
        const string sql = "SELECT 1 IN (1,2,3,4,5);";
        var options = new SqlQueryParserOptions();
        options.ParseMemoryLimit.ShouldBe(64L * 1024 * 1024);
        options.ParseMemoryLimit = 1264;
        var parser = new SqlQueryParser(options);
        options.ParseMemoryLimit--;

        // Act
        var accepted = parser.Parse(sql);
        var refused = new SqlQueryParser(options).Parse(sql);

        // Assert
        accepted.Diagnostics.ShouldBeEmpty();
        refused.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05114");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Parse memory: lists share one allowance across the statement")]
    public void Parse_MultipleArrays_ShouldShareMemoryLimit()
    {
        // Arrange
        string array = "ARRAY[" + string.Join(',', Enumerable.Repeat("1", 25)) + "]";
        var parser = new SqlQueryParser(new() { ParseMemoryLimit = 4096 });

        // Act
        var one = parser.Parse($"SELECT {array};");
        var two = parser.Parse($"SELECT {array}, {array};");

        // Assert
        one.Diagnostics.ShouldBeEmpty();
        var error = two.Diagnostics.ShouldHaveSingleItem();
        error.Code.ShouldBe("CS05114");
        error.Start!.Value.ShouldBeGreaterThan(array.Length + 7);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Parse memory: an oversized source refuses at the first token")]
    public void Parse_SourceExceedsLimit_ShouldRefuseBeforeCopy()
    {
        // Arrange
        var parser = new SqlQueryParser(new() { ParseMemoryLimit = 1024 });
        string sql = "  SELECT 1;" + new string(' ', 1024);

        // Act
        var statement = parser.Parse(sql);

        // Assert
        var error = statement.Diagnostics.ShouldHaveSingleItem();
        error.Code.ShouldBe("CS05114");
        error.Start.ShouldBe(2);
        error.End.ShouldBe(8);
        statement.Expression.Text.ShouldNotBeNull().ShouldBeEmpty();
        parser.Parse("SELECT 1;").Diagnostics.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Parse memory: a wide literal pays for its value and the retained source")]
    public void Parse_WideLiteral_ShouldLocateLiteral()
    {
        var parser = new SqlQueryParser(new() { ParseMemoryLimit = 4096 });
        string sql = "SELECT '" + new string('x', 1200) + "';";

        var error = parser.Parse(sql).Diagnostics.ShouldHaveSingleItem();

        error.Code.ShouldBe("CS05114");
        error.Start.ShouldBe(7);
        error.End.ShouldBe(sql.Length - 1);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Parse memory: qualification keeps its tree and first trailing dot")]
    [InlineData("t.c", null, "t", "c")]
    [InlineData("\"t\".\"x.y\"", null, "t", "x.y")]
    [InlineData("s.t.c", "s", "t", "c")]
    [InlineData("\"s\".\"t\".\"c\"", "s", "t", "c")]
    [InlineData("s . \"a.b\".\"c\"\"d\"", "s", "a.b", "c\"d")]
    [InlineData("s.t.DEFAULT", "s", "t", "DEFAULT")]
    [InlineData("t.*", null, "t", "*")]
    [InlineData("\"s\".\"t\".*", "s", "t", "*")]
    [InlineData("a.b.c.d", "a", "b", "c", 5)]
    [InlineData("\"a\".\"b\".\"c\".\"d\"", "a", "b", "c", 11)]
    [InlineData("(t.c).d", null, "t", "c", 5)]
    public void Parse_QualifiedName_ShouldPreserveReferenceAndTrailingDot(string name, string? schema,
        string table, string column, int extraDot = -1)
    {
        // Arrange
        const string prefix = "SELECT ";
        var parser = new SqlQueryParser();

        // Act
        var statement = (SqlQueryStatement)parser.Parse(prefix + name + ";");

        // Assert
        var target = statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>().Columns.ShouldHaveSingleItem().Expression;
        if (column == "*")
        {
            var star = target.ShouldBeOfType<SqlQualifiedStarExpression>();
            star.SchemaName.ShouldBe(schema);
            star.TableName.ShouldBe(table);
        }
        else
        {
            var reference = target.ShouldBeOfType<SqlColumnReferenceExpression>();
            reference.SchemaName.ShouldBe(schema);
            reference.TableAlias.ShouldBe(table);
            reference.ColumnName.ShouldBe(column);
        }
        if (extraDot < 0)
        {
            statement.Diagnostics.ShouldBeEmpty();
        }
        else
        {
            var error = statement.Diagnostics.ShouldHaveSingleItem();
            error.Code.ShouldBe("CS00003");
            error.Start.ShouldBe(prefix.Length + extraDot);
            error.End.ShouldBe(prefix.Length + extraDot + 1);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Parse memory: a nesting refusal abandons the scope scan")]
    public void Parse_PastNestingLimit_ShouldPreserveNestingDiagnostic()
    {
        var parser = new SqlQueryParser(new() { ExpressionNestingLimit = 32, ParseMemoryLimit = 8192 });
        string sql = "SELECT " + new string('(', 1000) + "1" + new string(')', 1000) + ";";

        var error = parser.Parse(sql).Diagnostics.Single(d => d.Severity == DiagnosticSeverity.Error);

        error.Code.ShouldBe("CS00006");
        error.Start.ShouldBe(7 + 32);
    }
}
