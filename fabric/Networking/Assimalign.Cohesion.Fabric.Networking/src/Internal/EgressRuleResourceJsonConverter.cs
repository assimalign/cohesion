using System.Text.Json;

namespace Assimalign.Cohesion.Fabric.Networking.Internal;

using Assimalign.Cohesion.Fabric.Serialization.Json;

internal sealed class EgressRuleResourceJsonConverter : ResourceJsonConverter<EgressRuleResource>
{
    public override ResourceCategory Category => ResourceCategory.NetworkingEgressRule;

    protected override void ReadResourceProperties(ref Utf8JsonReader reader, EgressRuleResource rule, JsonSerializerOptions options)
    {
        var data = JsonSerializer.Deserialize(ref reader, NetworkingJsonContext.Default.EgressRuleData)!;
        var properties = rule.Properties!;
        properties.From = data.From ?? throw new JsonException("from");
        properties.Through = data.Through?.ToReference<EgressGatewayResource>("through");
        properties.Host = data.Host;
        properties.Port = data.Port;
    }

    protected override void WriteResourceProperties(Utf8JsonWriter writer, EgressRuleResource rule, JsonSerializerOptions options)
    {
        var properties = rule.Properties!;
        var data = new EgressRuleData(properties.From.Value is null ? (ResourceId?)null : properties.From,
            GatewayReferenceData.From(properties.Through), properties.Host, properties.Port);
        JsonSerializer.Serialize(writer, data, NetworkingJsonContext.Default.EgressRuleData);
    }

    protected override EgressRuleResource CreateResource(ResourceName name) => new(name);
}
