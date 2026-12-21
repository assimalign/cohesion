using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

public sealed class SqlSpatialIndexParserTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Spatial declarations round trip contextual names and explicit bounds")]
    [InlineData("CREATE INDEX spatial ON xmin(ymin)", SqlIndexMethod.BTree, false)]
    [InlineData("CREATE INDEX xmax ON ymax USING SPATIAL(spatial)", SqlIndexMethod.Spatial, false)]
    [InlineData("CREATE INDEX IF NOT EXISTS spatial ON xmin USING spatial(ymin) WITH (xmax=+2.25,ymin=-1e-7,XMIN=-3,ymax=5)", SqlIndexMethod.Spatial, true)]
    public void Parse_SpatialIndex_ShouldPreserveMethodAndExtent(string text, SqlIndexMethod method, bool bounded)
    {
        var index = Parse(text);
        var copy = Parse(SqlExpressionRenderer.Render(index));

        copy.Method.ShouldBe(method);
        copy.FullTextConfig.ShouldBeNull();
        copy.IfNotExists.ShouldBe(index.IfNotExists);
        copy.Columns.ShouldBe(index.Columns);
        copy.SpatialExtent.ShouldBe(index.SpatialExtent);
        copy.SpatialExtent.ShouldBe(bounded ? new SqlSpatialExtent(-3, -1e-7, 2.25, 5) : null);

        static SqlCreateIndexExpression Parse(string sql)
        {
            var statement = new SqlQueryParser().Parse(sql).ShouldBeOfType<SqlQueryStatement>();
            statement.Diagnostics.ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error);
            return statement.SqlExpression.ShouldBeOfType<SqlCreateIndexExpression>();
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Spatial key and option refusals use the syntax diagnostic")]
    [InlineData("CREATE UNIQUE INDEX i ON t USING SPATIAL(g)")]
    [InlineData("CREATE INDEX i ON t USING GIST(g)")]
    [InlineData("CREATE INDEX i ON t USING SPATIAL(g,h)")]
    [InlineData("CREATE INDEX i ON t USING SPATIAL(ST_Point(g,h))")]
    [InlineData("CREATE INDEX i ON t USING SPATIAL(g ASC)")]
    [InlineData("CREATE INDEX i ON t USING SPATIAL(g DESC)")]
    [InlineData("CREATE INDEX i ON t USING SPATIAL(g NULLS FIRST)")]
    [InlineData("CREATE INDEX i ON t USING SPATIAL(g) INCLUDE (h)")]
    [InlineData("CREATE INDEX i ON t USING SPATIAL(g) WHERE g IS NOT NULL")]
    [InlineData("CREATE INDEX i ON t USING SPATIAL(g) WITH ()")]
    [InlineData("CREATE INDEX i ON t USING SPATIAL(g) WITH (xmin=0)")]
    [InlineData("CREATE INDEX i ON t USING SPATIAL(g) WITH (xmin=0,ymin=0,xmax=2,ymax=2,zmin=0)")]
    [InlineData("CREATE INDEX i ON t USING SPATIAL(g) WITH (xmin=0,ymin=0,xmax=2,ymax=2,XMIN=1)")]
    [InlineData("CREATE INDEX i ON t USING SPATIAL(g) WITH (xmin=@n,ymin=0,xmax=2,ymax=2)")]
    [InlineData("CREATE INDEX i ON t USING SPATIAL(g) WITH (xmin=0,ymin='0',xmax=2,ymax=2)")]
    [InlineData("CREATE INDEX i ON t USING SPATIAL(g) WITH (xmin=0,ymin=0,xmax=1+1,ymax=2)")]
    [InlineData("CREATE INDEX i ON t USING SPATIAL(g) WITH (xmin=0,ymin=0,xmax=1e999,ymax=2)")]
    [InlineData("CREATE INDEX i ON t USING SPATIAL(g) WITH (xmin=2,ymin=0,xmax=2,ymax=2)")]
    [InlineData("CREATE INDEX i ON t USING SPATIAL(g) WITH (xmin=0,ymin=3,xmax=2,ymax=2)")]
    public void Parse_InvalidSpatialIndex_ShouldRefuse(string sql)
    {
        var result = new SqlQueryParser().Parse(sql);
        result.Diagnostics.ShouldContain(d => d.Code == "CS00003");
        if (sql.Contains("GIST")) { result.Diagnostics.ShouldContain(d => d.Message != null && d.Message.Contains("USING SPATIAL")); }
    }
}
