using System.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Documents.Language.Tests;

public sealed class OqlVectorTests
{
    [Theory(DisplayName = "Cohesion Test [OQL] - Vector DDL keeps one scalar path and canonical similarity")]
    [InlineData("{\"dimension\":1}", 1, "L2_SQUARED")]
    [InlineData("{\"similarity\":\"euclidean\",\"dimension\":2000}", 2000, "L2")]
    [InlineData("{\"dimension\":64,\"similarity\":\"EUCLIDEAN_squared\"}", 64, "L2_SQUARED")]
    [InlineData("{\"dimension\":2,\"similarity\":\"Dot\"}", 2, "DOT")]
    [InlineData("{\"dimension\":2,\"similarity\":\"cosine\"}", 2, "COSINE")]
    public void Parse_VectorOptions_ShouldKeepDefinition(string options, int dimension, string metric)
    {
        string text = "CREATE VECTOR INDEX IF NOT EXISTS vector ON vector (data[1]['a.b'] VECTOR) WITH " + options;
        var statement = new OqlQueryParser().Parse(text).ShouldBeOfType<OqlQueryStatement>();
        statement.Diagnostics.ShouldBeEmpty();
        var index = statement.OqlExpression.ShouldBeOfType<OqlCreateIndexExpression>();
        index.VectorDimension.ShouldBe(dimension);
        index.VectorSimilarity.ShouldBe(metric);
        index.Paths.ShouldHaveSingleItem().Segments.Count.ShouldBe(3);
        index.IfNotExists.ShouldBeTrue();
        index.Text.ShouldBe(text);
        new OqlQueryParser().Parse("DROP VECTOR INDEX IF EXISTS vector ON vector").Diagnostics.ShouldBeEmpty();
        new OqlQueryParser().Parse("SELECT vector.ann_distance AS vector FROM vector vector").Diagnostics.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [OQL] - Vector options refuse IVF settings and malformed definitions")]
    [InlineData("{}")]
    [InlineData("{\"similarity\":\"DOT\"}")]
    [InlineData("{\"dimension\":0}")]
    [InlineData("{\"dimension\":2001}")]
    [InlineData("{\"dimension\":2.5}")]
    [InlineData("{\"dimension\":\"2\"}")]
    [InlineData("{\"dimension\":1,\"dimension\":2}")]
    [InlineData("{\"dimension\":1,\"similarity\":42}")]
    [InlineData("{\"dimension\":1,\"similarity\":\"L1\"}")]
    [InlineData("{\"dimension\":1,\"similarity\":\"DOT\",\"similarity\":\"DOT\"}")]
    [InlineData("{\"dimension\":1,\"description\":\"IVF8,SQ4\"}")]
    [InlineData("{\"dimension\":1,\"scan_nprobes\":2}")]
    [InlineData("{\"dimension\":1,\"train_list\":10}")]
    [InlineData("{\"dimension\":1,\"persist_full_vector\":true}")]
    [InlineData("{\"dimension\":1,\"defer_build\":true}")]
    [InlineData("{\"dimension\":1,\"other\":1}")]
    public void Parse_InvalidVectorOptions_ShouldRefuse(string options)
        => Refuse("CREATE VECTOR INDEX ix ON c (v VECTOR) WITH " + options, "CD02029");

    [Theory(DisplayName = "Cohesion Test [OQL] - Unsupported vector key forms and IVF arities have located diagnostics")]
    [InlineData("CREATE VECTOR INDEX ix ON c (v VECTOR)", "CD02029")]
    [InlineData("CREATE VECTOR INDEX ix ON c (v)", "CD03029")]
    [InlineData("CREATE VECTOR INDEX ix ON c (v VECTOR,w VECTOR)", "CD03029")]
    [InlineData("CREATE VECTOR INDEX ix ON c (ALL ARRAY x FOR x IN a END VECTOR)", "CD03029")]
    [InlineData("CREATE VECTOR INDEX ix ON c (DISTINCT ARRAY x FOR x IN a END VECTOR)", "CD03029")]
    [InlineData("CREATE VECTOR INDEX ix ON c (v VECTOR) INCLUDE (t)", "CD03029")]
    [InlineData("CREATE VECTOR INDEX ix ON c (v VECTOR) PARTITION BY HASH(t)", "CD03029")]
    [InlineData("CREATE VECTOR INDEX ix ON c (v VECTOR) WHERE active", "CD03029")]
    [InlineData("CREATE VECTOR INDEX ix ON c (v VECTOR) USING GSI", "CD03029")]
    [InlineData("CREATE UNIQUE VECTOR INDEX ix ON c (v VECTOR)", "CD03029")]
    [InlineData("CREATE INDEX ix ON c (t,v VECTOR)", "CD03029")]
    [InlineData("CREATE INDEX ix ON c (v VECTOR) WITH {\"dimension\":1}", "CD03029")]
    [InlineData("SELECT APPROX_VECTOR_DISTANCE(v,@q,'DOT',1) FROM c", "CD00006")]
    [InlineData("SELECT ANN_DISTANCE(v,@q,'DOT',1,true) FROM c", "CD00006")]
    [InlineData("SELECT APPROX_VECTOR_DISTANCE(v,@q,'DOT',1,true,10) FROM c", "CD00006")]
    [InlineData("SELECT KNN_DISTANCE(v,@q,'DOT',1) FROM c", "CD00006")]
    [InlineData("SELECT ISVECTOR(v) FROM c", "CD00008")]
    [InlineData("SELECT NORMALIZE_VECTOR(v) FROM c", "CD00008")]
    [InlineData("SELECT ENCODE_VECTOR(v) FROM c", "CD00008")]
    [InlineData("SELECT DECODE_VECTOR(v) FROM c", "CD00008")]
    public void Parse_UnsupportedVectorSyntax_ShouldLocateRefusal(string statement, string code) => Refuse(statement, code);

    private static void Refuse(string statement, string code)
    {
        var failure = new OqlQueryParser().Parse(statement).Diagnostics.First();
        failure.Code.ShouldBe(code);
        failure.Start.ShouldNotBeNull();
    }
}
