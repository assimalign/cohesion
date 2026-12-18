using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

public sealed class SqlFullTextParserTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Language] - FULLTEXT accepts contextual names and round trips configuration")]
    [InlineData("", "english")]
    [InlineData(" WITH (config = 'simple')", "simple")]
    public void Parse_FullTextIndex_ShouldRetainColumnsAndConfig(string clause, string config)
    {
        var parser = new SqlQueryParser();
        var statement = parser.Parse("CREATE INDEX IF NOT EXISTS config ON fulltext USING FULLTEXT(fulltext,config)" + clause);
        statement.Diagnostics.ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error);
        var index = statement.ShouldBeOfType<SqlQueryStatement>().SqlExpression.ShouldBeOfType<SqlCreateIndexExpression>();
        index.Columns.ShouldBe(["fulltext", "config"]);
        index.Method.ShouldBe(SqlIndexMethod.FullText);
        index.SpatialExtent.ShouldBeNull();
        index.FullTextConfig.ShouldBe(config);
        var restored = parser.Parse(SqlExpressionRenderer.Render(index)).ShouldBeOfType<SqlQueryStatement>();
        restored.Diagnostics.ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error);
        restored.SqlExpression.ShouldBeOfType<SqlCreateIndexExpression>().FullTextConfig.ShouldBe(config);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Text search operators and typed literals render stable SQL")]
    [InlineData("SELECT CAST(config AS tsvector)@@'cat'::tsquery FROM fulltext")]
    [InlineData("SELECT !!tsquery 'dog' && (tsquery 'cat' || tsquery 'fox') <-> tsquery 'red'")]
    [InlineData("SELECT 'cat'::tsquery @@ tsvector 'cat:1'")]
    [InlineData("SELECT fulltext,config FROM config WHERE to_tsvector(fulltext) @@ websearch_to_tsquery(@term)")]
    public void Render_SearchExpressions_ShouldRoundTrip(string sql)
    {
        var parser = new SqlQueryParser();
        string canonical = Render(sql);
        Render(canonical).ShouldBe(canonical);

        string Render(string text)
        {
            var statement = parser.Parse(text).ShouldBeOfType<SqlQueryStatement>();
            statement.Diagnostics.ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error);
            return SqlExpressionRenderer.Render(statement.SqlExpression.ShouldBeOfType<SqlSelectExpression>());
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Invalid FULLTEXT syntax and declared text search types have diagnostics")]
    [InlineData("CREATE UNIQUE INDEX ix ON t USING FULLTEXT(body)")]
    [InlineData("CREATE INDEX ix ON t USING FULLTEXT(lower(body))")]
    [InlineData("CREATE INDEX ix ON t USING FULLTEXT(body ASC)")]
    [InlineData("CREATE INDEX ix ON t USING FULLTEXT(body DESC)")]
    [InlineData("CREATE INDEX ix ON t USING FULLTEXT(body NULLS LAST)")]
    [InlineData("CREATE INDEX ix ON t USING FULLTEXT(body) INCLUDE (a)")]
    [InlineData("CREATE INDEX ix ON t USING FULLTEXT(body) WHERE true")]
    [InlineData("CREATE INDEX ix ON t USING FULLTEXT(body) WITH (config = config)")]
    [InlineData("CREATE INDEX ix ON t USING FULLTEXT(body) WITH (other = 'english')")]
    [InlineData("CREATE TABLE t(body tsvector)")]
    [InlineData("CREATE TABLE t(body tsquery[])")]
    [InlineData("CREATE TABLE t(body tsquery ARRAY)")]
    [InlineData("CREATE TABLE t(body TEXT DEFAULT tsquery 'fox')")]
    [InlineData("CREATE DOMAIN d AS tsvector")]
    [InlineData("CREATE FUNCTION f(a tsquery) RETURNS TEXT RETURN 'a'")]
    [InlineData("CREATE FUNCTION f(a TEXT) RETURNS tsvector RETURN a")]
    [InlineData("CREATE TABLE t(x TEXT DEFAULT CAST('fox' AS tsquery))")]
    public void Parse_UnsupportedDeclaration_ShouldRefuse(string sql)
    {
        string expected = sql.Contains("tsvector") || sql.Contains("tsquery") ? "CS05100" : "CS00003";
        new SqlQueryParser().Parse(sql).Diagnostics.ShouldContain(d => d.Code == expected);
    }
}
