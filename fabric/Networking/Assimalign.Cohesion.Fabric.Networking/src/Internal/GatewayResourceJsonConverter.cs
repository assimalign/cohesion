using System;
using System.Text.Json;

namespace Assimalign.Cohesion.Fabric.Networking.Internal;

using Assimalign.Cohesion.Fabric.Serialization.Json;

internal sealed class GatewayResourceJsonConverter : ResourceJsonConverter<GatewayResource>
{
    public override ResourceCategory Category => ResourceCategory.NetworkingGateway;

    protected override void ReadResourceProperties(ref Utf8JsonReader reader, GatewayResource gateway, JsonSerializerOptions options)
    {
        var listeners = JsonSerializer.Deserialize(ref reader, NetworkingJsonContext.Default.GatewayData)!.Listeners;
        foreach (var (name, listener) in listeners ?? [])
        {
            var port = listener?.Port ?? throw new JsonException($"listeners.{name}.port");
            try
            {
                gateway.Properties!.Listeners[name] = new GatewayListener { Port = port, Host = listener.Host };
            }
            catch (ArgumentException exception)
            {
                throw new JsonException($"listeners.{name}", exception);
            }
        }
    }

    protected override void WriteResourceProperties(Utf8JsonWriter writer, GatewayResource gateway, JsonSerializerOptions options)
    {
        var data = new GatewayData(new());
        foreach (var (name, listener) in gateway.Properties!.Listeners)
        {
            data.Listeners!.Add(name, new(listener.Port, listener.Host));
        }
        JsonSerializer.Serialize(writer, data, NetworkingJsonContext.Default.GatewayData);
    }

    protected override GatewayResource CreateResource(ResourceName name) => new(name);
}
