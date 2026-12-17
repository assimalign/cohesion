using System.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Graph.Language.Tests;

public sealed class GqlSearchParserTests
{
    [Theory(DisplayName = "Cohesion Test [Graph.Language] - Render and reparse full-text targets and searches")]
    [InlineData("CREATE FULLTEXT INDEX FOR (n:A) ON EACH [n.title]")]
    [InlineData("CREATE FULLTEXT INDEX ix IF NOT EXISTS FOR (n:A|B) ON EACH [n.title,n.body] OPTIONS {analyzer:'english'}")]
    [InlineData("CREATE FULLTEXT INDEX IF NOT EXISTS FOR ()-[r:A|B]-() ON EACH [r.p]")]
    [InlineData("CREATE FULLTEXT INDEX \"i x\" FOR (q:\"x\"\"y\") ON EACH [q.\"p q\"] OPTIONS {analyzer:'a''b'}")]
    [InlineData("MATCH (n) SEARCH n IN (FULLTEXT INDEX ix FOR 'term') RETURN n")]
    [InlineData("MATCH (n:A|B) SEARCH n IN (FULLTEXT INDEX ix FOR $q LIMIT $k) SCORE AS s WHERE s>0 RETURN n,s ORDER BY s DESC LIMIT 1")]
    [InlineData("MATCH (a) MATCH ()-[r:T]->() SEARCH r IN (FULLTEXT INDEX ix FOR lower(a.p) LIMIT 0) RETURN r")]
    public void Parse_ValidForms_ShouldRenderCanonicalSyntax(string text)
    {
        var parser = new GqlQueryParser();
        var first = (GqlQueryStatement)parser.Parse(text);
        first.Diagnostics.ShouldBeEmpty();
        var canonical = first.GqlExpression.ToString();
        var second = (GqlQueryStatement)parser.Parse(canonical);
        second.Diagnostics.ShouldBeEmpty(canonical);
        second.GqlExpression.ToString().ShouldBe(canonical);
        canonical.ShouldContain("FULLTEXT INDEX", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Language] - Full-text words remain ordinary identifiers")]
    [InlineData("search")] [InlineData("score")] [InlineData("fulltext")] [InlineData("each")]
    [InlineData("options")] [InlineData("analyzer")] [InlineData("vector")]
    public void Parse_ContextualWord_ShouldAcceptBindingsAndFields(string word)
    {
        new GqlQueryParser().Parse($"MATCH ({word}:{word}) RETURN {word}.{word} AS {word}").Diagnostics.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Language] - Refuse malformed and unavailable full-text syntax")]
    [InlineData("CREATE FULLTEXT TEXT INDEX ix FOR (n:A) ON EACH [n.p]", "CG00002")]
    [InlineData("CREATE FULLTEXT INDEX ix FOR (n:A) ON EACH [x.p]", "CG01022")]
    [InlineData("CREATE FULLTEXT INDEX ix FOR (n:A|A) ON EACH [n.p]", "CG00002")]
    [InlineData("CREATE FULLTEXT INDEX ix FOR (n:A) ON EACH [n.p,n.p]", "CG00002")]
    [InlineData("CREATE FULLTEXT INDEX ix FOR (n:A) ON EACH []", "CG00002")]
    [InlineData("CREATE FULLTEXT INDEX ix FOR (n) ON EACH [n.p]", "CG00002")]
    [InlineData("CREATE FULLTEXT INDEX ix FOR (n:A) ON (n.p)", "CG00002")]
    [InlineData("CREATE FULLTEXT INDEX ix FOR (n:A) ON EACH [n.p] OPTIONS {indexConfig:{}}", "CK00001")]
    [InlineData("CREATE FULLTEXT INDEX ix FOR (n:A) ON EACH [n.p] OPTIONS {eventually_consistent:true}", "CK00001")]
    [InlineData("MATCH (n) SEARCH x IN (FULLTEXT INDEX ix FOR 'a') RETURN n", "CK00001")]
    [InlineData("MATCH (n),(m) SEARCH n IN (FULLTEXT INDEX ix FOR 'a') RETURN n", "CK00001")]
    [InlineData("OPTIONAL MATCH (n) SEARCH n IN (FULLTEXT INDEX ix FOR 'a') RETURN n", "CK00001")]
    [InlineData("MATCH (n) SEARCH n IN (VECTOR INDEX ix FOR [1] LIMIT 1) RETURN n", "CK00001")]
    [InlineData("MATCH (n) SEARCH n IN (FULLTEXT INDEX $ix FOR 'a') RETURN n", "CK00001")]
    [InlineData("MATCH (n) SEARCH n IN (FULLTEXT INDEX ix FOR 'a' SKIP 2) RETURN n", "CK00001")]
    [InlineData("MATCH (n) SEARCH n IN (FULLTEXT INDEX ix FOR 'a' WITH ANALYZER 'simple') RETURN n", "CK00001")]
    [InlineData("MATCH (n) SEARCH n IN (FULLTEXT INDEX ix FOR 'a' LIMIT -1) RETURN n", "CG00002")]
    [InlineData("MATCH (n) SEARCH n IN (FULLTEXT INDEX ix FOR 'a') SCORE x RETURN n", "CG00002")]
    [InlineData("CALL db.index.fulltext.queryNodes('ix','a')", "CK00001")]
    [InlineData("CALL db.index.fulltext.queryRelationships('ix','a')", "CK00001")]
    public void Parse_UnsupportedForms_ShouldDiagnose(string text, string code)
    {
        var statement = new GqlQueryParser().Parse(text);
        statement.Diagnostics.First().Code.ShouldBe(code);
    }
}
