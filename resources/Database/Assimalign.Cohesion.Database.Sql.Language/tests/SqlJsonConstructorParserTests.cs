using System.Linq;

using Assimalign.Cohesion.Database.Types;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

public sealed class SqlJsonConstructorParserTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Language] - JSON constructor syntax round-trips")]
    [InlineData("JSON_OBJECT('a' VALUE 1, @key : @value ABSENT ON NULL WITH UNIQUE RETURNING JSONB)")]
    [InlineData("JSON_OBJECT(1 + 2 : 1 WITHOUT UNIQUE KEYS RETURNING CHARACTER VARYING(7))")]
    [InlineData("JSON_OBJECT(RETURNING BYTEA)")]
    [InlineData("JSON_ARRAY()")]
    [InlineData("JSON_ARRAY(NULL, JSON_OBJECT('nested':TRUE) NULL ON NULL RETURNING CHAR(20))")]
    [InlineData("JSON_ARRAY(SELECT v FROM (VALUES (2),(1)) AS t(v) ORDER BY v RETURNING JSONB)")]
    [InlineData("JSON_ARRAY(VALUES (1), (NULL), (3) RETURNING JSONB)")]
    [InlineData("JSON_ARRAY((SELECT 1), (SELECT NULL) ABSENT ON NULL)")]
    [InlineData("JSON_OBJECTAGG(k : v ABSENT ON NULL WITH UNIQUE KEYS RETURNING JSONB) FILTER (WHERE v > 0)")]
    [InlineData("JSON_ARRAYAGG(v ORDER BY k DESC NULLS FIRST NULL ON NULL RETURNING JSON) FILTER (WHERE v > 0)")]
    [InlineData("JSON_ARRAYAGG(v) FILTER (WHERE v > 0) OVER (ORDER BY k)")]
    [InlineData("JSONB_AGG(DISTINCT v ORDER BY v DESC) FILTER (WHERE v > 0)")]
    [InlineData("JSONB_BUILD_OBJECT(@key, TO_JSONB(@value))")]
    public void Parse_JsonConstructor_ShouldRenderCanonicalSql(string expression)
    {
        var parsed = ParseExpression(expression);
        string rendered = SqlExpressionRenderer.Render(parsed);

        SqlExpressionRenderer.Render(ParseExpression(rendered)).ShouldBe(rendered);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - SQL/JSON clauses are attached to their function call")]
    public void Parse_JsonConstructorClauses_ShouldExposePublicTree()
    {
        var call = ParseExpression("JSON_OBJECTAGG(k VALUE v ABSENT ON NULL WITHOUT UNIQUE RETURNING JSONB) FILTER (WHERE v > 0)")
            .ShouldBeOfType<SqlFunctionCallExpression>();
        var options = call.JsonConstructor.ShouldNotBeNull();

        call.Arguments.Count.ShouldBe(2);
        call.Filter.ShouldNotBeNull();
        options.AbsentOnNull.ShouldBe(true);
        options.WithUniqueKeys.ShouldBe(false);
        options.Returning.ShouldBe("JSONB");
        options.ReturningType!.Type.ShouldBe(DatabaseType.JsonBinary);
        ParseExpression("jsonb_build_object('k', 1)").ShouldBeOfType<SqlFunctionCallExpression>().JsonConstructor.ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Invalid SQL/JSON constructor clauses are refused")]
    [InlineData("JSON_OBJECT('k', 1)", "CS00003")]
    [InlineData("JSON_OBJECT('k' VALUE 1 WITH KEYS)", "CS00003")]
    [InlineData("JSON_ARRAY(1 ABSENT NULL)", "CS00003")]
    [InlineData("JSON_ARRAY(1 WITH UNIQUE KEYS)", "CS00003")]
    [InlineData("JSON_ARRAYAGG(DISTINCT v)", "CS00003")]
    [InlineData("JSON_OBJECTAGG(k : v ORDER BY v)", "CS00003")]
    [InlineData("JSON_OBJECT(WITH UNIQUE KEYS)", "CS00003")]
    [InlineData("JSON_ARRAY('[]' FORMAT JSON)", "CS01096")]
    [InlineData("JSON_OBJECT('k' : '[]' FORMAT JSON)", "CS01096")]
    [InlineData("JSON_ARRAYAGG(v FORMAT JSON ENCODING UTF8)", "CS01096")]
    [InlineData("JSON_ARRAY(SELECT v FROM t FORMAT JSON)", "CS01096")]
    [InlineData("JSON_ARRAY(1 RETURNING BYTEA FORMAT JSON ENCODING UTF8)", "CS01096")]
    public void Parse_InvalidJsonConstructor_ShouldReportDiagnostic(string expression, string code)
    {
        var statement = new SqlQueryParser().Parse("SELECT " + expression + " FROM t;");

        statement.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == code);
    }

    private static SqlExpression ParseExpression(string expression)
    {
        var statement = new SqlQueryParser().Parse("SELECT " + expression + ";");
        statement.Diagnostics.ShouldBeEmpty(string.Join("\n", statement.Diagnostics.Select(diagnostic => diagnostic.Message)));
        return statement.ShouldBeOfType<SqlQueryStatement>().SqlExpression.ShouldBeOfType<SqlSelectExpression>().Columns[0].Expression;
    }
}
