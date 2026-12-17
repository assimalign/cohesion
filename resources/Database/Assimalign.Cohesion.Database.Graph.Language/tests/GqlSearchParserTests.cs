using System.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Graph.Language.Tests;

public sealed class GqlSearchParserTests
{
    [Theory(DisplayName = "Cohesion Test [Graph.Language] - Render and reparse index targets and searches")]
    [InlineData("CREATE FULLTEXT INDEX FOR (n:A) ON EACH [n.title]")]
    [InlineData("CREATE FULLTEXT INDEX ix IF NOT EXISTS FOR (n:A|B) ON EACH [n.title,n.body] OPTIONS {analyzer:'english'}")]
    [InlineData("CREATE FULLTEXT INDEX IF NOT EXISTS FOR ()-[r:A|B]-() ON EACH [r.p]")]
    [InlineData("CREATE FULLTEXT INDEX \"i x\" FOR (q:\"x\"\"y\") ON EACH [q.\"p q\"] OPTIONS {analyzer:'a''b'}")]
    [InlineData("MATCH (n) SEARCH n IN (FULLTEXT INDEX ix FOR 'term') RETURN n")]
    [InlineData("MATCH (n:A|B) SEARCH n IN (FULLTEXT INDEX ix FOR $q LIMIT $k) SCORE AS s WHERE s>0 RETURN n,s ORDER BY s DESC LIMIT 1")]
    [InlineData("MATCH (a) MATCH ()-[r:T]->() SEARCH r IN (FULLTEXT INDEX ix FOR lower(a.p) LIMIT 0) RETURN r")]
    [InlineData("CREATE VECTOR INDEX FOR (n:A) ON n.v OPTIONS {dimension:1}")]
    [InlineData("CREATE VECTOR INDEX ix IF NOT EXISTS FOR ()-[r:T]-() ON r.v OPTIONS {similarity:'EUCLIDEAN', dimension:2000}")]
    [InlineData("CREATE VECTOR INDEX IF NOT EXISTS FOR (vector:dimension) ON vector.similarity OPTIONS {dimension:3,similarity:'Cosine'}")]
    [InlineData("MATCH (n) SEARCH n IN (VECTOR INDEX ix FOR [1] LIMIT 1) RETURN n")]
    [InlineData("MATCH (a) MATCH (n:A&B) SEARCH n IN (VECTOR INDEX ix FOR a.v WHERE n.k > $k LIMIT $n) SCORE AS s WHERE s>0 RETURN n,s")]
    [InlineData("MATCH ()-[r:T]->() SEARCH r IN (VECTOR INDEX ix FOR vector([1,2]) WHERE r.k=1 LIMIT 0) RETURN r")]
    [InlineData("MATCH (n) SEARCH n IN (VECTOR INDEX ix FOR $q LIMIT 10) RETURN vector.similarity.cosine(n.v,$q),VECTOR.SIMILARITY.EUCLIDEAN(n.v,$q)")]
    public void Parse_ValidForms_ShouldRenderCanonicalSyntax(string text)
    {
        var parser = new GqlQueryParser();
        var first = (GqlQueryStatement)parser.Parse(text);
        first.Diagnostics.ShouldBeEmpty();
        var canonical = first.GqlExpression.ToString();
        var second = (GqlQueryStatement)parser.Parse(canonical);
        second.Diagnostics.ShouldBeEmpty(canonical);
        second.GqlExpression.ToString().ShouldBe(canonical);
        canonical.ShouldContain(text.Contains("VECTOR INDEX") ? "VECTOR INDEX" : "FULLTEXT INDEX", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Language] - Vector property spelling and direction normalize to one command")]
    [InlineData("(n:A)", "n", "(\"n\":\"A\")")]
    [InlineData("()-[r:R]-()", "r", "()-[\"r\":\"R\"]-()")]
    [InlineData("()-[r:R]->()", "r", "()-[\"r\":\"R\"]-()")]
    [InlineData("()<-[r:R]-()", "r", "()-[\"r\":\"R\"]-()")]
    [InlineData("()<-[r:R]->()", "r", "()-[\"r\":\"R\"]-()")]
    public void Parse_VectorIndex_ShouldNormalizePropertyAndDirection(string pattern, string variable, string target)
    {
        var parser = new GqlQueryParser();
        string prefix = $"CREATE VECTOR INDEX FOR {pattern} ON ";
        var bare = Parse(prefix + $"{variable}.v OPTIONS {{dimension:2}}");
        var grouped = Parse(prefix + $"({variable}.v) OPTIONS {{dimension:2}}");
        string canonical = $"CREATE VECTOR INDEX FOR {target} ON (\"{variable}\".\"v\") OPTIONS {{dimension: 2}}";

        grouped.ShouldBe(bare);
        bare.ToString().ShouldBe(canonical);
        Parse(canonical).ShouldBe(bare);

        GqlSchemaCommand Parse(string text)
        {
            var statement = (GqlQueryStatement)parser.Parse(text);
            statement.Diagnostics.ShouldBeEmpty(text);
            return statement.GqlExpression.SchemaCommand.ShouldNotBeNull();
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Language] - Point property spelling and direction normalize to one command")]
    [InlineData("(n:A)", "n", "(\"n\":\"A\")")]
    [InlineData("()-[r:R]-()", "r", "()-[\"r\":\"R\"]-()")]
    [InlineData("()-[r:R]->()", "r", "()-[\"r\":\"R\"]-()")]
    [InlineData("()<-[r:R]-()", "r", "()-[\"r\":\"R\"]-()")]
    [InlineData("()<-[r:R]->()", "r", "()-[\"r\":\"R\"]-()")]
    public void Parse_PointIndex_ShouldNormalizePropertyAndDirection(string pattern, string variable, string target)
    {
        var parser = new GqlQueryParser();
        string prefix = $"CREATE POINT INDEX FOR {pattern} ON ";
        var bare = Parse(prefix + $"{variable}.v");
        var grouped = Parse(prefix + $"({variable}.v)");
        string canonical = $"CREATE POINT INDEX FOR {target} ON (\"{variable}\".\"v\")";

        grouped.ShouldBe(bare);
        bare.ToString().ShouldBe(canonical);
        Parse(canonical).ShouldBe(bare);

        GqlSchemaCommand Parse(string text)
        {
            var statement = (GqlQueryStatement)parser.Parse(text);
            statement.Diagnostics.ShouldBeEmpty(text);
            return statement.GqlExpression.SchemaCommand.ShouldNotBeNull();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Language] - Point coordinates and dotted calls round trip")]
    public void Parse_PointCallsAndExtent_ShouldPreserveMemberAccess()
    {
        var parser = new GqlQueryParser();
        string Render(string text)
        {
            var statement = (GqlQueryStatement)parser.Parse(text);
            statement.Diagnostics.ShouldBeEmpty(text);
            return statement.GqlExpression.ToString();
        }

        string ddl = Render("create point index ix if not exists for (n:A) on n.p options {cartesianMax:[1,2],cartesianMin:[-2.5,+0]}");
        ddl.ShouldEndWith("OPTIONS {cartesianMin: [-2.5, 0], cartesianMax: [1, 2]}", Case.Sensitive);
        Render(ddl).ShouldBe(ddl);
        Render("CREATE POINT INDEX IF NOT EXISTS FOR (n:A) ON n.p OPTIONS {}")
            .ShouldBe(Render("CREATE POINT INDEX IF NOT EXISTS FOR (n:A) ON (n.p)"));
        string extent = Render("CREATE POINT INDEX FOR ()-[r:T]->() ON r.p OPTIONS {cartesianMin:[-1e-90,-2E+99],cartesianMax:[3.5,4]}");
        Render(extent).ShouldBe(extent);
        string query = Render("LET p=point({x:1,y:2}) MATCH (point:A) RETURN p.x, point.distance, point.withinBBox, point.position.latitude, POINT.DISTANCE(p,p) AS d, point.withinBBox(p,p,p) AS b");
        query.ShouldContain("point.distance(", Case.Sensitive);
        query.ShouldContain("point.withinBBox(", Case.Sensitive);
        Render(query).ShouldBe(query);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Language] - Search words remain ordinary identifiers")]
    [InlineData("point")] [InlineData("distance")] [InlineData("withinBBox")]
    [InlineData("cartesianMin")] [InlineData("cartesianMax")]
    [InlineData("search")] [InlineData("score")] [InlineData("fulltext")] [InlineData("each")]
    [InlineData("options")] [InlineData("analyzer")] [InlineData("vector")]
    [InlineData("dimension")] [InlineData("similarity")] [InlineData("cosine")] [InlineData("euclidean")]
    public void Parse_ContextualWord_ShouldAcceptBindingsAndFields(string word)
    {
        new GqlQueryParser().Parse($"MATCH ({word}:{word}) RETURN {word}.{word} AS {word}").Diagnostics.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Language] - Refuse malformed and unavailable search syntax")]
    [InlineData("CREATE POINT INDEX FOR (n:A|B) ON n.p", "CK00001")]
    [InlineData("CREATE POINT INDEX FOR (n:A&B) ON n.p", "CK00001")]
    [InlineData("CREATE POINT INDEX FOR ()-[r:R|T]-() ON r.p", "CK00001")]
    [InlineData("CREATE POINT INDEX FOR (n) ON n.p", "CG00002")]
    [InlineData("CREATE POINT INDEX FOR (n:A) ON (p)", "CG00002")]
    [InlineData("CREATE POINT INDEX FOR (n:A) ON (m.x)", "CG01022")]
    [InlineData("CREATE POINT INDEX FOR (n:A) ON (n.x,n.y)", "CK00001")]
    [InlineData("CREATE POINT INDEX FOR (n:A) ON n.x,n.y", "CK00001")]
    [InlineData("CREATE POINT INDEX FOR (n:A) ON (n.x),(n.y)", "CK00001")]
    [InlineData("CREATE POINT INDEX FOR (n:A) ON n.x OPTIONS $options", "CK00001")]
    [InlineData("CREATE POINT INDEX FOR (n:A) ON n.x OPTIONS {`spatial.cartesian.min`:[0,0]}", "CK00001")]
    [InlineData("CREATE POINT INDEX FOR (n:A) ON n.x OPTIONS {geographicMin:[0,0]}", "CK00001")]
    [InlineData("CREATE POINT INDEX FOR (n:A) ON n.x OPTIONS {cartesianMin:[0,0],cartesianMax:[1,2],}", "CG00002")]
    [InlineData("CREATE POINT INDEX FOR (n:A) ON n.x OPTIONS {cartesianMin:[$x,0],cartesianMax:[1,1]}", "CG00002")]
    [InlineData("CREATE POINT INDEX FOR (n:A) ON n.x OPTIONS {indexConfig:{`spatial.cartesian.min`:[0,0]}}", "CK00001")]
    [InlineData("CREATE POINT INDEX FOR (n:A) ON n.x OPTIONS {spatial.cartesian.max:[1,2]}", "CK00001")]
    [InlineData("CREATE POINT INDEX FOR (n:A) ON n.x OPTIONS {indexProvider:'point-1.0'}", "CK00001")]
    [InlineData("CREATE POINT INDEX FOR (n:A) ON n.x OPTIONS {cartesianMin:[1,2]}", "CG00002")]
    [InlineData("CREATE POINT INDEX FOR (n:A) ON n.x OPTIONS {cartesianMax:[1,2]}", "CG00002")]
    [InlineData("CREATE POINT INDEX FOR (n:A) ON n.x OPTIONS {cartesianMin:[0,1],cartesianMax:[1,1]}", "CG00002")]
    [InlineData("CREATE POINT INDEX FOR (n:A) ON n.x OPTIONS {cartesianMin:[2,0],cartesianMax:[1,1]}", "CG00002")]
    [InlineData("CREATE POINT INDEX FOR (n:A) ON n.x OPTIONS {cartesianMin:[-1e999,0],cartesianMax:[1,1]}", "CG00002")]
    [InlineData("CREATE POINT INDEX FOR (n:A) ON n.x OPTIONS {cartesianMin:[0,0],cartesianMax:[1,1,1]}", "CG00002")]
    [InlineData("CREATE POINT INDEX FOR (n:A) ON n.x OPTIONS {cartesianMin:[0],cartesianMax:[1,1]}", "CG00002")]
    [InlineData("CREATE POINT INDEX FOR (n:A) ON n.x OPTIONS {cartesianMin:[0,0],cartesianMin:[1,1]}", "CG00002")]
    [InlineData("CREATE POINT INDEX FOR (n:A) ON n.x OPTIONS {cartesianMin:['x',0],cartesianMax:[1,1]}", "CG00002")]
    [InlineData("RETURN point.distance(1)", "CG00002")]
    [InlineData("RETURN point.distance(1,2,3)", "CG00002")]
    [InlineData("RETURN point.withinBBox(1,2)", "CG00002")]
    [InlineData("RETURN point.withinBBox(1,2,3,4)", "CG00002")]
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
    [InlineData("MATCH (n) SEARCH n IN (VECTOR INDEX ix FOR [1]) RETURN n", "CG00002")]
    [InlineData("MATCH (n) SEARCH n IN (VECTOR INDEX ix FOR [1] LIMIT -1) RETURN n", "CG00002")]
    [InlineData("MATCH (n) SEARCH n IN (VECTOR INDEX ix FOR [1] LIMIT 1.2) RETURN n", "CG00002")]
    [InlineData("MATCH (n) SEARCH n IN (VECTOR INDEX $ix FOR [1] LIMIT 1) RETURN n", "CK00001")]
    [InlineData("OPTIONAL MATCH (n) SEARCH n IN (VECTOR INDEX ix FOR [1] LIMIT 1) RETURN n", "CK00001")]
    [InlineData("MATCH (n) SEARCH n IN (VECTOR INDEX ix FOR [1] SKIP 1 LIMIT 1) RETURN n", "CK00001")]
    [InlineData("MATCH (n) SEARCH n IN (FULLTEXT INDEX ix FOR 'term' WHERE n.a LIMIT 1) RETURN n", "CK00001")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A) ON n.v", "CG00002")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A) ON n.v OPTIONS {}", "CG00002")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A) ON n.v OPTIONS {dimension:0}", "CG00002")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A) ON n.v OPTIONS {dimension:2001}", "CG00002")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A) ON n.v OPTIONS {dimension:2.0}", "CG00002")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A) ON n.v OPTIONS {dimension:2,dimension:2}", "CG00002")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A) ON n.v OPTIONS {dimension:2,similarity:'dot'}", "CG00002")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A) ON n.v OPTIONS {similarity:'cosine'}", "CG00002")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A) ON n.v OPTIONS {dimension:2,similarity:'cosine',similarity:'cosine'}", "CG00002")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A) ON n.v OPTIONS {indexConfig:{}}", "CK00001")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A) ON n.v OPTIONS {indexConfig:{`vector.dimensions`:2,`vector.similarity_function`:'cosine'}}", "CK00001")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A) ON n.v OPTIONS {dimension:2, `vector.quantization.type`:'none'}", "CK00001")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A) ON n.v OPTIONS {dimension:2, `vector.default_search_expansion_factor`:2}", "CK00001")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A) ON n.v OPTIONS {dimension:$d}", "CG00002")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A) ON n.v OPTIONS {dimension:2,similarity:cosine}", "CG00002")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A) ON n.v OPTIONS {dimension:-1}", "CG00002")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A) ON n.v OPTIONS {dimension:2,}", "CG00002")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A) ON (n.v,n.w) OPTIONS {dimension:2}", "CK00001")]
    [InlineData("CREATE VECTOR INDEX ix FOR ()-[r:T]->() ON (r.v,r.w) OPTIONS {dimension:2}", "CK00001")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A) ON (n.v OPTIONS {dimension:2}", "CG00002")]
    [InlineData("CREATE VECTOR INDEX ix FOR ()-[r:T|U]-() ON r.v OPTIONS {dimension:2}", "CK00001")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n) ON n.v OPTIONS {dimension:2}", "CG00002")]
    [InlineData("MATCH (n),(m) SEARCH n IN (VECTOR INDEX ix FOR [1] LIMIT 1) RETURN n", "CK00001")]
    [InlineData("MATCH (n) SEARCH x IN (VECTOR INDEX ix FOR [1] LIMIT 1) RETURN n", "CK00001")]
    [InlineData("MATCH (n) SEARCH n IN (VECTOR INDEX ix FOR [1] WHERE n.k=2) RETURN n", "CG00002")]
    [InlineData("MATCH (n) SEARCH n IN (VECTOR INDEX ix FOR [1] LIMIT 1) SCORE s RETURN n", "CG00002")]
    [InlineData("CALL db.index.vector.queryRelationships('ix',1,[1])", "CK00001")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A) ON n.v OPTIONS {dimension:2,quantization:true}", "CK00001")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A) ON n.v OPTIONS {dimension:2,searchExpansion:10}", "CK00001")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A) ON n.v WITH [n.k] OPTIONS {dimension:2}", "CK00001")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A|B) ON n.v OPTIONS {dimension:2}", "CK00001")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A&B) ON n.v OPTIONS {dimension:2}", "CK00001")]
    [InlineData("CREATE VECTOR INDEX `ix` FOR (n:A) ON n.v OPTIONS {dimension:2}", "CG00002")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A) ON n.v,n.w OPTIONS {dimension:2}", "CK00001")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:A) ON x.v OPTIONS {dimension:2}", "CG01022")]
    [InlineData("RETURN vector.similarity.cosine([1])", "CG00002")]
    [InlineData("RETURN vector.similarity.euclidean()", "CG00002")]
    [InlineData("CALL db.index.vector.queryNodes('ix',1,[1])", "CK00001")]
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
