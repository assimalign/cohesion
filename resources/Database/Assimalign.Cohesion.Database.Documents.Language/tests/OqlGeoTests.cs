using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Documents.Language.Tests;

public sealed class OqlGeoTests
{
    [Fact(DisplayName = "Cohesion Test [OQL] - GEO is a contextual method on one path")]
    public void Parse_GeoIndex_ShouldRetainMethodWithoutOptions()
    {
        var parser = new OqlQueryParser();
        var statement = parser.Parse("CREATE INDEX IF NOT EXISTS geo ON geo (geo[1].p) USING Geo")
            .ShouldBeOfType<OqlQueryStatement>();

        statement.Diagnostics.ShouldBeEmpty();
        var create = parser.Parse(statement.OqlExpression.Text!).ShouldBeOfType<OqlQueryStatement>()
            .OqlExpression.ShouldBeOfType<OqlCreateIndexExpression>();
        create.Paths.ShouldHaveSingleItem().Segments.Count.ShouldBe(3);
        create.Method.ShouldBe(OqlIndexMethod.Geo);
        create.IfNotExists.ShouldBeTrue();
        create.PlanarBits.ShouldBeNull();
        create.PlanarMin.ShouldBeNull();
        create.PlanarMax.ShouldBeNull();
        create.FullTextAnalyzer.ShouldBeNull();
        create.VectorDimension.ShouldBeNull();
        parser.Parse("SELECT geo.geo_distance, geo_within, geo_intersects, geo_within_distance FROM geo geo").Diagnostics.ShouldBeEmpty();
        parser.Parse("DROP INDEX geo ON geo").Diagnostics.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [OQL] - GEO rejects unsupported clauses, options and arities")]
    [InlineData("CREATE UNIQUE INDEX i ON c(p) USING GEO", "CD03029")]
    [InlineData("CREATE INDEX i ON c(p,q) USING GEO", "CD03029")]
    [InlineData("CREATE INDEX i ON c(p,p) USING GEO", "CD03029")]
    [InlineData("CREATE INDEX i ON c(ALL ARRAY p FOR p IN a END) USING GEO", "CD03029")]
    [InlineData("CREATE INDEX i ON c(p INCLUDE MISSING) USING GEO", "CD03029")]
    [InlineData("CREATE INDEX i ON c(DISTINCT ARRAY p FOR p IN a END) USING GEO", "CD03029")]
    [InlineData("CREATE INDEX i ON c(p) USING GEO WHERE p IS VALUED", "CD03029")]
    [InlineData("CREATE INDEX i ON c(p) USING GEO WITH {}", "CD03029")]
    [InlineData("CREATE INDEX i ON c(p) USING GEO WITH {bits:12}", "CD03029")]
    [InlineData("SELECT GEO_WITHIN_DISTANCE(p,@q) FROM c", "CD00006")]
    [InlineData("SELECT GEO_DISTANCE(p,@q,0) FROM c", "CD00006")]
    public void Parse_BadGeoStatement_ShouldReportDiagnostic(string statement, string code)
        => new OqlQueryParser().Parse(statement).Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
}
