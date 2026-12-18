using System.Linq;
using Assimalign.Cohesion.Database.Types;
using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Documents.Language.Tests;

public sealed class OqlIndexDdlParserTests
{
    [Theory(DisplayName = "Cohesion Test [OQL] - Index creation preserves the method on text replay")]
    [InlineData("CREATE INDEX ix ON items (p)", OqlIndexMethod.BTree)]
    [InlineData("CREATE UNIQUE INDEX IF NOT EXISTS ix ON items (p)", OqlIndexMethod.BTree)]
    [InlineData("CREATE INDEX IF NOT EXISTS ix ON items (DISTINCT ARRAY x FOR x IN tags END)", OqlIndexMethod.BTree)]
    [InlineData("CREATE INDEX ix ON items (p) USING FTS", OqlIndexMethod.FullText)]
    [InlineData("CREATE VECTOR INDEX ix ON items (p VECTOR) WITH {\"dimension\":3}", OqlIndexMethod.Vector)]
    [InlineData("CREATE INDEX ix ON items (p) USING PLANAR", OqlIndexMethod.Planar)]
    [InlineData("CREATE INDEX ix ON items (p) USING GEO", OqlIndexMethod.Geo)]
    public void Parse_CreateIndex_ShouldPreserveMethod(string query, OqlIndexMethod expected)
    {
        var statement = Parse(query);
        statement.Diagnostics.ShouldBeEmpty();
        var create = statement.OqlExpression.ShouldBeOfType<OqlCreateIndexExpression>();
        create.Method.ShouldBe(expected);

        var replay = Parse(create.Text!);
        replay.Diagnostics.ShouldBeEmpty();
        replay.OqlExpression.ShouldBeOfType<OqlCreateIndexExpression>().Method.ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [OQL] - Public index creation constructors default to BTree")]
    public void CreateIndex_PublicConstructors_ShouldDefaultToBTree()
    {
        var path = Parse("CREATE INDEX ix ON items (p)").OqlExpression.ShouldBeOfType<OqlCreateIndexExpression>().Path;
        new OqlCreateIndexExpression("ix", "items", path).Method.ShouldBe(OqlIndexMethod.BTree);
        new OqlCreateIndexExpression("ix", "items", new[] { path }, true, false).Method.ShouldBe(OqlIndexMethod.BTree);
        new OqlCreateIndexExpression("ix", "items", new OqlExpression[] { path }, false, true).Method.ShouldBe(OqlIndexMethod.BTree);
    }

    [Fact]
    public void CreateIndex_ParsesNameCollectionAndNestedDocumentPath()
    {
        const string query = "CREATE INDEX ix_postal ON people (addresses[0]['postal-code']);";

        var statement = Parse(query);
        var create = statement.OqlExpression.ShouldBeOfType<OqlCreateIndexExpression>();

        statement.Diagnostics.ShouldBeEmpty();
        statement.Expression.ShouldBeSameAs(create);
        create.Text.ShouldBe(query);
        create.IndexName.ShouldBe("ix_postal");
        create.Collection.ShouldBe("people");
        create.Path.Segments.ShouldBe(new[]
        {
            new OqlPathSegment("addresses", null),
            new OqlPathSegment(null, 0),
            new OqlPathSegment("postal-code", null),
        });
        create.Location!.Start.ShouldBe(0);
        create.Location.End.ShouldBe(query.Length - 1);
        create.Path.Location!.Start.ShouldBe(34);
        create.Path.Location.End.ShouldBe(61);
    }

    [Fact]
    public void CreateIndex_AcceptsTheWhereClauseDocumentPathGrammar()
    {
        const string query = "create index \"ix city\" on \"person collection\" (\"home address\".city);";

        var create = Parse(query).OqlExpression.ShouldBeOfType<OqlCreateIndexExpression>();

        create.IndexName.ShouldBe("ix city");
        create.Collection.ShouldBe("person collection");
        create.Path.Segments.ShouldBe(new[]
        {
            new OqlPathSegment("home address", null),
            new OqlPathSegment("city", null),
        });
    }

    [Fact]
    public void DropIndex_ParsesNameAndCollection()
    {
        const string query = "DROP INDEX ix_postal ON people";

        var statement = Parse(query);
        var drop = statement.OqlExpression.ShouldBeOfType<OqlDropIndexExpression>();

        statement.Diagnostics.ShouldBeEmpty();
        drop.Text.ShouldBe(query);
        drop.IndexName.ShouldBe("ix_postal");
        drop.Collection.ShouldBe("people");
        drop.Location!.Start.ShouldBe(0);
        drop.Location.End.ShouldBe(query.Length);
    }

    [Theory]
    [InlineData("CREATE INDEX", 12)]
    [InlineData("CREATE INDEX ix people (name)", 16)]
    [InlineData("CREATE INDEX ix ON (name)", 19)]
    [InlineData("CREATE INDEX ix ON people name)", 26)]
    [InlineData("CREATE INDEX ix ON people ()", 27)]
    [InlineData("CREATE INDEX ix ON people (name", 31)]
    [InlineData("CREATE INDEX ix ON people (name + 1)", 32)]
    [InlineData("DROP INDEX", 10)]
    [InlineData("DROP INDEX ix people", 14)]
    [InlineData("DROP INDEX ix ON", 16)]
    public void MalformedIndexDdl_ReturnsStableLocatedDiagnostic(string query, int expectedStart)
    {
        var diagnostics = Parse(query).Diagnostics.ToArray();

        diagnostics.ShouldNotBeEmpty();
        var diagnostic = diagnostics.First(item => item.Code == "CD00002");
        diagnostic.Start.ShouldBe(expectedStart);
        diagnostic.End!.Value.ShouldBeInRange(expectedStart, query.Length);
        diagnostic.Line.ShouldBe(1);
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.Location.ShouldBe(DiagnosticLocation.Absolute);
    }

    [Fact]
    public void MalformedIndexDdl_OnSecondLineReportsAbsoluteLocation()
    {
        const string query = "CREATE INDEX ix\npeople (address.city)";

        var diagnostic = Parse(query).Diagnostics.First(item => item.Code == "CD00002");

        diagnostic.Start.ShouldBe(16);
        diagnostic.End.ShouldBe(22);
        diagnostic.Line.ShouldBe(2);
    }

    [Theory]
    [InlineData("CREATE TABLE people", "CREATE", 0)]
    [InlineData("ALTER INDEX ix", "ALTER", 0)]
    public void UnsupportedClause_StillReportsCohdbl001(string query, string clause, int start)
    {
        var diagnostic = Parse(query).Diagnostics.First(item => item.Code == "CK00001");

        diagnostic.Message!.ShouldContain(clause);
        diagnostic.Start.ShouldBe(start);
        diagnostic.End.ShouldBe(start + clause.Length);
    }

    private static OqlQueryStatement Parse(string query) =>
        new OqlQueryParser().Parse(query).ShouldBeOfType<OqlQueryStatement>();
}
