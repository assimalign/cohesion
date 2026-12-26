using System.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Graph.Language.Tests;

/// <summary>
/// Edge type endpoints: any node, a variable, a label and a label with the implication marker.
/// </summary>
public sealed class GqlGraphTypeEndpointTests
{
    [Theory(DisplayName = "Cohesion Test [Graph.Language] - Edge endpoints: each form records its label and kind and renders canonically (#1878)")]
    [InlineData("()-[:R =>]->()", "", GqlGraphEndpointKind.Any, "", GqlGraphEndpointKind.Any, "()-[:\"R\" =>]->()")]
    [InlineData("(:L)-[:R =>]->(:M)", "L", GqlGraphEndpointKind.Label, "M", GqlGraphEndpointKind.Label, "(:\"L\")-[:\"R\" =>]->(:\"M\")")]
    [InlineData("(:A =>)-[:R =>]->(:A IMPLIES)", "A", GqlGraphEndpointKind.NodeType, "A", GqlGraphEndpointKind.NodeType, "(:\"A\" =>)-[:\"R\" =>]->(:\"A\" =>)")]
    [InlineData("(a)-[:R =>]->()", "A", GqlGraphEndpointKind.NodeType, "", GqlGraphEndpointKind.Any, "(:\"A\" =>)-[:\"R\" =>]->()")]
    [InlineData("()-[:R =>]->(x:L)", "", GqlGraphEndpointKind.Any, "L", GqlGraphEndpointKind.Label, "()-[:\"R\" =>]->(:\"L\")")]
    [InlineData("(x:L =>)-[:R =>]->(a)", "L", GqlGraphEndpointKind.NodeType, "A", GqlGraphEndpointKind.NodeType, "(:\"L\" =>)-[:\"R\" =>]->(:\"A\" =>)")]
    public void Parse_EndpointForm_ShouldRecordKindAndRender(string edge, string source, GqlGraphEndpointKind sourceKind,
        string target, GqlGraphEndpointKind targetKind, string rendered)
    {
        // Arrange
        var parser = new GqlQueryParser();

        // Act
        var first = (GqlQueryStatement)parser.Parse("ALTER CURRENT GRAPH TYPE SET {(a:A =>), " + edge + "}");
        string canonical = first.GqlExpression.ToString();
        var second = (GqlQueryStatement)parser.Parse(canonical);

        // Assert
        first.Diagnostics.ShouldBeEmpty();
        var declared = first.GqlExpression.SchemaCommand!.GraphType!.Edges.ShouldHaveSingleItem();
        (declared.Source, declared.SourceKind, declared.Target, declared.TargetKind).ShouldBe((source, sourceKind, target, targetKind));
        canonical.ShouldBe("ALTER CURRENT GRAPH TYPE SET {(:\"A\" =>), " + rendered + "}");
        second.Diagnostics.ShouldBeEmpty();
        var reparsed = second.GqlExpression.SchemaCommand!.GraphType!.Edges.ShouldHaveSingleItem();
        (reparsed.Source, reparsed.SourceKind, reparsed.Target, reparsed.TargetKind).ShouldBe((source, sourceKind, target, targetKind));
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Language] - Edge endpoints: every operation accepts the forms except DROP (#1878)")]
    [InlineData("ADD", false)]
    [InlineData("ALTER", false)]
    [InlineData("DROP", true)]
    public void Parse_EndpointFormsByOperation_ShouldAcceptOutsideDrop(string operation, bool refused)
    {
        // Arrange / Act
        var result = new GqlQueryParser().Parse("ALTER CURRENT GRAPH TYPE " + operation + " {(:A)-[:R =>]->(:B =>)}");

        // Assert
        if (refused) { result.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK00001"); }
        else { result.Diagnostics.ShouldBeEmpty(); }
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Language] - Edge endpoints: a constructed edge defaults to any node or a label (#1878)")]
    public void Construct_EdgeType_ShouldDefaultKindsFromLabels()
    {
        // Arrange / Act
        var edge = new GqlGraphEdgeType("R", "", "L", []);
        var nodeType = edge with { Target = "N", TargetKind = GqlGraphEndpointKind.NodeType };
        var command = new GqlGraphTypeCommand { Operation = GqlGraphTypeOperation.Add, Edges = [edge, nodeType with { Type = "S" }] };

        // Assert
        (edge.SourceKind, edge.TargetKind).ShouldBe((GqlGraphEndpointKind.Any, GqlGraphEndpointKind.Label));
        command.ToString().ShouldBe("ALTER CURRENT GRAPH TYPE ADD {()-[:\"R\" =>]->(:\"L\"), ()-[:\"S\" =>]->(:\"N\" =>)}");
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Language] - Edge endpoints: a self loop and an edge with only any-node endpoints parse (#1878)")]
    public void Parse_SelfLoopAndAnyNodeEdge_ShouldParse()
    {
        // Arrange / Act
        var result = (GqlQueryStatement)new GqlQueryParser().Parse(
            "ALTER CURRENT GRAPH TYPE SET {(p:P =>), (p)-[:KNOWS =>]->(p), ()-[:LINK =>]->()} CLOSED");

        // Assert
        result.Diagnostics.ShouldBeEmpty();
        var command = result.GqlExpression.SchemaCommand!.GraphType!;
        command.IsClosed.ShouldBe(true);
        command.Edges.Select(edge => (edge.Type, edge.Source, edge.Target)).ShouldBe([("KNOWS", "P", "P"), ("LINK", "", "")]);
        command.Edges.Single(edge => edge.Type == "LINK").Properties.ShouldBeEmpty();
    }
}
