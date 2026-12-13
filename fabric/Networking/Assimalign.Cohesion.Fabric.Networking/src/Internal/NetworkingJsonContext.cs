using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Fabric.Networking.Internal;

using Assimalign.Cohesion.Fabric.Serialization.Json;

internal sealed record GatewayData(Dictionary<string, ListenerData?>? Listeners);
internal sealed record ListenerData(int? Port, ResourceValue<string>? Host);
internal sealed record ExposureData(ResourceId? Target, string[]? Ports, string? Visibility, GatewayReferenceData? Gateway,
    ResourceValue<string>? Host, string? Path, bool StripPrefix);
internal sealed record EgressRuleData(ResourceId? From, GatewayReferenceData? Through, ResourceValue<string>? Host, int Port);

internal sealed record GatewayReferenceData(ResourceId? Resource, ApplicationId? Application)
{
    internal NetworkingGatewayReference<T> ToReference<T>(string field) where T : Fabric.Resource =>
        new(Resource ?? throw new JsonException($"{field}.resource"), Application);

    internal static GatewayReferenceData? From<T>(NetworkingGatewayReference<T>? reference) where T : Fabric.Resource =>
        reference is null ? null : new(reference.Id, reference.Application);
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    Converters = [typeof(ResourceValueJsonConverter<string>)])]
[JsonSerializable(typeof(GatewayData))]
[JsonSerializable(typeof(ExposureData))]
[JsonSerializable(typeof(EgressRuleData))]
internal partial class NetworkingJsonContext : JsonSerializerContext { }
