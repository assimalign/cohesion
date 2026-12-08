using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

using Assimalign.Cohesion.Fabric.Serialization;
using Assimalign.Cohesion.Fabric.Storage.ResourceModel.Internal;

namespace Assimalign.Cohesion.Fabric.Storage.ResourceModel;

/// <summary>
/// Represents a volume that workloads can mount.
/// </summary>
/// <remarks>
/// The volume writes itself to a resource model document as <c>capacityBytes</c>, <c>accessMode</c> and <c>reclaim</c>.
/// <c>capacityBytes</c> is required on read; the other two take their defaults when absent. Enumerations travel by name.
/// </remarks>
public sealed class VolumeResource : Resource<VolumeResourceProperties>, IResourceReadable<VolumeResource>
{
    private const string capacityBytesField = "capacityBytes";
    private const string accessModeField = "accessMode";
    private const string reclaimField = "reclaim";

    /// <summary>
    /// Creates a volume with default properties.
    /// </summary>
    /// <param name="name">The volume name.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    public VolumeResource(ResourceName name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name.Value, nameof(name));
        Name = name;
        Category = StorageResourceTypes.Volumes;
        Properties = new VolumeResourceProperties();
    }

    /// <inheritdoc />
    public override ResourceName Name { get; }

    /// <inheritdoc />
    public override ResourceCategory Category { get; }

    static ResourceCategory IResourceReadable<VolumeResource>.Category => StorageResourceTypes.Volumes;

    /// <summary>
    /// Gets the model ID used for a volume with the supplied name.
    /// </summary>
    /// <param name="name">The volume name.</param>
    /// <returns>The volume's resource ID.</returns>
    public static ResourceId GetId(ResourceName name) => new(name, StorageResourceTypes.Volumes);

    static VolumeResource IResourceReadable<VolumeResource>.Read(ResourceAddress address, ResourceModelReader reader)
    {
        var volume = new VolumeResource(address.Resource.Name);
        var properties = volume.Properties;
        if (!reader.TryReadProperty(capacityBytesField, out var capacity) || capacity.IsNull)
        {
            throw new InvalidDataException(string.Format(CultureInfo.CurrentCulture,
                StorageErrorMessages.PropertyRequired, capacityBytesField, address.Resource));
        }
        properties.CapacityBytes = capacity.ReadInt64();
        properties.AccessMode = ReadEnum(reader, accessModeField, properties.AccessMode, address);
        properties.Reclaim = ReadEnum(reader, reclaimField, properties.Reclaim, address);
        return volume;
    }

    /// <inheritdoc />
    protected override void WriteProperties(ResourceModelWriter writer)
    {
        writer.WriteNumber(capacityBytesField, Properties.CapacityBytes);
        writer.WriteString(accessModeField, Properties.AccessMode.ToString());
        writer.WriteString(reclaimField, Properties.Reclaim.ToString());
    }

    /// <inheritdoc />
    protected override ResourceDefinition CreateDefinition(IReadOnlyList<ResourceId> dependsOn)
        => new VolumeResourceDefinition(this, dependsOn);

    private static TEnum ReadEnum<TEnum>(ResourceModelReader reader, string name, TEnum defaultValue, ResourceAddress address)
        where TEnum : struct, Enum
    {
        var value = reader.ReadString(name);
        if (value is null)
        {
            return defaultValue;
        }
        if (value.Length == 0 || !char.IsAsciiLetter(value[0]) ||
            !Enum.TryParse<TEnum>(value, ignoreCase: false, out var parsed) || !Enum.IsDefined(parsed))
        {
            throw new InvalidDataException(string.Format(CultureInfo.CurrentCulture,
                StorageErrorMessages.PropertyInvalid, name, address.Resource, value));
        }
        return parsed;
    }
}
