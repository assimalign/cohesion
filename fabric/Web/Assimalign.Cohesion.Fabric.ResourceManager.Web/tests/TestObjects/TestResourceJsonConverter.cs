using System.Text.Json;

using Assimalign.Cohesion.Fabric.Serialization.Json;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Web.Tests.TestObjects;

internal sealed class TestResourceJsonConverter : ResourceJsonConverter<TestResource>
{
    public override ResourceCategory Category => TestResource.Observers;

    protected override TestResource CreateResource(ResourceName name) => new(name);

    protected override void ReadResourceProperties(ref Utf8JsonReader reader, TestResource resource, JsonSerializerOptions options)
        => throw new JsonException();

    protected override void WriteResourceProperties(Utf8JsonWriter writer, TestResource resource, JsonSerializerOptions options)
        => throw new JsonException();
}
