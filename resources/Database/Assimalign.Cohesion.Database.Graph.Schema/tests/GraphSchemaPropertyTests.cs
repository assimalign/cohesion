using System;
using System.Collections.Generic;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Schema.Tests;

public sealed class GraphSchemaPropertyTests
{
    private sealed record Values<T>(T Plain, T Forced, T? Optional, T? Required) where T : struct;
    private sealed record References<T>(T Plain, T Forced, T? Optional, T? Required) where T : class;
    private enum Small : sbyte { Low = -1 }
    private enum Large : ulong { High = ulong.MaxValue }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Value types map by storage range and nullable values opt into NOT NULL")]
    public void Create_ValueProperties_ShouldUseTheGraphNumberTypes()
    {
        // Arrange / Act / Assert
        CheckValue<bool>(GqlSchemaPropertyType.Boolean);
        CheckValue<sbyte>(GqlSchemaPropertyType.Int8);
        CheckValue<byte>(GqlSchemaPropertyType.Int16);
        CheckValue<short>(GqlSchemaPropertyType.Int16);
        CheckValue<ushort>(GqlSchemaPropertyType.Int32);
        CheckValue<int>(GqlSchemaPropertyType.Int32);
        CheckValue<uint>(GqlSchemaPropertyType.Int64);
        CheckValue<long>(GqlSchemaPropertyType.Int64);
        CheckValue<ulong>(GqlSchemaPropertyType.Decimal);
        CheckValue<decimal>(GqlSchemaPropertyType.Decimal);
        CheckValue<float>(GqlSchemaPropertyType.Float32);
        CheckValue<double>(GqlSchemaPropertyType.Float64);
        CheckValue<Small>(GqlSchemaPropertyType.Int8);
        CheckValue<Large>(GqlSchemaPropertyType.Decimal);
    }

    private static void CheckValue<T>(GqlSchemaPropertyType type) where T : struct
    {
        var schema = GraphSchema.Create("values", builder => builder.Node<Values<T>>(typeof(T).Name, node =>
        {
            node.Property(row => row.Plain);
            node.Required(row => row.Forced);
            node.Property(row => row.Optional);
            node.Required(row => row.Required);
        }));

        AssertProperties(schema, type, true);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Reference nullability annotations do not declare NOT NULL")]
    public void Create_ReferenceProperties_ShouldRequireExplicitRequired()
    {
        // Arrange / Act / Assert
        CheckReference<string>(GqlSchemaPropertyType.String);
        CheckReference<GraphPoint>(GqlSchemaPropertyType.Point);
        CheckReference<DatabaseVector>(GqlSchemaPropertyType.Vector);
    }

    private static void CheckReference<T>(GqlSchemaPropertyType type) where T : class
    {
        var schema = GraphSchema.Create("references", builder => builder.Node<References<T>>(typeof(T).Name, node =>
        {
            node.Property(row => row.Plain);
            node.Required(row => row.Forced);
            node.Property(row => row.Optional);
            node.Required(row => row.Required);
        }));

        AssertProperties(schema, type, false);
    }

    private static void AssertProperties(GraphSchema schema, GqlSchemaPropertyType type, bool required)
    {
        var declarations = schema.Statements.ShouldHaveSingleItem().GraphType!.Nodes.ShouldHaveSingleItem().Properties;
        declarations.ShouldBe(new GqlGraphPropertyType[]
        {
            new("Plain", type, required), new("Forced", type, true),
            new("Optional", type, false), new("Required", type, true)
        });
        GraphSchemaTests.AssertRoundTrip(schema);
    }

    private sealed record Unsupported<T>(T Born);

    [Fact(DisplayName = "Cohesion Test [Graph.Schema] - Invalid property diagnostics name the C# member and a readable type")]
    public void Create_UnsupportedType_ShouldNameTheProperty()
    {
        // Arrange / Act / Assert
        CheckUnsupported<char>("Char");
        CheckUnsupported<DateOnly>("DateOnly");
        CheckUnsupported<DateTime>("DateTime");
        CheckUnsupported<DateTimeOffset>("DateTimeOffset");
        CheckUnsupported<TimeOnly>("TimeOnly");
        CheckUnsupported<TimeSpan>("TimeSpan");
        CheckUnsupported<Guid>("Guid");
        CheckUnsupported<Guid?>("Guid?");
        CheckUnsupported<byte[]>("Byte[]");
        CheckUnsupported<List<string>>("List<String>");
        CheckUnsupported<Dictionary<string, List<int?>>>("Dictionary<String, List<Int32?>>");
        CheckUnsupported<GraphSchemaPropertyTests>("GraphSchemaPropertyTests");
    }

    private static void CheckUnsupported<T>(string display)
    {
        // Arrange
        string message = $"Property 'Born' of node 'Person' is a {display}. A graph property cannot store that type.";

        // Act
        var error = Should.Throw<GraphSchemaException>(() => GraphSchema.Create("people", builder =>
            builder.Node<Unsupported<T>>("Person", node =>
            {
                node.Property(row => row.Born);
                node.Required(row => row.Born);
            })));

        // Assert
        error.Message.ShouldBe(message);
        error.Diagnostics.ShouldHaveSingleItem().Message.ShouldBe(message);
    }
}
