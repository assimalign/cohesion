using System.Buffers;
using System.Text.Json;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.ResourceModel.Tests;

public class FabricRefTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric] - FabricRef: Should read a $ref object")]
    public void TryRead_RefObject_ShouldReadReference()
    {
        // Arrange
        using var document = JsonDocument.Parse("""{ "$ref": "Cohesion.Database/databases/orders-db", "path": "outputs.connectionString" }""");

        // Act
        var found = FabricReference.TryRead(document.RootElement, out var reference);

        // Assert
        found.ShouldBeTrue();
        reference!.Type.ShouldBe(new ResourceTypeName("Cohesion.Database/databases"));
        reference.Name.ShouldBe(new ResourceName("orders-db"));
        reference.Path.ShouldBe("outputs.connectionString");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - FabricRef: Should treat a value without $ref as a literal")]
    public void TryRead_Literal_ShouldReturnFalse()
    {
        // Arrange
        using var document = JsonDocument.Parse("""{ "origins": "https://shop.acme.example" }""");

        // Act & Assert
        FabricReference.TryRead(document.RootElement, out _).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Fabric] - FabricRef: Should refuse a malformed $ref object")]
    [InlineData("""{ "$ref": "Cohesion.Database/databases/orders-db", "extra": 1 }""")]
    [InlineData("""{ "$ref": 3 }""")]
    [InlineData("""{ "$ref": "orders-db" }""")]
    [InlineData("""{ "$ref": "Invalid/Cohesion.Database/databases/orders-db" }""")]
    [InlineData("""{ "$ref": "orders/Cohesion.Database/databases/invalid_name" }""")]
    [InlineData("""{ "$ref": "Cohesion.Environments/parameters/_invalid" }""")]
    public void TryRead_MalformedRef_ShouldThrow(string json)
    {
        // Arrange
        using var document = JsonDocument.Parse(json);

        // Act & Assert
        Should.Throw<JsonException>(() => FabricReference.TryRead(document.RootElement, out _));
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - FabricRef: Should round-trip an external resource reference")]
    public void WriteTo_ExternalResource_ShouldPreserveApplication()
    {
        // Arrange
        var reference = new FabricReference("Cohesion.Database/databases", "orders-db", "outputs/connectionString")
        {
            Application = "orders"
        };
        var bytes = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(bytes);

        // Act
        reference.WriteTo(writer);
        writer.Flush();
        using var document = JsonDocument.Parse(bytes.WrittenMemory);

        // Assert
        document.RootElement.GetProperty("$ref").GetString().ShouldBe("orders/Cohesion.Database/databases/orders-db");
        FabricReference.TryRead(document.RootElement, out var read).ShouldBeTrue();
        read.ShouldBe(reference);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - FabricValue: Should round-trip a literal and a reference")]
    public void Converter_LiteralAndRef_ShouldRoundTrip()
    {
        // Arrange
        var options = new JsonSerializerOptions { Converters = { new FabricStringValueJsonConverter() } };
        FabricValue<string> literal = "https://shop.acme.example";
        FabricValue<string> reference = new FabricReference(new ResourceTypeName("Cohesion.Database/databases"), new ResourceName("orders-db"), "outputs.url");

        // Act
        var literalJson = JsonSerializer.Serialize(literal, options);
        var referenceJson = JsonSerializer.Serialize(reference, options);

        // Assert
        literalJson.ShouldBe("\"https://shop.acme.example\"");
        referenceJson.ShouldBe("""{"$ref":"Cohesion.Database/databases/orders-db","path":"outputs.url"}""");
        JsonSerializer.Deserialize<FabricValue<string>>(literalJson, options)!.Literal.ShouldBe("https://shop.acme.example");
        JsonSerializer.Deserialize<FabricValue<string>>(referenceJson, options)!.Ref.ShouldBe(reference.Ref);
    }
}
