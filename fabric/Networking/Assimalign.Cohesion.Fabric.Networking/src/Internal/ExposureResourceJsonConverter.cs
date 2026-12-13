using System;
using System.Text.Json;

namespace Assimalign.Cohesion.Fabric.Networking.Internal;

using Assimalign.Cohesion.Fabric.Serialization.Json;

internal sealed class ExposureResourceJsonConverter : ResourceJsonConverter<ExposureResource>
{
    public override ResourceCategory Category => ResourceCategory.NetworkingExposure;

    protected override void ReadResourceProperties(ref Utf8JsonReader reader, ExposureResource exposure, JsonSerializerOptions options)
    {
        var data = JsonSerializer.Deserialize(ref reader, NetworkingJsonContext.Default.ExposureData)!;
        var properties = exposure.Properties!;
        properties.Target = data.Target ?? throw new JsonException("target");
        foreach (var port in data.Ports ?? [])
        {
            properties.Ports.Add(port ?? throw new JsonException("ports"));
        }
        if (data.Visibility is { } text)
        {
            if (!Enum.TryParse<ExposureVisibility>(text, out var visibility) || Enum.GetName(visibility) != text)
            {
                throw new JsonException("visibility");
            }
            properties.Visibility = visibility;
        }
        properties.Gateway = data.Gateway?.ToReference<GatewayResource>("gateway");
        properties.Host = data.Host;
        properties.Path = data.Path;
        properties.StripPrefix = data.StripPrefix;
    }

    protected override void WriteResourceProperties(Utf8JsonWriter writer, ExposureResource exposure, JsonSerializerOptions options)
    {
        var properties = exposure.Properties!;
        var data = new ExposureData(properties.Target.Value is null ? (ResourceId?)null : properties.Target, [.. properties.Ports],
            properties.Visibility?.ToString(), GatewayReferenceData.From(properties.Gateway), properties.Host,
            properties.Path, properties.StripPrefix);
        JsonSerializer.Serialize(writer, data, NetworkingJsonContext.Default.ExposureData);
    }

    protected override ExposureResource CreateResource(ResourceName name) => new(name);
}
