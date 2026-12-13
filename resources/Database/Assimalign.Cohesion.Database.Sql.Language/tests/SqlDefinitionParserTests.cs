using System.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

public sealed class SqlDefinitionParserTests
{
    [Fact(DisplayName = "Cohesion Test [Sql.Language] - CREATE FUNCTION preserves the single body and PostgreSQL defaults")]
    public void Parse_FunctionDefaults_ShouldBeVolatileAndCalledOnNull()
    {
        // Arrange
        var parser = new SqlQueryParser();
        // Act
        var statement = (SqlQueryStatement)parser.Parse("CREATE FUNCTION f(p NUMERIC(10,2), q TEXT) RETURNS INT RETURN LENGTH(q);");
        // Assert
        statement.Diagnostics.ShouldBeEmpty();
        var definition = statement.SqlExpression.ShouldBeOfType<SqlCreateFunctionExpression>();
        definition.OrReplace.ShouldBeFalse();
        definition.Parameters.Count.ShouldBe(2);
        definition.Parameters[0].DataType.ShouldBe("NUMERIC(10,2)");
        definition.Volatility.ShouldBe("VOLATILE");
        definition.IsStrict.ShouldBeFalse();
        definition.Body.ShouldBeOfType<SqlFunctionCallExpression>();
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Replacement retains the signature and one SQL expression")]
    [InlineData("CREATE OR REPLACE FUNCTION f(x INT) RETURNS INT RETURN x")]
    [InlineData("create or /* option */ replace function f(x INT) returns INT language sql begin atomic return x; end")]
    public void Parse_FunctionReplacement_ShouldRetainIdentityAndBody(string sql)
    {
        // Arrange
        var parser = new SqlQueryParser();

        // Act
        var statement = (SqlQueryStatement)parser.Parse(sql + ";");

        // Assert
        statement.Diagnostics.ShouldBeEmpty();
        var definition = statement.SqlExpression.ShouldBeOfType<SqlCreateFunctionExpression>();
        definition.OrReplace.ShouldBeTrue();
        definition.Name.ShouldBe("f");
        definition.Parameters.ShouldHaveSingleItem().Name.ShouldBe("x");
        SqlExpressionRenderer.Render(definition.Body).ShouldBe("x");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - LANGUAGE SQL composes with each option order and scalar query body")]
    [InlineData("LANGUAGE SQL STABLE STRICT", "RETURN (SELECT x FROM t WHERE id = p)")]
    [InlineData("STABLE LANGUAGE sql STRICT", "BEGIN ATOMIC RETURN (SELECT x FROM t WHERE id = p); END")]
    [InlineData("STRICT STABLE LANGUAGE SQL", "BEGIN ATOMIC RETURN (SELECT CASE WHEN x IS NULL THEN 1 ELSE x END FROM t); END")]
    [InlineData("LANGUAGE 'sql' STRICT STABLE", "RETURN (SELECT MAX(x) FROM t)")]
    [InlineData("STABLE STRICT LANGUAGE \"sql\"", "RETURN (SELECT x FROM t WHERE id = (SELECT p))")]
    [InlineData("STABLE STRICT", "BEGIN ATOMIC RETURN (SELECT x FROM t WHERE id = p); END")]
    public void Parse_FunctionQuery_ShouldNormalizeBody(string options, string body)
    {
        // Arrange
        var parser = new SqlQueryParser();
        string sql = $"CREATE OR REPLACE FUNCTION f(p INT) RETURNS INT {options} {body};";

        // Act
        var statement = (SqlQueryStatement)parser.Parse(sql);

        // Assert
        statement.Diagnostics.ShouldBeEmpty();
        var definition = statement.SqlExpression.ShouldBeOfType<SqlCreateFunctionExpression>();
        definition.OrReplace.ShouldBeTrue();
        definition.Volatility.ShouldBe("STABLE");
        definition.IsStrict.ShouldBeTrue();
        definition.Body.ShouldBeOfType<SqlSubqueryExpression>().Select.ShouldBeOfType<SqlSelectExpression>();
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Unsupported SQL routine languages have a capability diagnostic")]
    [InlineData("plpgsql")]
    [InlineData("C")]
    [InlineData("'python'")]
    [InlineData("\"SQL\"")]
    public void Parse_UnsupportedFunctionLanguage_ShouldRefuseLanguage(string language)
    {
        // Arrange
        var parser = new SqlQueryParser();
        string sql = $"CREATE FUNCTION f() RETURNS INT LANGUAGE {language} RETURN 1;";

        // Act
        var diagnostic = parser.Parse(sql).Diagnostics.ShouldHaveSingleItem();

        // Assert
        diagnostic.Code.ShouldBe("CK00001");
        diagnostic.Message!.ShouldContain("LANGUAGE " + language, Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - The inner semicolon terminates only the RETURN")]
    public void Parse_AtomicBodyWithoutOuterTerminator_ShouldReportMissingTerminator()
    {
        // Arrange
        var parser = new SqlQueryParser();

        // Act
        var statement = parser.Parse("CREATE FUNCTION f() RETURNS INT BEGIN ATOMIC RETURN 1; END");

        // Assert
        statement.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS00009");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - SQL function and domain DDL parses in the shared grammar")]
    [InlineData("CREATE FUNCTION f() RETURNS INT STABLE CALLED ON NULL INPUT RETURN 1")]
    [InlineData("CREATE FUNCTION f(p INT) RETURNS INT STRICT IMMUTABLE RETURN p + 1")]
    [InlineData("CREATE FUNCTION language(sql INT) RETURNS INT LANGUAGE SQL CALLED ON NULL INPUT RETURN sql")]
    [InlineData("CREATE FUNCTION atomic() RETURNS INT CALLED ON NULL INPUT LANGUAGE SQL RETURN 1")]
    [InlineData("SELECT language, sql, atomic FROM t")]
    [InlineData("DROP FUNCTION f(INT, TEXT)")]
    [InlineData("CREATE DOMAIN positive AS INT DEFAULT 1 NOT NULL CONSTRAINT positive_check CHECK (VALUE > 0)")]
    [InlineData("DROP DOMAIN positive")]
    public void Parse_DefinitionDdl_ShouldHaveNoDiagnostics(string sql)
    {
        // Arrange
        var parser = new SqlQueryParser();
        // Act
        var statement = parser.Parse(sql + ";");
        // Assert
        statement.Diagnostics.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Duplicate function clauses and malformed signatures are refused")]
    [InlineData("CREATE FUNCTION f(p) RETURNS INT RETURN 1")]
    [InlineData("CREATE FUNCTION f() RETURNS INT IMMUTABLE VOLATILE RETURN 1")]
    [InlineData("CREATE FUNCTION f() RETURNS INT STRICT CALLED ON NULL INPUT RETURN 1")]
    [InlineData("CREATE FUNCTION f() RETURNS INT LANGUAGE SQL LANGUAGE SQL RETURN 1")]
    [InlineData("CREATE FUNCTION f() LANGUAGE SQL RETURNS INT RETURN 1")]
    [InlineData("CREATE FUNCTION f() RETURNS INT LANGUAGE RETURN 1")]
    [InlineData("CREATE FUNCTION f() RETURNS INT RETURN 1 LANGUAGE SQL")]
    [InlineData("CREATE FUNCTION f() RETURNS INT BEGIN RETURN 1; END")]
    [InlineData("CREATE FUNCTION f() RETURNS INT BEGIN ATOMIC END")]
    [InlineData("CREATE FUNCTION f() RETURNS INT BEGIN ATOMIC SELECT 1; END")]
    [InlineData("CREATE FUNCTION f() RETURNS INT BEGIN ATOMIC RETURN 1 END")]
    [InlineData("CREATE FUNCTION f() RETURNS INT BEGIN ATOMIC RETURN 1; RETURN 2; END")]
    [InlineData("CREATE FUNCTION f() RETURNS INT BEGIN ATOMIC RETURN 1;")]
    [InlineData("CREATE FUNCTION f() RETURNS INT BEGIN ATOMIC RETURN 1; END; SELECT 1")]
    [InlineData("CREATE OR REPLACE FUNCTION f() RETURNS INT RETURN 1; SELECT 2")]
    [InlineData("CREATE DOMAIN d AS INT CONSTRAINT ck")]
    public void Parse_InvalidDefinition_ShouldReportDiagnostics(string sql)
    {
        // Arrange
        var parser = new SqlQueryParser();
        // Act
        var statement = parser.Parse(sql + ";");
        // Assert
        statement.Diagnostics.Any().ShouldBeTrue();
    }
}
