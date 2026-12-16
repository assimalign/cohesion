using System.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Documents.Language.Tests;

public sealed class OqlSearchTests
{
    [Theory(DisplayName = "Cohesion Test [OQL] - Full-text index paths and analyzer survive statement text replay")]
    [InlineData("CREATE INDEX IF NOT EXISTS fts ON using (fts, using[1].name) USING FTS", "simple")]
    [InlineData("CREATE INDEX IF NOT EXISTS using ON fts (using, fts[1].name) USING FTS WITH {\"analyzer\":\"english\"}", "english")]
    public void Parse_FullTextIndex_ShouldPreserveDefinition(string text, string analyzer)
    {
        var first = Parse(text).ShouldBeOfType<OqlCreateIndexExpression>();
        var second = Parse(first.Text!).ShouldBeOfType<OqlCreateIndexExpression>();

        second.FullTextAnalyzer.ShouldBe(analyzer);
        second.IfNotExists.ShouldBeTrue();
        second.Paths.Count.ShouldBe(2);
        second.Paths[1].Segments[1].Index.ShouldBe(1);
        second.Paths[1].Segments.ShouldBe(first.Paths[1].Segments);
    }

    [Theory(DisplayName = "Cohesion Test [OQL] - Search calls preserve alias, optional path, parameter and score")]
    [InlineData("SELECT SEARCH_SCORE() FROM using fts WHERE SEARCH(fts.using, @q)", 2, 0)]
    [InlineData("SELECT SEARCH_SCORE(using) FROM fts using WHERE SEARCH(using, 'fts:\"red apple\"', {\"index\":\"words\"})", 1, 1)]
    public void Parse_Search_ShouldRetainArguments(string text, int segments, int arity)
    {
        var query = Parse(Parse(text).Text!).ShouldBeOfType<OqlSelectExpression>();
        var search = query.Predicate.ShouldBeOfType<OqlCallExpression>();
        var score = query.Projections.Single().Expression.ShouldBeOfType<OqlCallExpression>();

        score.Name.ShouldBe("SEARCH_SCORE");
        score.Arguments.Count.ShouldBe(arity);
        search.Name.ShouldBe("SEARCH");
        search.Arguments[0].ShouldBeOfType<OqlPathExpression>().Segments.Count.ShouldBe(segments);
        if (segments == 2) { search.Arguments[1].ShouldBeOfType<OqlParameterExpression>(); }
        else
        {
            var option = search.Arguments[2].ShouldBeOfType<OqlObjectExpression>().Members.Single();
            option.Key.ShouldBe("index");
            option.Value.ShouldBeOfType<OqlLiteralExpression>().Value.ShouldBe("words");
        }
    }

    [Fact(DisplayName = "Cohesion Test [OQL] - USING and FTS remain ordinary identifiers outside the index suffix")]
    public void Parse_ContextualWords_ShouldKeepNames()
    {
        Parse("SELECT fts.using AS using FROM using fts");
        Parse("SELECT using.fts AS fts FROM fts using");
        Parse("CREATE INDEX fts ON using (fts, using)").ShouldBeOfType<OqlCreateIndexExpression>().FullTextAnalyzer.ShouldBeNull();
        Parse("DROP INDEX using ON fts");
    }

    [Theory(DisplayName = "Cohesion Test [OQL] - Invalid full-text forms fail with located diagnostics")]
    [InlineData("CREATE UNIQUE INDEX i ON c (a) USING FTS", "CD03029")]
    [InlineData("CREATE INDEX i ON c (a INCLUDE MISSING) USING FTS", "CD03029")]
    [InlineData("CREATE INDEX i ON c (DISTINCT ARRAY x FOR x IN xs END) USING FTS", "CD03029")]
    [InlineData("CREATE INDEX i ON c (a) USING FTS WHERE a=1", "CD03029")]
    [InlineData("CREATE INDEX i ON c (a) USING FTS WITH {\"analyzer\":\"English\"}", "CD03030")]
    [InlineData("CREATE INDEX i ON c (a) USING FTS WITH {\"analyzer\":\"english\",\"other\":\"x\"}", "CD02029")]
    [InlineData("SELECT * FROM c WHERE SEARCH(c,c.query)", "CD02029")]
    [InlineData("SELECT * FROM c WHERE SEARCH(c,'red',{\"out\":\"x\"})", "CD02029")]
    [InlineData("SELECT * FROM c WHERE SEARCH(c,'red',{\"index\":c.name})", "CD02029")]
    [InlineData("SELECT SEARCH_SCORE(a,b) FROM c", "CD00006")]
    [InlineData("SELECT * FROM c WHERE SEARCH(c)", "CD00006")]
    public void Parse_InvalidSearch_ShouldLocateRefusal(string text, string code)
    {
        var failure = new OqlQueryParser().Parse(text).Diagnostics.First();
        failure.Code.ShouldBe(code);
        failure.Start.ShouldNotBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [OQL] - Full-text keys share the path count limit")]
    [InlineData(32)]
    [InlineData(33)]
    public void Parse_PathCount_ShouldEnforceLimit(int count)
    {
        string paths = string.Join(",", Enumerable.Range(0, count).Select(i => "p" + i));
        var statement = new OqlQueryParser().Parse($"CREATE INDEX i ON c ({paths}) USING FTS");
        if (count == 32) { statement.Diagnostics.ShouldBeEmpty(); }
        else { statement.Diagnostics.First().Code.ShouldBe("CD00009"); }
    }

    [Fact(DisplayName = "Cohesion Test [OQL] - Rendering a query source preserves search semantics")]
    public void Render_SearchSource_ShouldRoundTrip()
    {
        const string text = "MERGE INTO c USING (SELECT SEARCH_SCORE(x) AS s, x.k AS k FROM d x " +
            "WHERE SEARCH(x.title,'\"red sky\"',{\"index\":\"words\"}) ORDER BY SEARCH_SCORE() DESC) y " +
            "ON KEY y.k WHEN MATCHED THEN DELETE";
        string rendered = Parse(text).ShouldBeOfType<OqlMergeExpression>().ToString();
        Parse(rendered).ShouldBeOfType<OqlMergeExpression>().ToString().ShouldBe(rendered);
        rendered.ShouldContain("SEARCH_SCORE");
        rendered.ShouldContain("words");
    }

    private static OqlExpression Parse(string text)
    {
        var statement = new OqlQueryParser().Parse(text).ShouldBeOfType<OqlQueryStatement>();
        statement.Diagnostics.ShouldBeEmpty(text);
        return statement.OqlExpression;
    }
}
