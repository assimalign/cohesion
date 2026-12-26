using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Language.Tests;

public sealed class GqlUpdateParserTests
{
    [Theory(DisplayName = "Cohesion Test [GQL] - SET/REMOVE: supported items retain their AST (#1149)")]
    [InlineData("SET a.age = 5", "property")]
    [InlineData("SET a.age = $age", "property")]
    [InlineData("SET a.x = b.y", "property")]
    [InlineData("SET a.flag = b IS LABELED Graph", "property")]
    [InlineData("SET a.flag = b IS NOT LABELED Schema", "property")]
    [InlineData("SET a.age = a.age + 1", "property")]
    [InlineData("SET a = {name:'A'}", "replace")]
    [InlineData("SET a += {age:1}", "merge")]
    [InlineData("SET a:Admin", "labels")]
    [InlineData("SET a IS Admin", "labels")]
    [InlineData("SET a IS Graph", "labels")]
    [InlineData("SET a:A:B", "labels")]
    [InlineData("SET a.x = 1, a:Admin", "property")]
    [InlineData("REMOVE a.age", "removeProperty")]
    [InlineData("REMOVE a:Admin", "removeLabels")]
    [InlineData("REMOVE a IS Schema", "removeLabels")]
    public void Parse_UpdateItems_ShouldRetainShape(string item, string shape)
    {
        // Arrange / Act
        var query = (GqlQueryStatement)new GqlQueryParser().Parse($"MATCH (a), (b) {item} RETURN a.age");

        // Assert
        query.Diagnostics.ShouldBeEmpty();
        object actual = shape.StartsWith("remove", System.StringComparison.Ordinal)
            ? query.GqlExpression.RemoveItems[0] : query.GqlExpression.SetItems[0];
        switch (shape)
        {
            case "property": actual.ShouldBeOfType<GqlSetPropertyItem>().Variable.ShouldBe("a"); break;
            case "replace": actual.ShouldBeOfType<GqlSetPropertiesItem>().Merge.ShouldBeFalse(); break;
            case "merge": actual.ShouldBeOfType<GqlSetPropertiesItem>().Merge.ShouldBeTrue(); break;
            case "labels": actual.ShouldBeOfType<GqlSetLabelsItem>().Labels.ShouldNotBeEmpty(); break;
            case "removeProperty": actual.ShouldBeOfType<GqlRemovePropertyItem>().Property.ShouldBe("age"); break;
            case "removeLabels": actual.ShouldBeOfType<GqlRemoveLabelsItem>().Labels.ShouldNotBeEmpty(); break;
        }
    }

    [Theory(DisplayName = "Cohesion Test [GQL] - SET/REMOVE/DELETE/MERGE: the text of a query names every change")]
    [InlineData("MATCH (a), (b) SET a.age = b.age + 1, a IS Old RETURN a.age",
        """MATCH ("a"), ("b") SET "a"."age" = ("b"."age" + 1), "a":"Old" RETURN a.age""")]
    [InlineData("MATCH (a) SET a = {name: 'O''Neil', age: $age} SET a += {}", """MATCH ("a") SET "a" = {"name": 'O''Neil', "age": $age} SET "a" += {}""")]
    [InlineData("MATCH (a) SET a:A:B REMOVE a.age, a:C:D", """MATCH ("a") SET "a":"A":"B" REMOVE "a"."age", "a":"C":"D" """)]
    [InlineData("MATCH (a)-[r]->(b) DELETE r, a DETACH DELETE b", """MATCH ("a")-["r"]->("b") DELETE "r", "a" DETACH DELETE "b" """)]
    [InlineData("MERGE (a:N {k: 1}) ON CREATE SET a.x = 1 ON MATCH SET a.x = NULL, a:Old RETURN a.x",
        """MERGE ("a":N {"k": 1}) ON CREATE SET "a"."x" = 1 ON MATCH SET "a"."x" = NULL, "a":"Old" RETURN a.x""")]
    [InlineData("MATCH (a) SET a.x = 1 NEXT MATCH (b) DELETE b NEXT RETURN 1 AS n",
        """MATCH ("a") SET "a"."x" = 1 NEXT MATCH ("b") DELETE "b" NEXT RETURN 1 AS "n" """)]
    [InlineData("EXPLAIN MATCH (\"a\"\"b\") SET \"a\"\"b\".\"x y\" = 1", """EXPLAIN MATCH ("a""b") SET "a""b"."x y" = 1""")]
    public void ToString_QueryWithChanges_ShouldRenderEachStage(string source, string expected)
    {
        // Arrange
        var query = (GqlQueryStatement)new GqlQueryParser().Parse(source);
        query.Diagnostics.ShouldBeEmpty();

        // Act
        string rendered = query.GqlExpression.ToString();
        var again = (GqlQueryStatement)new GqlQueryParser().Parse(rendered);

        // Assert
        rendered.ShouldBe(expected.TrimEnd());
        again.Diagnostics.ShouldBeEmpty();
        again.GqlExpression.ToString().ShouldBe(rendered);
        again.GqlExpression.Stages.Select(stage => stage.GetType()).ShouldBe(query.GqlExpression.Stages.Select(stage => stage.GetType()));
    }

    [Fact(DisplayName = "Cohesion Test [GQL] - INSERT rejects a list property even when all items are text")]
    public void Parse_InsertListProperty_ShouldReportStorageRestriction()
    {
        var statement = new GqlQueryParser().Parse("INSERT (:A {p:['a','b']})");

        var error = statement.Diagnostics.ShouldHaveSingleItem();
        error.Code.ShouldBe("CK00001");
        error.Message.ShouldBe("List-valued properties are unsupported by graph storage.");
    }

    [Theory(DisplayName = "Cohesion Test [GQL] - SET/REMOVE: excluded forms report precise diagnostics (#1149)")]
    [InlineData("SET a.x=1", "CG00002")]
    [InlineData("REMOVE a.x", "CG00002")]
    [InlineData("MATCH (a) SET a.x.y=1", "CG00002")]
    [InlineData("MATCH (a) SET a + = {x:1}", "CG00002")]
    [InlineData("RETURN +=1", "CG00002")]
    [InlineData("RETURN 1+=2", "CG00002")]
    [InlineData("MATCH (a)->+=(b) RETURN a", "CG00002")]
    [InlineData("MATCH (a) SET a.x += 1", "CG00002")]
    [InlineData("MATCH (a) SET a = {x:1,x:2}", "CG00006")]
    [InlineData("MATCH (a) SET a.x=[1,2]", "CK00001")]
    [InlineData("MATCH (a) SET a.x=([1,2])", "CK00001")]
    [InlineData("MATCH (a) SET a.x=({x:1})", "CK00001")]
    [InlineData("MATCH (a) SET a={x:([1,2])}", "CK00001")]
    [InlineData("MATCH (a) SET a+={x:({x:1})}", "CK00001")]
    [InlineData("MATCH (a) SET a = $p", "CK00001")]
    [InlineData("MATCH (a) SET a += $p", "CK00001")]
    [InlineData("MATCH (a), (b) SET a = properties(b)", "CK00001")]
    [InlineData("SHOW LABELS SET", "CG00007")]
    [InlineData("SESSION SET GRAPH other", "CK00001")]
    public void Parse_ExcludedUpdates_ShouldReportOneDiagnostic(string source, string code)
    {
        // Arrange / Act
        var query = new GqlQueryParser().Parse(source);

        // Assert
        var error = query.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldHaveSingleItem();
        error.Code.ShouldBe(code);
    }
}
