using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Assimalign.Cohesion.Fabric.Internal.Serialization;

internal interface IResourceJsonConverter
{
    ResourceCategory Category { get; }

    Resource Read(ref Utf8JsonReader reader, ResourceId id, JsonSerializerOptions options);

    JsonTypeInfo GetTypeInfo(JsonSerializerOptions options);
}
