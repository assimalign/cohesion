using System.Text.Json;
using Assimalign.Cohesion.Fabric.Serialization.Json;

namespace Assimalign.Cohesion.Fabric.Tests.TestObjects;

internal sealed class ChangeableTestJsonConverter : ResourceJsonConverter<ChangeableTestResource>
{
    public override ResourceCategory Category => ChangeableTestResource.ChangeableCategory;

    protected override void ReadResourceProperties(ref Utf8JsonReader reader, ChangeableTestResource resource, JsonSerializerOptions options)
    {
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var name = reader.GetString()!;
            if (!reader.Read() || reader.TokenType is not (JsonTokenType.String or JsonTokenType.Null))
            {
                throw new JsonException(name);
            }
            switch (name)
            {
                case "label":
                    resource.Properties!.Label = reader.GetString()!;
                    break;
                case "owner":
                    resource.Properties!.Owner = reader.GetString()!;
                    break;
                default:
                    throw new JsonException(name);
            }
        }
    }

    protected override void WriteResourceProperties(Utf8JsonWriter writer, ChangeableTestResource resource, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("label", resource.Properties!.Label);
        writer.WriteString("owner", resource.Properties.Owner);
        writer.WriteEndObject();
    }

    protected override ChangeableTestResource CreateResource(ResourceName name) => new(name);
}
