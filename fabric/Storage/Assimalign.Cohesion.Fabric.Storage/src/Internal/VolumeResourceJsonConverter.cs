using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Fabric.Storage.ResourceModel.Internal;

using Assimalign.Cohesion.Fabric.Serialization.Json;

internal sealed class VolumeResourceJsonConverter : ResourceJsonConverter<VolumeResource>
{
    public override ResourceCategory Category => ResourceCategory.StorageVolume;

    protected override void ReadResourceProperties(ref Utf8JsonReader reader, VolumeResource volume, JsonSerializerOptions options)
    {
        var data = JsonSerializer.Deserialize(ref reader, VolumeJsonContext.Default.VolumeData)!;
        var properties = volume.Properties!;
        properties.CapacityBytes = data.CapacityBytes ?? throw new JsonException(
            string.Format(CultureInfo.CurrentCulture, StorageErrorMessages.PropertyRequired, "capacityBytes", volume.Id));
        properties.AccessMode = ReadEnum(data.AccessMode, properties.AccessMode, "accessMode", volume.Id);
        properties.Reclaim = ReadEnum(data.Reclaim, properties.Reclaim, "reclaim", volume.Id);
    }

    protected override void WriteResourceProperties(Utf8JsonWriter writer, VolumeResource volume, JsonSerializerOptions options)
    {
        var properties = volume.Properties!;
        JsonSerializer.Serialize(writer, new VolumeData(properties.CapacityBytes, properties.AccessMode.ToString(),
            properties.Reclaim.ToString()), VolumeJsonContext.Default.VolumeData);
    }

    protected override VolumeResource CreateResource(ResourceName name) => new(name);

    private static T ReadEnum<T>(string? value, T fallback, string field, ResourceId id) where T : struct, Enum
    {
        if (value is null)
        {
            return fallback;
        }
        if (Enum.TryParse<T>(value, out var parsed) && Enum.GetName(parsed) == value)
        {
            return parsed;
        }
        throw new JsonException(string.Format(CultureInfo.CurrentCulture, StorageErrorMessages.PropertyInvalid, field, id, value));
    }
}

internal sealed record VolumeData(long? CapacityBytes, string? AccessMode, string? Reclaim);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(VolumeData))]
internal partial class VolumeJsonContext : JsonSerializerContext { }
