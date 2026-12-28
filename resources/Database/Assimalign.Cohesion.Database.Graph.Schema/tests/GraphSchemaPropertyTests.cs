using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Language;

namespace Assimalign.Cohesion.Database.Graph.Schema.Tests;

public sealed class GraphSchemaPropertyTests
{
    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Property: Should declare nullable numbers and booleans unless marked NotNull")]
    public async Task Property_NumbersAndBooleans_ShouldMatchTheCurrentGraphType()
    {
        // Arrange
        static void Declare(Func<string, GraphPropertyBuilder> property)
        {
            property("Flag").BooleanType();
            property("Price").DecimalType();
            property("Ratio").Float32Type();
            property("Distance").Float64Type();
            property("Tiny").Int8Type();
            property("Small").Int16Type();
            property("Count").Int32Type();
            property("Total").Int64Type();
        }

        // Act
        var type = await ReadTypeAsync(Declare, CancellationToken.None);

        // Assert
        AssertProperties(type,
        [
            new("Count", GqlSchemaPropertyType.Int32, false),
            new("Distance", GqlSchemaPropertyType.Float64, false),
            new("Flag", GqlSchemaPropertyType.Boolean, false),
            new("Price", GqlSchemaPropertyType.Decimal, false),
            new("Ratio", GqlSchemaPropertyType.Float32, false),
            new("Small", GqlSchemaPropertyType.Int16, false),
            new("Tiny", GqlSchemaPropertyType.Int8, false),
            new("Total", GqlSchemaPropertyType.Int64, false)
        ]);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Property: Should declare nullable strings, points and vectors unless marked NotNull")]
    public async Task Property_StringsPointsAndVectors_ShouldMatchTheCurrentGraphType()
    {
        // Arrange
        static void Declare(Func<string, GraphPropertyBuilder> property)
        {
            property("Title").StringType();
            property("Location").PointType();
            property("Embedding").VectorType();
        }

        // Act
        var type = await ReadTypeAsync(Declare, CancellationToken.None);

        // Assert
        AssertProperties(type,
        [
            new("Embedding", GqlSchemaPropertyType.Vector, false),
            new("Location", GqlSchemaPropertyType.Point, false),
            new("Title", GqlSchemaPropertyType.String, false)
        ]);
    }

    private static async Task<GqlGraphTypeCommand> ReadTypeAsync(
        Action<Func<string, GraphPropertyBuilder>> declare, CancellationToken cancellationToken)
    {
        var schema = GraphSchema.Create("values", builder =>
        {
            builder.Node("N", node => declare(node.Property));
            builder.Edge("R", "N", "N", edge => declare(name => edge.Property(name).NotNull()));
        });
        GraphSchemaTests.AssertRoundTrip(schema);
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync(schema.Name, cancellationToken);
        await using var session = await database.CreateSessionAsync(cancellationToken);
        await session.ExecuteAsync(schema.Statements.ShouldHaveSingleItem().ToString(), cancellationToken: cancellationToken);
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(
            "SHOW CURRENT GRAPH TYPE", cancellationToken: cancellationToken);
        await using var rows = result.GetRowsAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
        (await rows.MoveNextAsync()).ShouldBeTrue();
        string definition = rows.Current.GetValue(2).ShouldBeOfType<string>();
        (await rows.MoveNextAsync()).ShouldBeFalse();
        var statement = new GqlQueryParser().Parse(definition).ShouldBeOfType<GqlQueryStatement>();
        statement.Diagnostics.ShouldBeEmpty();
        return statement.GqlExpression.SchemaCommand!.GraphType!;
    }

    private static void AssertProperties(GqlGraphTypeCommand type, GqlGraphPropertyType[] expected)
    {
        type.Nodes.ShouldHaveSingleItem().Properties.ShouldBe(expected);
        type.Edges.ShouldHaveSingleItem().Properties.ShouldBe(expected.Select(property => property with { Required = true }));
    }
}
