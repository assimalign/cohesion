using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

public sealed class SqlIndexKeyOrderParserTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Index key order: defaults and explicit NULL placement round trip (#1631)")]
    [InlineData("a ASC NULLS FIRST,b DESC NULLS LAST,c ASC NULLS LAST,d DESC NULLS FIRST", "a, b DESC, c NULLS LAST, d DESC NULLS FIRST")]
    [InlineData("a,b DESC,c NULLS LAST,d DESC NULLS FIRST", "a, b DESC, c NULLS LAST, d DESC NULLS FIRST")]
    public void Parse_KeyOptions_ShouldNormalizeAndRoundTrip(string columns, string expected)
    {
        // Arrange
        var parser = new SqlQueryParser();
        var statement = parser.Parse("CREATE UNIQUE INDEX ix ON t(" + columns + ") WHERE a > 0").ShouldBeOfType<SqlQueryStatement>();
        var index = statement.SqlExpression.ShouldBeOfType<SqlCreateIndexExpression>();

        // Act
        string text = SqlExpressionRenderer.Render(index);
        var restored = parser.Parse(text).ShouldBeOfType<SqlQueryStatement>();

        // Assert
        default(SqlIndexKeyOrder).ShouldBe(SqlIndexKeyOrder.AscendingNullsFirst);
        statement.Diagnostics.ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error);
        index.KeyOrders.ShouldBe([SqlIndexKeyOrder.AscendingNullsFirst, SqlIndexKeyOrder.DescendingNullsLast,
            SqlIndexKeyOrder.AscendingNullsLast, SqlIndexKeyOrder.DescendingNullsFirst]);
        text.ShouldBe("CREATE UNIQUE INDEX ix ON t (" + expected + ") WHERE a > 0");
        restored.Diagnostics.ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error);
        restored.SqlExpression.ShouldBeOfType<SqlCreateIndexExpression>().KeyOrders.ShouldBe(index.KeyOrders);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Included columns retain their declaration order and identifier spelling")]
    public void Parse_IncludedColumns_ShouldRoundTrip()
    {
        // Arrange
        var parser = new SqlQueryParser();
        const string source = "create unique index if not exists ix on t(k desc) include (include, \"select\", \"a b\") where k > 0";
        var parsed = parser.Parse(source).ShouldBeOfType<SqlQueryStatement>();
        parsed.Diagnostics.ShouldNotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        var index = parsed.SqlExpression.ShouldBeOfType<SqlCreateIndexExpression>();

        // Act
        string canonical = SqlExpressionRenderer.Render(index);
        var restored = parser.Parse(canonical).ShouldBeOfType<SqlQueryStatement>();

        // Assert
        canonical.ShouldBe("CREATE UNIQUE INDEX IF NOT EXISTS ix ON t (k DESC) INCLUDE (include, \"select\", \"a b\") WHERE k > 0");
        index.Columns.ShouldBe(["k"]);
        index.IncludedColumns.ShouldBe(["include", "select", "a b"]);
        restored.Diagnostics.ShouldNotContain(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        restored.SqlExpression.ShouldBeOfType<SqlCreateIndexExpression>().IncludedColumns.ShouldBe(index.IncludedColumns);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Included columns require an unqualified nonempty list before WHERE")]
    [InlineData("CREATE INDEX ix ON t(k) INCLUDE")]
    [InlineData("CREATE INDEX ix ON t(k) INCLUDE a")]
    [InlineData("CREATE INDEX ix ON t(k) INCLUDE ()")]
    [InlineData("CREATE INDEX ix ON t(k) INCLUDE (a,)")]
    [InlineData("CREATE INDEX ix ON t(k) INCLUDE (,a)")]
    [InlineData("CREATE INDEX ix ON t(k) INCLUDE (a")]
    [InlineData("CREATE INDEX ix ON t(k) INCLUDE (t.a)")]
    [InlineData("CREATE INDEX ix ON t(k) INCLUDE (a + 1)")]
    [InlineData("CREATE INDEX ix ON t(k) INCLUDE ((a))")]
    [InlineData("CREATE INDEX ix ON t(k) INCLUDE (LOWER(a))")]
    [InlineData("CREATE INDEX ix ON t(k) INCLUDE (a COLLATE binary)")]
    [InlineData("CREATE INDEX ix ON t(k) INCLUDE (a opclass)")]
    [InlineData("CREATE INDEX ix ON t(k) INCLUDE (a ASC)")]
    [InlineData("CREATE INDEX ix ON t(k) INCLUDE (a DESC)")]
    [InlineData("CREATE INDEX ix ON t(k) INCLUDE (a NULLS LAST)")]
    [InlineData("CREATE INDEX ix ON t(k) INCLUDE (a NULLS FIRST)")]
    [InlineData("CREATE INDEX ix ON t(k) INCLUDE (a) INCLUDE (b)")]
    [InlineData("CREATE INDEX ix ON t(k) WHERE k > 0 INCLUDE (a)")]
    [InlineData("CREATE TABLE t(k INT PRIMARY KEY INCLUDE (a),a INT)")]
    [InlineData("CREATE TABLE t(k INT UNIQUE INCLUDE (a),a INT)")]
    [InlineData("CREATE TABLE t(k INT,a INT, PRIMARY KEY(k) INCLUDE (a))")]
    [InlineData("CREATE TABLE t(k INT,a INT, UNIQUE(k) INCLUDE (a))")]
    [InlineData("ALTER TABLE t ADD CONSTRAINT uq UNIQUE(k) INCLUDE (a)")]
    public void Parse_InvalidInclude_ShouldReturnSyntaxDiagnostic(string sql)
    {
        // Act
        var parsed = new SqlQueryParser().Parse(sql);

        // Assert
        parsed.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS00003" && diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Constraint keys: index directions are syntax errors (#1631)")]
    [InlineData("CREATE TABLE t(a INT, PRIMARY KEY(a DESC))")]
    [InlineData("CREATE TABLE t(a INT, UNIQUE(a ASC))")]
    [InlineData("ALTER TABLE t ADD CONSTRAINT uq UNIQUE(a NULLS FIRST)")]
    public void Parse_ConstraintKeyOptions_ShouldRefuseWithSyntaxCode(string sql)
    {
        // Arrange / Act
        var statement = new SqlQueryParser().Parse(sql);

        // Assert
        statement.Diagnostics.ShouldContain(d => d.Code == "CS00003" && d.Severity == DiagnosticSeverity.Error);
    }
}
