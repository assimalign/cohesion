using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Fabric.Workloads.Internal;

using Assimalign.Cohesion.Fabric.Serialization.Json;

internal sealed class WorkloadResourceJsonConverter : ResourceJsonConverter<WorkloadResource>
{
    public override ResourceCategory Category => ResourceCategory.Workload;

    protected override void ReadResourceProperties(ref Utf8JsonReader reader, WorkloadResource workload, JsonSerializerOptions options)
    {
        var data = JsonSerializer.Deserialize(ref reader, WorkloadJsonContext.Default.WorkloadData)!;
        var properties = workload.Properties!;
        properties.Image = data.Image;
        properties.Program = data.Program;
        properties.Tier = data.Tier;
        properties.Replicas = data.Replicas;
        properties.Stateful = data.Stateful;
        properties.OneShot = data.OneShot;
        properties.Identity = data.Identity;
        foreach (var port in data.Ports ?? [])
        {
            var path = $"ports[{properties.Ports.Count}]";
            var name = port?.Name ?? throw new JsonException($"{path}.name");
            var number = port.Number ?? throw new JsonException($"{path}.number");
            var protocol = WorkloadPortProtocol.Tcp;
            if (port.Protocol is { } text && (!Enum.TryParse(text, out protocol) || Enum.GetName(protocol) != text))
            {
                throw new JsonException($"{path}.protocol");
            }
            try
            {
                properties.Ports.Add(new WorkloadPort(name, number, protocol));
            }
            catch (ArgumentException exception)
            {
                throw new JsonException(path, exception);
            }
        }
        foreach (var (key, setting) in data.Settings ?? [])
        {
            properties.Settings[key] = setting ?? throw new JsonException($"settings.{key}");
        }
        foreach (var mount in data.Mounts ?? [])
        {
            var path = $"mounts[{properties.Mounts.Count}]";
            var volume = mount?.Volume ?? throw new JsonException($"{path}.volume");
            var location = mount.Path ?? throw new JsonException($"{path}.path");
            try
            {
                properties.Mounts.Add(new WorkloadMount(volume, location));
            }
            catch (ArgumentException exception)
            {
                throw new JsonException(path, exception);
            }
        }
        if (data.Readiness is { } probe)
        {
            properties.Readiness = new WorkloadProbe(probe.Port ?? throw new JsonException("readiness.port"),
                probe.Path ?? throw new JsonException("readiness.path"), probe.Period);
        }
    }

    protected override void WriteResourceProperties(Utf8JsonWriter writer, WorkloadResource workload, JsonSerializerOptions options)
    {
        var properties = workload.Properties!;
        var probe = properties.Readiness;
        var data = new WorkloadData(properties.Image, properties.Program, properties.Tier, properties.Replicas,
            [.. properties.Ports.Select(port => new PortData(port.Name, port.Number, port.Protocol.ToString()))],
            properties.Settings.Where(item => item.Value is not null).ToDictionary(item => item.Key, item => (ResourceValue<string>?)item.Value),
            properties.Stateful, properties.OneShot,
            [.. properties.Mounts.Select(mount => new MountData(mount.Volume, mount.Path))],
            probe is null ? null : new ProbeData(probe.Port, probe.Path, probe.Period), properties.Identity);
        JsonSerializer.Serialize(writer, data, WorkloadJsonContext.Default.WorkloadData);
    }

    protected override WorkloadResource CreateResource(ResourceName name) => new(name);
}

internal sealed record WorkloadData(string? Image = null, ProgramInfo? Program = null, string? Tier = null, int Replicas = 1,
    PortData?[]? Ports = null, Dictionary<string, ResourceValue<string>?>? Settings = null, bool Stateful = false, bool OneShot = false,
    MountData?[]? Mounts = null, ProbeData? Readiness = null, ResourceId? Identity = null);
internal sealed record PortData(string? Name, int? Number, string? Protocol);
internal sealed record MountData(ResourceId? Volume, string? Path);
internal sealed record ProbeData(string? Port, string? Path, TimeSpan? Period);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    Converters = [typeof(ResourceValueJsonConverter<string>)])]
[JsonSerializable(typeof(WorkloadData))]
internal partial class WorkloadJsonContext : JsonSerializerContext { }
