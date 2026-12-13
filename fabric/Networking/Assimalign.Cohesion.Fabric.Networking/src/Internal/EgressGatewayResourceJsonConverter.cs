using System.Text.Json;

namespace Assimalign.Cohesion.Fabric.Networking.Internal;

using Assimalign.Cohesion.Fabric.Serialization.Json;

internal sealed class EgressGatewayResourceJsonConverter : ResourceJsonConverter<EgressGatewayResource>
{
    public override ResourceCategory Category => ResourceCategory.NetworkingEgressGateway;

    protected override void ReadResourceProperties(ref Utf8JsonReader reader, EgressGatewayResource resource, JsonSerializerOptions options)
    {
        if (!reader.Read() || reader.TokenType != JsonTokenType.EndObject)
        {
            throw new JsonException(reader.TokenType == JsonTokenType.PropertyName ? reader.GetString() : null);
        }
    }

    protected override void WriteResourceProperties(Utf8JsonWriter writer, EgressGatewayResource resource, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteEndObject();
    }

    protected override EgressGatewayResource CreateResource(ResourceName name) => new(name);
}
