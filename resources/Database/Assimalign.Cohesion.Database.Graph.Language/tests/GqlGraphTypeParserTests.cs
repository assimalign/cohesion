using System;
using System.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Graph.Language.Tests;

public sealed class GqlGraphTypeParserTests
{
    [Theory(DisplayName = "Cohesion Test [Graph.Language] - Graph type DDL: canonical forms reparse every type shape")]
    [InlineData("SET {}")]
    [InlineData("ADD {}")]
    [InlineData("ALTER {}")]
    [InlineData("DROP {}")]
    [InlineData("SET {(:A =>), (:B => :Z & Y {p :: INT NOT NULL, q BOOL, r TYPED FLOAT})}")]
    [InlineData("ADD {(a:A IMPLIES :I), (b:B =>), (a)-[e:R IMPLIES {p :: STRING}]->(b)}")]
    [InlineData("ALTER {(:A)-[:R => {p :: DECIMAL NOT NULL}]->(:B)}")]
    [InlineData("DROP {(a:A =>), ()-[r:R =>]->()}")]
    [InlineData("SET {(:\"a\"\"b\" => :\"Odd name\" {\"p\"\"q\" :: STRING NOT NULL}), (:\"a\"\"b\")-[:\"Edge name\" =>]->(:\"a\"\"b\")}")]
    public void Parse_GraphType_ShouldRoundTripCanonicalForm(string body)
    {
        // Arrange
        var parser = new GqlQueryParser();
        // Act
        var first = (GqlQueryStatement)parser.Parse("ALTER CURRENT GRAPH TYPE " + body);
        string canonical = first.GqlExpression.ToString();
        var second = (GqlQueryStatement)parser.Parse(canonical);
        // Assert
        first.Diagnostics.ShouldBeEmpty();
        second.Diagnostics.ShouldBeEmpty();
        second.GqlExpression.ToString().ShouldBe(canonical);
        second.GqlExpression.SchemaCommand!.GraphType!.Nodes.Select(node => node.Label)
            .ShouldBe(first.GqlExpression.SchemaCommand!.GraphType!.Nodes.Select(node => node.Label).Order(StringComparer.Ordinal));
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Language] - Graph type modes: standalone and suffix forms render and reparse")]
    [InlineData("closed", "CLOSED")]
    [InlineData("open", "OPEN")]
    [InlineData("set {} closed", "SET {} CLOSED")]
    [InlineData("set {} open", "SET {} OPEN")]
    [InlineData("add {} closed", "ADD {} CLOSED")]
    [InlineData("add {} open", "ADD {} OPEN")]
    [InlineData("alter {} closed", "ALTER {} CLOSED")]
    [InlineData("alter {} open", "ALTER {} OPEN")]
    [InlineData("drop {} closed", "DROP {} CLOSED")]
    [InlineData("drop {} open", "DROP {} OPEN")]
    public void Parse_ModeClause_ShouldRoundTrip(string source, string expected)
    {
        // Arrange
        const string prefix = "ALTER CURRENT GRAPH TYPE ";
        var parser = new GqlQueryParser();

        // Act
        var first = (GqlQueryStatement)parser.Parse(prefix + source);
        string rendered = first.GqlExpression.ToString();
        var second = (GqlQueryStatement)parser.Parse(rendered);

        // Assert
        first.Diagnostics.ShouldBeEmpty();
        rendered.ShouldBe(prefix + expected);
        second.Diagnostics.ShouldBeEmpty();
        second.GqlExpression.ToString().ShouldBe(rendered);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Language] - Graph type modes: OPEN and CLOSED remain identifiers")]
    [InlineData("MATCH (open:OPEN)-[closed:CLOSED]->(target) RETURN open.closed AS OPEN, closed.open AS CLOSED")]
    [InlineData("ALTER CURRENT GRAPH TYPE SET {(OPEN:CLOSED => :OPEN {CLOSED :: STRING}), (CLOSED:N =>), (OPEN)-[:OPEN => {OPEN :: INT}]->(CLOSED)} CLOSED")]
    [InlineData("ALTER CURRENT GRAPH TYPE SET {(CLOSED:OPEN => :CLOSED {OPEN :: STRING}), (OPEN:N =>), (CLOSED)-[:CLOSED => {CLOSED :: INT}]->(OPEN)} OPEN")]
    [InlineData("CREATE INDEX OPEN FOR (CLOSED:OPEN) ON (CLOSED.CLOSED)")]
    [InlineData("CREATE CONSTRAINT CLOSED FOR (OPEN:CLOSED) REQUIRE OPEN.OPEN IS NOT NULL")]
    public void Parse_ModeWordsInNames_ShouldPreserveIdentifiers(string text)
    {
        // Arrange
        var parser = new GqlQueryParser();

        // Act
        var result = (GqlQueryStatement)parser.Parse(text);

        // Assert
        result.Diagnostics.ShouldBeEmpty();
        parser.Parse(result.GqlExpression.ToString()).Diagnostics.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Language] - Graph type DDL: unsupported positions and constraints report one CK00001")]
    [InlineData("ALTER CURRENT GRAPH TYPE CLOSED SET {}")]
    [InlineData("ALTER CURRENT GRAPH TYPE SET OPEN {}")]
    [InlineData("ALTER CURRENT GRAPH TYPE OPEN ADD {}")]
    [InlineData("ALTER CURRENT GRAPH TYPE SET {(:A => {p :: STRING IS UNIQUE})}")]
    [InlineData("ALTER CURRENT GRAPH TYPE ADD {(:A => {p :: INT IS NODE KEY})}")]
    [InlineData("ALTER CURRENT GRAPH TYPE ALTER {CONSTRAINT c FOR (n:A) REQUIRE n.p IS NOT NULL}")]
    [InlineData("ALTER CURRENT GRAPH TYPE DROP {CONSTRAINT c}")]
    [InlineData("ALTER CURRENT GRAPH TYPE SET {()-[:R =>]->()}")]
    [InlineData("ALTER GRAPH g")]
    [InlineData("CREATE GRAPH g TYPED shape")]
    [InlineData("RETURN 1 ALTER CURRENT GRAPH TYPE SET {}")]
    public void Parse_UnsupportedGraphType_ShouldRefuseOnce(string text)
    {
        // Arrange / Act
        var statement = new GqlQueryParser().Parse(text);
        // Assert
        statement.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK00001");
        if (text == "ALTER GRAPH g")
        { statement.Diagnostics.ShouldHaveSingleItem().Message.ShouldNotBeNull().ShouldContain("The ALTER clause", Case.Sensitive); }
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Language] - Graph type DDL: malformed and nested bodies refuse with a code")]
    [InlineData("OPEN CLOSED", "CG00002")]
    [InlineData("SET {} CLOSED OPEN", "CG00002")]
    [InlineData("SET {(:N)}", "CG00002")]
    [InlineData("SET {(:N =>),(:N =>)}", "CG03011")]
    [InlineData("SET {(:N => {p :: STRING,p :: INT})}", "CG03011")]
    [InlineData("SET {(:N => :N)}", "CG03011")]
    [InlineData("SET {(a)-[:R =>]->(:B)}", "CG03011")]
    [InlineData("SET {(:N => {p :: STRING NOT})}", "CG00002")]
    [InlineData("SET {(:N =>),}", "CG00002")]
    public void Parse_InvalidGraphType_ShouldRefuseWithCode(string body, string code)
    {
        // Arrange / Act
        var statement = new GqlQueryParser().Parse("ALTER CURRENT GRAPH TYPE " + body);
        // Assert
        statement.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Language] - Graph type DDL: malformed nested-looking bodies refuse")]
    public void Parse_NestedLookingBody_ShouldRefuseMalformedInput()
    {
        // Arrange / Act
        var statement = new GqlQueryParser().Parse("ALTER CURRENT GRAPH TYPE SET {" + new string('(', 20000) + "}");
        // Assert
        statement.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG00002");
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Language] - Graph type SHOW: canonical rendering is independent of source text")]
    public void Parse_ShowCurrentGraphType_ShouldRenderCanonicalForm()
    {
        // Arrange / Act
        var statement = (GqlQueryStatement)new GqlQueryParser().Parse("show current graph type;");
        // Assert
        statement.Diagnostics.ShouldBeEmpty();
        statement.GqlExpression.CatalogSurface.ShouldBe(GqlCatalogSurface.CurrentGraphType);
        statement.GqlExpression.ToString().ShouldBe("SHOW CURRENT GRAPH TYPE");
    }
}
