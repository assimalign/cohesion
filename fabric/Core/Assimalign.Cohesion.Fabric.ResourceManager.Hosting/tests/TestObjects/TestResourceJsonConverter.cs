using System.Text.Json;

using Assimalign.Cohesion.Fabric.Serialization.Json;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;

internal class TestResourceJsonConverter : ResourceJsonConverter<TestResource>
{
    public override ResourceCategory Category => TestResource.Owners;

    protected override TestResource CreateResource(ResourceName name) => new(name, Category);

    protected override void ReadResourceProperties(ref Utf8JsonReader reader, TestResource resource, JsonSerializerOptions options)
        => throw new JsonException();

    protected override void WriteResourceProperties(Utf8JsonWriter writer, TestResource resource, JsonSerializerOptions options)
        => throw new JsonException();
}

internal sealed class ChildResourceJsonConverter : TestResourceJsonConverter
{
    public override ResourceCategory Category => TestResource.Children;
}

internal sealed class PlatformResourceJsonConverter : ResourceJsonConverter<TestPlatformResource>
{
    public override ResourceCategory Category => TestResource.Platforms;

    protected override TestPlatformResource CreateResource(ResourceName name) => new(name, "test");

    protected override void ReadResourceProperties(ref Utf8JsonReader reader, TestPlatformResource resource, JsonSerializerOptions options)
    {
        if (!reader.Read() || reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("platform") ||
            !reader.Read() || reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException();
        }
        resource.Platform = reader.GetString()!;
        if (!reader.Read() || reader.TokenType != JsonTokenType.EndObject)
        {
            throw new JsonException();
        }
    }

    protected override void WriteResourceProperties(Utf8JsonWriter writer, TestPlatformResource resource, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("platform", resource.Platform.Value);
        writer.WriteEndObject();
    }
}
