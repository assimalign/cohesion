using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Documents.Language.Tests;

public sealed class OqlPlanarTests
{
    [Theory(DisplayName = "Cohesion Test [OQL] - PLANAR retains one path and canonical settings after text replay")]
    [InlineData("", -180, 180, 26)]
    [InlineData(" WITH {}", -180, 180, 26)]
    [InlineData(" WITH {\"bits\":30,\"min\":-2.5,\"max\":1e2}", -2.5, 100, 30)]
    [InlineData(" WITH {\"bits\":1}", -180, 180, 1)]
    public void Parse_PlanarMethod_ShouldRetainSettings(string options, double min, double max, int bits)
    {
        var parser = new OqlQueryParser();
        var statement = parser.Parse("CREATE INDEX IF NOT EXISTS planar ON planar (planar[1].p) USING PLANAR" + options)
            .ShouldBeOfType<OqlQueryStatement>();
        statement.Diagnostics.ShouldBeEmpty();
        var create = parser.Parse(statement.OqlExpression.Text!).ShouldBeOfType<OqlQueryStatement>()
            .OqlExpression.ShouldBeOfType<OqlCreateIndexExpression>();

        create.Paths.ShouldHaveSingleItem().Segments.Count.ShouldBe(3);
        create.IfNotExists.ShouldBeTrue();
        create.PlanarMin.ShouldBe(min);
        create.PlanarMax.ShouldBe(max);
        create.PlanarBits.ShouldBe(bits);
        create.FullTextAnalyzer.ShouldBeNull();
        create.VectorDimension.ShouldBeNull();
        parser.Parse("SELECT planar.planar_distance FROM planar planar").Diagnostics.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [OQL] - PLANAR rejects invalid or repeated settings and unsupported keys")]
    [InlineData("CREATE UNIQUE INDEX i ON c(p) USING PLANAR", "CD03029")]
    [InlineData("CREATE INDEX i ON c(p,q) USING PLANAR", "CD03029")]
    [InlineData("CREATE INDEX i ON c(p INCLUDE MISSING) USING PLANAR", "CD03029")]
    [InlineData("CREATE INDEX i ON c(DISTINCT ARRAY p FOR p IN a END) USING PLANAR", "CD03029")]
    [InlineData("CREATE INDEX i ON c(p) USING PLANAR WHERE p IS VALUED", "CD03029")]
    [InlineData("CREATE INDEX i ON c(p) USING PLANAR WITH {\"min\":2,\"max\":2}", "CD02029")]
    [InlineData("CREATE INDEX i ON c(p) USING PLANAR WITH {\"min\":200}", "CD02029")]
    [InlineData("CREATE INDEX i ON c(p) USING PLANAR WITH {\"min\":-1e400}", "CD02029")]
    [InlineData("CREATE INDEX i ON c(p) USING PLANAR WITH {\"max\":1e400}", "CD02029")]
    [InlineData("CREATE INDEX i ON c(p) USING PLANAR WITH {\"bits\":0}", "CD02029")]
    [InlineData("CREATE INDEX i ON c(p) USING PLANAR WITH {\"bits\":31}", "CD02029")]
    [InlineData("CREATE INDEX i ON c(p) USING PLANAR WITH {\"bits\":2.5}", "CD02029")]
    [InlineData("CREATE INDEX i ON c(p) USING PLANAR WITH {\"bits\":2,\"bits\":3}", "CD02029")]
    [InlineData("CREATE INDEX i ON c(p) USING PLANAR WITH {\"analyzer\":\"simple\"}", "CD02029")]
    [InlineData("CREATE INDEX i ON c(p) USING FTS WITH {\"min\":1}", "CD02029")]
    [InlineData("SELECT PLANAR_WITHIN_BOX(p,[0,1]) FROM c", "CD00006")]
    public void Parse_InvalidDefinition_ShouldGiveDiagnostic(string statement, string code)
        => new OqlQueryParser().Parse(statement).Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
}
